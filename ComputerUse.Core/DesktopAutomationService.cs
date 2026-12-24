using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace NexoraAI.ComputerUse;

public sealed record DesktopControl(
    string Id,
    string Name,
    string ControlType,
    string AutomationId,
    string Application,
    bool IsEnabled,
    bool CanInvoke,
    bool CanSetValue,
    bool IsPassword,
    string Value);

public sealed record DesktopActionResult(bool Succeeded, string Summary, string Before, string After);
public sealed record DesktopWindow(string Id, string Title, string Application);

/// <summary>Semantic Windows UI Automation and screenshot services for the desktop.</summary>
public sealed class DesktopAutomationService
{
    private readonly object _gate = new();
    private readonly Dictionary<string, AutomationElement> _observed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DesktopControl> _observedDescriptions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IntPtr> _observedWindows = new(StringComparer.Ordinal);

    public Task<IReadOnlyList<DesktopWindow>> ObserveWindowsAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        var found = new List<DesktopWindow>();
        var desktop = AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition);
        lock (_gate) _observedWindows.Clear();
        for (var i = 0; i < desktop.Count && found.Count < 100; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var current = desktop[i].Current;
                // Ventanas sin título (auxiliares ocultas, sombras…) no se pueden identificar ni activar con sentido.
                if (current.NativeWindowHandle == 0 || string.IsNullOrWhiteSpace(current.Name)) continue;
                var handle = new IntPtr(current.NativeWindowHandle);
                var id = handle.ToInt64().ToString("X");
                found.Add(new DesktopWindow(id, current.Name ?? "Ventana sin título", SafeProcessName(current.ProcessId)));
                lock (_gate) _observedWindows[id] = handle;
            }
            catch (ElementNotAvailableException) { }
            catch (InvalidOperationException) { }
        }
        return (IReadOnlyList<DesktopWindow>)found;
    }, cancellationToken);

    public async Task<DesktopActionResult> ActivateWindowAsync(string windowId, CancellationToken cancellationToken = default)
    {
        var handle = FindObservedWindow(windowId);
        var before = GetForegroundWindow();
        var succeeded = await Task.Run(() => SetForegroundWindow(handle), cancellationToken);
        await Task.Delay(120, cancellationToken);
        var after = GetForegroundWindow();
        return new DesktopActionResult(succeeded && after == handle, succeeded && after == handle ? "Ventana activada y verificada." : "Windows no confirmó la activación de la ventana.", before.ToInt64().ToString("X"), after.ToInt64().ToString("X"));
    }

    public async Task<DesktopActionResult> SendTextToWindowAsync(string windowId, string text, CancellationToken cancellationToken = default)
    {
        if (text.Length > 4_000) throw new ArgumentOutOfRangeException(nameof(text), "El texto supera el límite de 4.000 caracteres.");
        var handle = FindObservedWindow(windowId);
        var before = GetForegroundWindow();
        if (!await Task.Run(() => SetForegroundWindow(handle), cancellationToken)) throw new InvalidOperationException("Windows no permitió enfocar la ventana seleccionada.");
        await Task.Delay(120, cancellationToken);
        if (GetForegroundWindow() != handle) throw new InvalidOperationException("La ventana perdió el foco antes de escribir. No se envió texto.");
        AutomationElement focused;
        try { focused = AutomationElement.FocusedElement ?? throw new InvalidOperationException("No hay un control con foco."); }
        catch (ElementNotAvailableException) { throw new InvalidOperationException("No se pudo inspeccionar el control con foco. No se envió texto."); }
        if (focused.Current.IsPassword || focused.Current.ControlType != ControlType.Edit
            || !focused.TryGetCurrentPattern(ValuePattern.Pattern, out var valuePattern))
            throw new InvalidOperationException("El control enfocado no es un campo de texto accesible o está protegido. No se envió texto.");
        var originalValue = SafeValue(valuePattern);
        var inputs = new List<InputEvent>(text.Length * 2);
        foreach (var character in text)
        {
            inputs.Add(InputEvent.Unicode(character, false));
            inputs.Add(InputEvent.Unicode(character, true));
        }
        var sent = await Task.Run(() => SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<InputEvent>()), cancellationToken);
        var after = GetForegroundWindow();
        var observedValue = SafeValue(valuePattern);
        var ok = sent == inputs.Count && after == handle && (text.Length == 0 || observedValue.EndsWith(text, StringComparison.Ordinal));
        return new DesktopActionResult(ok, ok ? "Texto enviado y verificado en el campo enfocado." : "No se pudo verificar el texto en el control de destino. No vuelvas a enviarlo sin inspeccionar el campo.", originalValue, observedValue);
    }

    public async Task<DesktopActionResult> ClickPointAsync(int x, int y, bool rightButton = false, bool doubleClick = false, CancellationToken cancellationToken = default)
    {
        var bounds = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? new System.Drawing.Rectangle(0, 0, 0, 0);
        if (!bounds.Contains(x, y)) throw new ArgumentOutOfRangeException(nameof(x), "El punto debe estar dentro de la pantalla principal.");
        var before = await DesktopFingerprintAsync(cancellationToken);
        var normalizedX = bounds.Width < 2 ? 0 : (int)Math.Round((x - bounds.Left) * 65535d / (bounds.Width - 1));
        var normalizedY = bounds.Height < 2 ? 0 : (int)Math.Round((y - bounds.Top) * 65535d / (bounds.Height - 1));
        var buttonDown = rightButton ? 0x0008u : 0x0002u;
        var buttonUp = rightButton ? 0x0010u : 0x0004u;
        var inputs = new List<InputEvent>
        {
            InputEvent.Mouse((uint)normalizedX, (uint)normalizedY, 0x8001),
            InputEvent.Mouse((uint)normalizedX, (uint)normalizedY, buttonDown),
            InputEvent.Mouse((uint)normalizedX, (uint)normalizedY, buttonUp)
        };
        if (doubleClick)
        {
            inputs.Add(InputEvent.Mouse((uint)normalizedX, (uint)normalizedY, buttonDown));
            inputs.Add(InputEvent.Mouse((uint)normalizedX, (uint)normalizedY, buttonUp));
        }
        var sent = await Task.Run(() => SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<InputEvent>()), cancellationToken);
        await Task.Delay(200, cancellationToken);
        var after = await DesktopFingerprintAsync(cancellationToken);
        return new DesktopActionResult(sent == inputs.Count, sent == inputs.Count ? "Clic enviado a la posición de pantalla indicada." : "Windows no confirmó todos los eventos de clic.", before, after);
    }

    public Task<IReadOnlyList<DesktopControl>> ObserveAsync(CancellationToken cancellationToken = default, string? windowId = null) => Task.Run(() =>
    {
        var controls = new List<DesktopControl>();
        var desktop = windowId is null ? AutomationElement.RootElement : AutomationElement.FromHandle(FindObservedWindow(windowId));
        var condition = new AndCondition(
            new PropertyCondition(AutomationElement.IsControlElementProperty, true),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false));
        var elements = desktop.FindAll(TreeScope.Descendants, condition);
        lock (_gate) { _observed.Clear(); _observedDescriptions.Clear(); }

        for (var i = 0; i < elements.Count && controls.Count < 500; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var element = elements[i];
            try
            {
                var current = element.Current;
                var bounds = current.BoundingRectangle;
                if (current.IsPassword || !current.IsEnabled || bounds.Width <= 1 || bounds.Height <= 1) continue;

                var canInvoke = element.TryGetCurrentPattern(InvokePattern.Pattern, out _)
                    || element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out _)
                    || element.TryGetCurrentPattern(TogglePattern.Pattern, out _)
                    || element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out _);
                var canSetValue = element.TryGetCurrentPattern(ValuePattern.Pattern, out var valuePattern);
                var value = windowId is null && canSetValue ? SafeValue(valuePattern) : string.Empty;
                var name = current.Name?.Trim() ?? string.Empty;
                var type = current.ControlType.ProgrammaticName.Replace("ControlType.", "", StringComparison.Ordinal);
                if (name.Length == 0 && current.AutomationId.Length == 0) continue;
                var id = Guid.NewGuid().ToString("N");
                var item = new DesktopControl(id, name, type, current.AutomationId, SafeProcessName(current.ProcessId), current.IsEnabled, canInvoke, canSetValue, current.IsPassword, value);
                controls.Add(item);
                lock (_gate) { _observed[id] = element; _observedDescriptions[id] = item; }
            }
            catch (ElementNotAvailableException) { }
            catch (InvalidOperationException) { }
        }
        return (IReadOnlyList<DesktopControl>)controls;
    }, cancellationToken);

    public DesktopControl? DescribeObservedControl(string id)
    {
        lock (_gate) return _observedDescriptions.TryGetValue(id, out var control) ? control : null;
    }

    public Task<byte[]> CaptureScreenAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bounds = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? new System.Drawing.Rectangle(0, 0, 0, 0);
        if (bounds.Width < 1 || bounds.Height < 1) throw new InvalidOperationException("No se encontró una pantalla activa.");
        using var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap)) graphics.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bitmap.Size, CopyPixelOperation.SourceCopy);
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }, cancellationToken);

    public async Task<DesktopActionResult> InvokeAsync(string controlId, CancellationToken cancellationToken = default)
    {
        var element = FindObserved(controlId);
        var before = await DesktopFingerprintAsync(cancellationToken);
        await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!element.Current.IsEnabled || element.Current.IsPassword) throw new InvalidOperationException("El control está deshabilitado o protegido.");
            if (element.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke)) ((InvokePattern)invoke).Invoke();
            else if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var select)) ((SelectionItemPattern)select).Select();
            else if (element.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle)) ((TogglePattern)toggle).Toggle();
            else if (element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expand))
            {
                var pattern = (ExpandCollapsePattern)expand;
                if (pattern.Current.ExpandCollapseState == ExpandCollapseState.Collapsed) pattern.Expand(); else pattern.Collapse();
            }
            else throw new NotSupportedException("El control no expone una acción accesible compatible.");
        }, cancellationToken);
        await Task.Delay(300, cancellationToken);
        var after = await DesktopFingerprintAsync(cancellationToken);
        return new DesktopActionResult(true, "Se envió la acción al control seleccionado.", before, after);
    }

    public async Task<DesktopActionResult> SetValueAsync(string controlId, string text, CancellationToken cancellationToken = default)
    {
        if (text.Length > 20_000) throw new ArgumentOutOfRangeException(nameof(text), "El texto supera el límite de 20.000 caracteres.");
        var element = FindObserved(controlId);
        if (element.Current.IsPassword) throw new InvalidOperationException("Nexora AI no escribe en campos de contraseña.");
        if (!element.TryGetCurrentPattern(ValuePattern.Pattern, out var value)) throw new NotSupportedException("El control no permite establecer texto mediante UI Automation.");
        var before = await DesktopFingerprintAsync(cancellationToken);
        await Task.Run(() => ((ValuePattern)value).SetValue(text), cancellationToken);
        var actual = await Task.Run(() => SafeValue(value), cancellationToken);
        var after = await DesktopFingerprintAsync(cancellationToken);
        return new DesktopActionResult(actual == text, actual == text ? "El texto quedó establecido y se verificó." : "El valor leído no coincide con el texto solicitado.", before, after);
    }

    private AutomationElement FindObserved(string id)
    {
        lock (_gate)
            return _observed.TryGetValue(id, out var element)
                ? element
                : throw new InvalidOperationException("La observación caducó. Vuelve a inspeccionar la pantalla antes de actuar.");
    }

    private IntPtr FindObservedWindow(string id)
    {
        lock (_gate)
            return _observedWindows.TryGetValue(id, out var handle)
                ? handle
                : throw new InvalidOperationException("La lista de ventanas caducó. Vuelve a inspeccionar antes de actuar.");
    }

    private static async Task<string> DesktopFingerprintAsync(CancellationToken cancellationToken)
    {
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var windows = AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition);
            return string.Join(" | ", Enumerable.Range(0, Math.Min(windows.Count, 30)).Select(i =>
            {
                try { return windows[i].Current.Name; } catch { return string.Empty; }
            }).Where(name => !string.IsNullOrWhiteSpace(name)));
        }, cancellationToken);
    }

    private static string SafeValue(object pattern)
    {
        try { return ((ValuePattern)pattern).Current.Value ?? string.Empty; }
        catch { return string.Empty; }
    }

    private static string SafeProcessName(int processId)
    {
        try { return System.Diagnostics.Process.GetProcessById(processId).ProcessName; }
        catch { return "Aplicación"; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InputEvent
    {
        public uint Type;
        public InputUnion Data;
        public static InputEvent Unicode(char value, bool keyUp) => new()
        {
            Type = 1,
            Data = new InputUnion { Keyboard = new KeyboardInput { Scan = value, Flags = 0x0004u | (keyUp ? 0x0002u : 0u) } }
        };
        public static InputEvent Mouse(uint x, uint y, uint flags) => new()
        {
            Type = 0,
            Data = new InputUnion { Mouse = new MouseInput { X = (int)x, Y = (int)y, Flags = flags, ExtraInfo = UIntPtr.Zero } }
        };
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint MouseData, Flags, Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey, Scan;
        public uint Flags, Time;
        public UIntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint inputCount, InputEvent[] inputs, int inputSize);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
}
