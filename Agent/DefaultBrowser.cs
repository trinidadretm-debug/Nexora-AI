using Microsoft.Win32;

namespace NexoraAI.Agent;

/// <summary>Navegador predeterminado de Windows, para que Playwright use el mismo que el usuario.</summary>
internal static class DefaultBrowser
{
    public static string? ExecutablePath()
    {
        try
        {
            using var choice = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
            if (choice?.GetValue("ProgId") is not string id) return null;
            using var command = Registry.ClassesRoot.OpenSubKey(id + @"\shell\open\command");
            return PathOf(command?.GetValue(null) as string) is { } path && File.Exists(path) ? path : null;
        }
        catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return null; }
    }

    internal static string? PathOf(string? command)
    {
        command = command?.Trim();
        if (string.IsNullOrEmpty(command)) return null;
        if (command[0] == '"') return command.IndexOf('"', 1) is > 1 and var end ? command[1..end] : null;
        var exe = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe < 0 ? null : command[..(exe + 4)];
    }

    /// <summary>Opciones de arranque de Playwright: canal para Chrome y Edge, ruta para otros navegadores Chromium; null si no es compatible (Firefox).</summary>
    internal static (string? Channel, string? Path)? LaunchOptions(string? path) => Path.GetFileNameWithoutExtension(path)?.ToLowerInvariant() switch
    {
        "chrome" => ("chrome", null),
        "msedge" => ("msedge", null),
        "brave" or "vivaldi" or "opera" or "chromium" => (null, path),
        _ => null
    };
}
