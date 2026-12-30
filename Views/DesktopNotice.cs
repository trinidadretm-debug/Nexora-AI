using System.Runtime.InteropServices;

namespace NexoraAI.Views;

/// <summary>
/// Aviso de Windows cuando Nexora no está a la vista: terminó el trabajo o necesita una respuesta. Usa un icono temporal junto al
/// reloj porque la aplicación se instala sin paquete. Pulsar el aviso trae la ventana al frente.
/// </summary>
internal static class DesktopNotice
{
    private const uint Message = 0x8000 + 77;
    private const int Click = 0x405, TimedOut = 0x404, Hidden = 0x403;
    private static readonly Subclass Handler = OnMessage;
    private static IntPtr _window, _icon;
    private static bool _shown;

    public static bool IsInFront(IntPtr window) => GetForegroundWindow() == window && !IsIconic(window);

    /// <summary>No hace nada si la ventana ya está delante.</summary>
    public static bool Show(IntPtr window, string title, string text)
    {
        if (window == IntPtr.Zero || IsInFront(window)) return false;
        if (_window == IntPtr.Zero)
        {
            if (!SetWindowSubclass(window, Handler, 77, 0)) return false;
            _window = window;
        }
        if (_icon == IntPtr.Zero) _icon = LoadImage(IntPtr.Zero, Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"), 1, 0, 0, 0x10 | 0x40);
        Remove();
        var data = Create();
        data.Flags = 0x1 | 0x2 | 0x4 | 0x10; // mensaje, icono, texto y aviso
        data.CallbackMessage = Message;
        data.Icon = _icon;
        data.Tip = "Nexora AI";
        data.Title = Limit(title, 60);
        data.Info = Limit(text, 240);
        data.InfoFlags = 0x4 | 0x20 | 0x80; // icono propio, grande y respetando «No molestar»
        data.BalloonIcon = _icon;
        _shown = Shell_NotifyIcon(0, ref data);
        var flash = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = window, Flags = 0x2 | 0xC, Count = 3 };
        FlashWindowEx(ref flash);
        return _shown;
    }

    public static void Remove()
    {
        if (!_shown) return;
        var data = Create();
        Shell_NotifyIcon(2, ref data);
        _shown = false;
    }

    private static NotifyData Create() => new() { Size = (uint)Marshal.SizeOf<NotifyData>(), Window = _window, Id = 1, Tip = string.Empty, Info = string.Empty, Title = string.Empty };

    private static string Limit(string text, int length)
    {
        text = text.ReplaceLineEndings(" ").Trim();
        return text.Length <= length ? text : text[..(length - 1)] + "…";
    }

    private static IntPtr OnMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, nuint id, nuint reference)
    {
        if (message == Message)
        {
            var action = (int)(lParam.ToInt64() & 0xFFFF);
            if (action is Click or 0x202)
            {
                if (IsIconic(window)) ShowWindow(window, 9);
                SetForegroundWindow(window);
            }
            if (action is Click or TimedOut or Hidden or 0x202) Remove();
            return IntPtr.Zero;
        }
        return DefSubclassProc(window, message, wParam, lParam);
    }

    private delegate IntPtr Subclass(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, nuint id, nuint reference);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyData
    {
        public uint Size; public IntPtr Window; public uint Id, Flags, CallbackMessage; public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Title;
        public uint InfoFlags; public Guid Item; public IntPtr BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo { public uint Size; public IntPtr Window; public uint Flags, Count, Timeout; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "Shell_NotifyIconW")] private static extern bool Shell_NotifyIcon(uint action, ref NotifyData data);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(IntPtr window, Subclass handler, nuint id, nuint reference);
    [DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "LoadImageW")] private static extern IntPtr LoadImage(IntPtr module, string name, uint type, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool FlashWindowEx(ref FlashInfo info);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
}
