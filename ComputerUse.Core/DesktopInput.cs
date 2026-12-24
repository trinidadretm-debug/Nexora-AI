using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace NexoraAI.ComputerUse;

/// <summary>Captura lista para enviar al modelo. Las coordenadas del ratón se expresan en píxeles de esta imagen.</summary>
public sealed record DesktopCapture(byte[] Png, int Width, int Height, DesktopWindow? Window);

/// <summary>Punto real de la pantalla y ventana que hay debajo.</summary>
public sealed record DesktopPoint(int X, int Y, DesktopWindow Window);

/// <summary>Captura, ratón y teclado reales. Nunca actúa sobre las ventanas del propio proceso.</summary>
public sealed partial class DesktopAutomationService
{
    private const int MaxImageSide = 1568;
    private Rectangle _viewArea;
    private double _viewScale;
    private DesktopWindow? _viewWindow;
    private IntPtr _lastTarget;
    private readonly AgentPointer _pointer = new();

    // ------------------------------------------------------------------ Ventanas

    private static bool IsOwn(IntPtr window)
    {
        GetWindowThreadProcessId(window, out var process);
        return process == Environment.ProcessId;
    }

    private static DesktopWindow Describe(IntPtr window)
    {
        var title = new StringBuilder(512);
        GetWindowText(window, title, title.Capacity);
        GetWindowThreadProcessId(window, out var process);
        return new DesktopWindow(window.ToInt64().ToString("X"), title.ToString(), SafeProcessName((int)process));
    }

    private static IntPtr HandleOf(DesktopWindow window) => new(Convert.ToInt64(window.Id, 16));

