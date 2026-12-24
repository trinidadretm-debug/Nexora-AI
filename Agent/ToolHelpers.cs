using System.Text.Json;
using NexoraAI.Services;

namespace NexoraAI.Agent;

internal static class ToolHelpers
{
    public static JsonElement Definition(string name, string description, object parameters)
    {
        var json = JsonSerializer.Serialize(new
        {
            type = "function",
            function = new { name, description, parameters }
        });
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    public static JsonElement Definition(string name, string description, JsonElement parameters)
    {
        var json = $"{{\"type\":\"function\",\"function\":{{\"name\":{JsonSerializer.Serialize(name)},\"description\":{JsonSerializer.Serialize(description)},\"parameters\":{parameters.GetRawText()}}}}}";
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>Argumentos de una llamada: tolera vacíos, JSON doblemente codificado y valores no objeto.</summary>
    public static JsonDocument ParseArguments(string? arguments) => ToolArguments.Parse(arguments);

    public static string? GetString(JsonElement root, string property) => ToolArguments.GetString(root, property);

    public static int? GetInt(JsonElement root, string property) => ToolArguments.GetInt(root, property);

    /// <summary>Acepta true y "true".</summary>
    public static bool GetBool(JsonElement root, string property) =>
        string.Equals(ToolArguments.GetString(root, property), "true", StringComparison.OrdinalIgnoreCase);

    public static bool HasWorkspace(string? workspace) => !string.IsNullOrWhiteSpace(workspace) && Directory.Exists(workspace);

    /// <summary>Resuelve una ruta relativa dentro del espacio de trabajo y rechaza escapes.</summary>
    public static string Resolve(string workspace, string? relative)
    {
        relative = ToolArguments.ToWorkspaceRelative(workspace, relative);
        if (Path.IsPathRooted(relative) || relative.Contains(':'))
            throw new InvalidOperationException($"Solo se aceptan rutas relativas a la carpeta del proyecto ({workspace}).");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        var full = Path.GetFullPath(Path.Combine(root, relative));
        var rootPrefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!full.Equals(root, StringComparison.OrdinalIgnoreCase)
            && !full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("La ruta queda fuera del espacio de trabajo.");
        var current = root;
        foreach (var part in Path.GetRelativePath(root, full).Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (IsReparsePoint(current))
                throw new InvalidOperationException("No se permite atravesar enlaces simbólicos o junctions dentro del espacio de trabajo.");
        }
        return full;
    }

    public static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", "node_modules", "bin", "obj", "dist", "build", ".nexora", ".next", "target", "__pycache__", ".venv", "venv",
        ".turbo", ".cache", ".pnpm-store", "coverage", ".angular", ".svelte-kit", ".vercel", ".nuxt", ".output", ".parcel-cache", "vendor"
    };

    private static readonly HashSet<string> SecretDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ssh", ".aws", ".azure", ".kube", ".config", "secrets", "credentials"
    };

    public static bool IsSecretPath(string workspace, string path)
    {
        var root = Path.GetFullPath(workspace);
        var full = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(root, full);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative)) return true;
        var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        return segments.Any(SecretDirectories.Contains)
            || segments.Length > 0 && IsSecretName(segments[^1]);
    }

    public static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static bool IsSecretName(string name) => ToolArguments.IsSecretName(name);

    public static string Limit(string value, int length) =>
        value.Length <= length ? value : "… salida anterior recortada …\n" + value[^length..];
}
