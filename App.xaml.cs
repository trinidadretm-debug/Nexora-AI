using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.Foundation;
using Windows.Foundation.Collections;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace NexoraAI;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App : Microsoft.UI.Xaml.Application
{
    private Window? _window;
    public static MainWindow? MainAppWindow { get; private set; }
    
    /// <summary>
    /// Initializes the singleton application object.  This is the first line of authored code
    /// executed, and as such is the logical equivalent of main() or WinMain().
    /// </summary>
    public App()
    {
        UnhandledException += (_, args) =>
        {
            try
            {
                var logDirectory = Services.AppStateStore.DataDirectory;
                Directory.CreateDirectory(logDirectory);
                File.AppendAllText(System.IO.Path.Combine(logDirectory, "startup.log"), $"{DateTimeOffset.Now:O} {args.Exception.GetType().FullName} HRESULT=0x{args.Exception.HResult:X8} {args.Exception.Message}{Environment.NewLine}{args.Exception.StackTrace}{Environment.NewLine}");
            }
            catch { }
        };
        InitializeComponent();
    }

    /// <summary>
    /// Invoked when the application is launched.
    /// </summary>
    /// <param name="args">Details about the launch request and process.</param>
    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        // Una sola instancia por carpeta de datos: dos ventanas compartiendo state.json y nexora.db se pisan el
        // historial y una ejecución en curso parece "terminada" en la otra. Se activa la ventana existente.
        if (!AcquireSingleInstance())
        {
            ActivateExistingInstance();
            Exit();
            return;
        }
        // Configuración importada de otro PC: se aplica antes de abrir la base de datos.
        Services.ConfigTransfer.ApplyPending();
        _window = new MainWindow();
        MainAppWindow = (MainWindow)_window;
        _window.Activate();
    }

    private static System.Threading.Mutex? _instanceMutex;

    private static bool AcquireSingleInstance()
    {
        try
        {
            var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(Services.AppStateStore.DataDirectory.ToUpperInvariant())))[..16];
            _instanceMutex = new System.Threading.Mutex(false, $@"Local\NexoraAI-{key}");
            try
            {
                // Margen por si la instancia anterior se está cerrando (reinicio tras actualizar).
                return _instanceMutex.WaitOne(TimeSpan.FromSeconds(4));
            }
            catch (System.Threading.AbandonedMutexException) { return true; }
        }
        catch { return true; }
    }

    private static void ActivateExistingInstance()
    {
        try
        {
            var current = Environment.ProcessId;
            foreach (var process in System.Diagnostics.Process.GetProcessesByName(System.Diagnostics.Process.GetCurrentProcess().ProcessName))
            {
                if (process.Id == current || process.MainWindowHandle == IntPtr.Zero) continue;
                if (IsIconic(process.MainWindowHandle)) ShowWindow(process.MainWindowHandle, 9 /* SW_RESTORE */);
                SetForegroundWindow(process.MainWindowHandle);
                break;
            }
        }
        catch { }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
}