    /// <summary>Trae una ventana al frente. Windows lo rechaza desde segundo plano salvo que la entrada más reciente sea nuestra.</summary>
    private static async Task<bool> FocusAsync(IntPtr window, CancellationToken cancellationToken)
    {
        if (!IsWindow(window)) return false;
        if (IsIconic(window)) ShowWindow(window, 9);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0) SendInput(1, [InputEvent.Mouse(0, 0, 0x0001)], Marshal.SizeOf<InputEvent>()); // movimiento nulo
            SetForegroundWindow(window);
            await Task.Delay(150, cancellationToken);
            if (GetForegroundWindow() == window) return true;
        }
        return false;
    }

    /// <summary>Ventana que recibirá el teclado: la indicada, la que está delante o, si es Nexora, la última usada.</summary>
    public DesktopWindow KeyboardTarget(string? windowId)
    {
        var target = windowId is { Length: > 0 } ? FindObservedWindow(windowId) : GetForegroundWindow();
        if (target == IntPtr.Zero || IsOwn(target)) target = windowId is { Length: > 0 } ? IntPtr.Zero : _lastTarget;
        if (target == IntPtr.Zero || !IsWindow(target))
            throw new InvalidOperationException("No hay una ventana de destino. Usa computer_list_windows y pasa window_id.");
        return Describe(target);
    }

    private void Remember()
    {
        var front = GetForegroundWindow();
        if (front != IntPtr.Zero && !IsOwn(front)) _lastTarget = front;
    }

    // ------------------------------------------------------------------ Captura

    /// <summary>
    /// Captura una ventana observada (la trae al frente) o todas las pantallas. Con <paramref name="zoom"/>, amplía esa zona de
    /// la captura anterior para distinguir detalles y afinar las coordenadas.
    /// </summary>
    public async Task<DesktopCapture> CaptureAsync(string? windowId, Rectangle? zoom = null, CancellationToken cancellationToken = default)
    {
        var screen = System.Windows.Forms.SystemInformation.VirtualScreen;
        var area = screen;
        DesktopWindow? window = null;
        if (zoom is { } part)
        {
            if (part.Width < 4 || part.Height < 4) throw new InvalidOperationException("La zona de zoom debe medir al menos 4×4 píxeles.");
            var first = Locate(part.Left, part.Top);
            var last = Locate(part.Right - 1, part.Bottom - 1);
            area = Rectangle.FromLTRB(first.X, first.Y, last.X + 1, last.Y + 1);
            window = _viewWindow;
            // Tras una confirmación Nexora puede estar delante: vuelve a primer plano lo que se estaba mirando.
            if (window is not null && IsOwn(GetForegroundWindow())) await FocusAsync(HandleOf(window), cancellationToken);
        }
        else if (windowId is { Length: > 0 })
        {
            var handle = FindObservedWindow(windowId);
            if (GetForegroundWindow() != handle && !await FocusAsync(handle, cancellationToken))
                throw new InvalidOperationException("Windows no permitió traer la ventana al frente para capturarla.");
            // Límites visibles: GetWindowRect incluye los bordes transparentes de redimensionado.
            if (DwmGetWindowAttribute(handle, 9, out var rect, Marshal.SizeOf<NativeRect>()) != 0 && !GetWindowRect(handle, out rect))
                throw new InvalidOperationException("No se pudieron leer los límites de la ventana.");
            area = Rectangle.Intersect(screen, Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom));
            window = Describe(handle);
            _lastTarget = handle;
        }
        if (area.Width < 1 || area.Height < 1) throw new InvalidOperationException("La ventana no está visible en ninguna pantalla.");
        _pointer.Hide(); // no debe tapar lo que se analiza
        await Task.Delay(40, cancellationToken);
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var full = new Bitmap(area.Width, area.Height, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(full)) graphics.CopyFromScreen(area.Left, area.Top, 0, 0, area.Size, CopyPixelOperation.SourceCopy);
            var side = Math.Max(area.Width, area.Height);
            var scale = zoom is null ? Math.Min(1d, MaxImageSide / (double)side) : Math.Clamp(1000d / side, Math.Min(1d, MaxImageSide / (double)side), 6d);
            var size = new Size(Math.Max(1, (int)Math.Round(area.Width * scale)), Math.Max(1, (int)Math.Round(area.Height * scale)));
            using var image = new Bitmap(size.Width, size.Height, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(image))
            {
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.DrawImage(full, new Rectangle(Point.Empty, size));
            }
            using var stream = new MemoryStream();
            image.Save(stream, ImageFormat.Png);
            lock (_gate) { _viewArea = area; _viewScale = scale; _viewWindow = window; }
            return new DesktopCapture(stream.ToArray(), size.Width, size.Height, window);
        }, cancellationToken);
    }

    // ------------------------------------------------------------------ Ratón

    /// <summary>Convierte un punto de la última captura en un punto de la pantalla.</summary>
    public DesktopPoint Locate(int x, int y)
    {
        Rectangle area;
        double scale;
        lock (_gate) { area = _viewArea; scale = _viewScale; }
        if (scale <= 0) throw new InvalidOperationException("Haz primero una captura con computer_screenshot: las coordenadas son las de esa imagen.");
        var point = new Point(area.Left + (int)Math.Round((x + 0.5) / scale - 0.5), area.Top + (int)Math.Round((y + 0.5) / scale - 0.5));
        if (x < 0 || y < 0 || !area.Contains(point)) throw new InvalidOperationException($"El punto ({x}, {y}) está fuera de la última captura.");
        return new DesktopPoint(point.X, point.Y, Describe(RootAt(point)));
    }

    public bool IsOwnWindow(DesktopWindow window) => IsOwn(HandleOf(window));

    private static IntPtr RootAt(Point point) => GetAncestor(WindowFromPoint(point), 2);

    public async Task MouseAsync(string action, DesktopPoint point, DesktopPoint? destination, int amount, CancellationToken cancellationToken = default)
    {
        var target = HandleOf(point.Window);
        var position = new Point(point.X, point.Y);
        // Al autorizar la acción el foco pasa a Nexora y puede tapar el destino: se recupera la ventana que se vio.
        if (RootAt(position) != target)
        {
            await FocusAsync(target, cancellationToken);
            if (RootAt(position) != target) throw new InvalidOperationException("Otra ventana tapa ese punto. Haz una captura nueva antes de actuar.");
        }
        if (IsOwn(target)) throw new InvalidOperationException("Nexora AI no puede accionar su propia ventana.");
        await _pointer.MoveAsync(position, cancellationToken);
        // Windows solo tiene un cursor de entrada: se usa un instante y se devuelve a donde lo tenía el usuario.
        GetCursorPos(out var userCursor);
        await AimAsync(position, cancellationToken);
        if (action != "move") _pointer.Place(position, pressed: true);
        switch (action)
        {
            case "move": break;
            case "click": Press(0x0002, 0x0004); break;
            case "right_click": Press(0x0008, 0x0010); break;
            case "middle_click": Press(0x0020, 0x0040); break;
            case "double_click": Press(0x0002, 0x0004); Press(0x0002, 0x0004); break;
            case "scroll":
                for (var i = 0; i < Math.Abs(amount); i++)
                {
                    Send([InputEvent.Wheel(amount > 0 ? -120 : 120)]); // positivo = hacia abajo
                    await Task.Delay(25, cancellationToken);
                }
                break;
            case "drag":
                var end = destination ?? throw new InvalidOperationException("drag necesita to_x y to_y.");
                if (IsOwn(HandleOf(end.Window))) throw new InvalidOperationException("Nexora AI no puede accionar su propia ventana.");
                Send([InputEvent.Mouse(0, 0, 0x0002)]);
                try
                {
                    for (var step = 1; step <= 12; step++)
                    {
                        await Task.Delay(20, cancellationToken);
                        var next = new Point(point.X + (end.X - point.X) * step / 12, point.Y + (end.Y - point.Y) * step / 12);
                        SetCursorPos(next.X, next.Y);
                        _pointer.Place(next, pressed: true);
                    }
                    await Task.Delay(60, cancellationToken);
                }
                finally { Send([InputEvent.Mouse(0, 0, 0x0004)]); }
                break;
            default: throw new InvalidOperationException($"Acción de ratón desconocida: {action}.");
        }
        await Task.Delay(120, cancellationToken);
        var final = destination is { } finish ? new Point(finish.X, finish.Y) : position;
        _pointer.Place(final, pressed: false);
        // «move» mantiene el cursor para que se vean los menús y ayudas que aparecen al pasar por encima.
        if (action != "move" && GetCursorPos(out var now) && Near(now, final)) SetCursorPos(userCursor.X, userCursor.Y);
        await Task.Delay(180, cancellationToken);
        Remember();
    }

    /// <summary>Muestra el puntero del agente en un punto, por ejemplo mientras el usuario decide si lo autoriza.</summary>
    public Task PointAtAsync(DesktopPoint point, CancellationToken cancellationToken = default) => _pointer.MoveAsync(new Point(point.X, point.Y), cancellationToken);

    /// <summary>Coloca el cursor exactamente en el punto; si el usuario lo está moviendo, lo intenta de nuevo y si no, desiste.</summary>
    private static async Task AimAsync(Point point, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            SetCursorPos(point.X, point.Y);
            await Task.Delay(attempt == 0 ? 60 : 150, cancellationToken);
            if (GetCursorPos(out var now) && Near(now, point)) { SetCursorPos(point.X, point.Y); return; }
        }
        throw new InvalidOperationException("El usuario está moviendo el ratón. No se pulsó nada; espera un momento y vuelve a intentarlo.");
    }

    private static bool Near(Point first, Point second) => Math.Abs(first.X - second.X) <= 1 && Math.Abs(first.Y - second.Y) <= 1;

    /// <summary>Control accesible que hay bajo el punto, para confirmar que se apunta a lo correcto.</summary>
    public async Task<string?> DescribePointAsync(DesktopPoint point)
    {
        var lookup = Task.Run(() =>
        {
            try
            {
                var current = AutomationElement.FromPoint(new System.Windows.Point(point.X, point.Y)).Current;
                if (current.ProcessId == Environment.ProcessId) return null;
                var name = current.Name?.Trim() is { Length: > 0 } text ? text : current.AutomationId;
                return $"{current.LocalizedControlType} «{(name.Length > 80 ? name[..80] + "…" : name)}»";
            }
            catch (Exception error) when (error is ElementNotAvailableException or InvalidOperationException or COMException or ArgumentException) { return null; }
        });
        return await Task.WhenAny(lookup, Task.Delay(1_500)) == lookup ? await lookup : null;
    }

    private static void Press(uint down, uint up) => Send([InputEvent.Mouse(0, 0, down), InputEvent.Mouse(0, 0, up)]);

    private static void Send(InputEvent[] inputs)
    {
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<InputEvent>()) != inputs.Length)
            throw new InvalidOperationException("Windows rechazó la entrada. La aplicación puede estar ejecutándose como administrador.");
    }

    // ------------------------------------------------------------------ Teclado

    /// <summary>Escribe en el control que tenga el foco. Se detiene si la ventana de destino deja de estar delante.</summary>
    public async Task WriteAsync(DesktopWindow window, string text, CancellationToken cancellationToken = default)
    {
        await PrepareKeyboardAsync(window, cancellationToken);
        var front = GetForegroundWindow();
        var written = 0;
        foreach (var part in text.Replace("\r\n", "\n").Chunk(20))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (GetForegroundWindow() != front)
                throw new InvalidOperationException($"La ventana cambió mientras se escribía: solo se enviaron {written} caracteres. Haz una captura antes de continuar.");
            var inputs = new List<InputEvent>();
            foreach (var character in part)
            {
                if (character is '\n' or '\t')
                {
                    var key = (ushort)(character == '\n' ? 0x0D : 0x09);
                    inputs.Add(InputEvent.Key(key, false));
                    inputs.Add(InputEvent.Key(key, true));
                    continue;
                }
                inputs.Add(InputEvent.Unicode(character, false));
                inputs.Add(InputEvent.Unicode(character, true));
            }
            Send(inputs.ToArray());
            written += part.Length;
            await Task.Delay(15, cancellationToken);
        }
        await Task.Delay(200, cancellationToken);
        Remember();
    }

    /// <summary>Pulsa combinaciones separadas por espacios, por ejemplo «ctrl+a delete».</summary>
    public async Task PressKeysAsync(DesktopWindow window, string keys, CancellationToken cancellationToken = default)
    {
        var combinations = ParseKeys(keys);
        await PrepareKeyboardAsync(window, cancellationToken);
        foreach (var combination in combinations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { Send(combination.Select(key => InputEvent.Key(key, false)).ToArray()); }
            finally { Send(Enumerable.Reverse(combination).Select(key => InputEvent.Key(key, true)).ToArray()); }
            await Task.Delay(80, cancellationToken);
        }
        await Task.Delay(250, cancellationToken);
        Remember();
    }

    private static async Task PrepareKeyboardAsync(DesktopWindow window, CancellationToken cancellationToken)
    {
        var target = HandleOf(window);
        if (IsOwn(target)) throw new InvalidOperationException("Nexora AI no puede escribir en su propia ventana.");
        var front = GetForegroundWindow();
        GetWindowThreadProcessId(front, out var frontProcess);
        GetWindowThreadProcessId(target, out var targetProcess);
        // Un cuadro de diálogo del mismo programa (Guardar como…) es un destino válido.
        if (front != target && frontProcess != targetProcess && !await FocusAsync(target, cancellationToken))
            throw new InvalidOperationException("Windows no permitió enfocar la ventana de destino. No se envió nada.");
        var password = await Task.Run(() =>
        {
            try { return AutomationElement.FocusedElement?.Current.IsPassword == true; }
            catch (Exception error) when (error is ElementNotAvailableException or InvalidOperationException or COMException) { return false; }
        }, cancellationToken);
        if (password) throw new InvalidOperationException("El foco está en un campo de contraseña: debe escribirla el usuario.");
    }

    public static IReadOnlyList<ushort[]> ParseKeys(string keys)
    {
        var combinations = keys.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(combination => combination.Split('+', StringSplitOptions.RemoveEmptyEntries).Select(VirtualKey).ToArray()).ToList();
        if (combinations.Count is 0 or > 50 || combinations.Any(combination => combination.Length is 0 or > 5))
            throw new InvalidOperationException("Indica entre 1 y 50 combinaciones, por ejemplo «ctrl+s» o «tab tab enter».");
        return combinations;
    }

    private static ushort VirtualKey(string name)
    {
        var key = name.Trim().ToLowerInvariant();
        if (key.Length == 1 && char.IsAsciiLetterOrDigit(key[0])) return char.ToUpperInvariant(key[0]);
        if (key.Length is 2 or 3 && key[0] == 'f' && int.TryParse(key[1..], out var function) && function is >= 1 and <= 12) return (ushort)(0x6F + function);
        return key switch
        {
            "ctrl" or "control" => 0x11, "shift" or "mayus" => 0x10, "alt" => 0x12, "win" or "windows" or "meta" => 0x5B,
            "enter" or "intro" or "return" => 0x0D, "tab" => 0x09, "esc" or "escape" => 0x1B, "space" or "espacio" => 0x20,
            "backspace" or "retroceso" => 0x08, "delete" or "del" or "supr" => 0x2E, "insert" => 0x2D,
            "up" or "arriba" => 0x26, "down" or "abajo" => 0x28, "left" or "izquierda" => 0x25, "right" or "derecha" => 0x27,
            "home" or "inicio" => 0x24, "end" or "fin" => 0x23, "pageup" or "repag" => 0x21, "pagedown" or "avpag" => 0x22,
            "plus" => 0xBB, "minus" => 0xBD, "comma" => 0xBC, "period" => 0xBE,
            _ => throw new InvalidOperationException($"Tecla desconocida: «{name}». Para escribir texto usa text.")
        };
    }

    // ------------------------------------------------------------------ Abrir programas

    /// <summary>Abre un programa, un archivo o una dirección web y devuelve la ventana que aparece delante.</summary>
    public async Task<DesktopWindow?> OpenAsync(string target, CancellationToken cancellationToken = default)
    {
        var before = GetForegroundWindow();
        using (Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })) { }
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(200, cancellationToken);
            var front = GetForegroundWindow();
            if (front == IntPtr.Zero || front == before || IsOwn(front)) continue;
            await Task.Delay(500, cancellationToken); // la ventana termina de dibujarse
            front = GetForegroundWindow();
            if (front == IntPtr.Zero || IsOwn(front)) continue;
            var window = Describe(front);
            lock (_gate) _observedWindows[window.Id] = front;
            _lastTarget = front;
            return window;
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int length);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out NativeRect value, int size);
}
