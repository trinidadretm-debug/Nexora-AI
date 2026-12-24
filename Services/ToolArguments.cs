using System.Globalization;
using System.Text.Json;

namespace NexoraAI.Services;

/// <summary>
/// Lectura tolerante de los argumentos que envían los modelos (sobre todo los locales): argumentos vacíos en
/// herramientas sin parámetros, JSON doblemente codificado, números enviados como texto, rutas absolutas dentro del
/// proyecto… Son errores de forma, no de intención, y no deben hacer fallar la herramienta.
/// </summary>
internal static class ToolArguments
{
    /// <summary>Devuelve un objeto JSON válido cuando la intención es inequívoca; si no, el texto original.</summary>
    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "{}";
        var text = raw.Trim();
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            // "{\"path\":\"a\"}" (objeto serializado dos veces).
            if (root.ValueKind == JsonValueKind.String && root.GetString() is { } inner)
            {
                if (string.IsNullOrWhiteSpace(inner)) return "{}";
                using var nested = JsonDocument.Parse(inner);
                if (nested.RootElement.ValueKind == JsonValueKind.Object) return inner.Trim();
            }
            if (root.ValueKind == JsonValueKind.Null) return "{}";
        }
        catch (JsonException) { }
        return text;
    }

    public static JsonDocument Parse(string? raw)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(Normalize(raw)); }
        catch (JsonException error) { throw new InvalidDataException("Los argumentos no son JSON válido: " + error.Message); }
        if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
        document.Dispose();
        throw new InvalidDataException("Los argumentos deben ser un objeto JSON, por ejemplo {\"path\":\"index.html\"}.");
    }

    public static string? GetString(JsonElement root, string property)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(property, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
            _ => null
        };
    }

    /// <summary>Acepta 10, 10.0 y "10". Devuelve null si falta o no es un entero.</summary>
    public static int? GetInt(JsonElement root, string property)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(property, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (value.TryGetInt32(out var number)) return number;
            if (value.TryGetDouble(out var real) && real == Math.Floor(real) && real is >= int.MinValue and <= int.MaxValue) return (int)real;
            return null;
        }
        return value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    /// <summary>
    /// Convierte en relativa una ruta que el modelo escribió como absoluta pero que está dentro del proyecto
    /// ("J:\web\index.php", "/index.php", "\css\app.css"). Lo que queda fuera se devuelve sin cambios para que se rechace.
    /// </summary>
    public static string ToWorkspaceRelative(string workspace, string? path)
    {
        var value = (path ?? string.Empty).Trim().Trim('"');
        if (value.Length == 0 || string.IsNullOrWhiteSpace(workspace)) return value;
        if (Path.IsPathFullyQualified(value))
        {
            try
            {
                var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
                var full = Path.GetFullPath(value);
                if (full.Equals(root, StringComparison.OrdinalIgnoreCase)) return ".";
                // La raíz de una unidad ("J:\") ya termina en separador.
                var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
                if (full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return full[prefix.Length..];
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { }
            return value;
        }
        // "/index.php" o "\css": raíz del proyecto, no de la unidad.
        if (value[0] is '/' or '\\' && !value.StartsWith(@"\\", StringComparison.Ordinal) && !value.StartsWith("//", StringComparison.Ordinal))
        {
            var trimmed = value.TrimStart('/', '\\');
            return trimmed.Length == 0 ? "." : trimmed;
        }
        return value;
    }

    private static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".js", ".mjs", ".cjs", ".ts", ".tsx", ".jsx", ".vue", ".svelte", ".php", ".py", ".rb", ".go", ".rs", ".java",
        ".kt", ".swift", ".c", ".cpp", ".h", ".hpp", ".css", ".scss", ".html", ".htm", ".md", ".xaml", ".dart", ".lua"
    };

    /// <summary>
    /// Archivos que suelen contener credenciales. Los nombres con "secret"/"credential" solo se bloquean si no son código
    /// fuente: CredentialStore.cs o secretManager.ts son parte del proyecto y el agente debe poder leerlos y editarlos.
    /// </summary>
    public static bool IsSecretName(string name)
    {
        var file = name.Trim();
        if (file.Equals(".env.example", StringComparison.OrdinalIgnoreCase) || file.Equals(".env.sample", StringComparison.OrdinalIgnoreCase)) return false;
        if (file.Equals(".env", StringComparison.OrdinalIgnoreCase) || file.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)) return true;
        if (file is ".npmrc" or ".pypirc" or ".netrc" or ".git-credentials" or "id_rsa" or "id_ed25519" or "id_ecdsa") return true;
        var extension = Path.GetExtension(file);
        if (extension.ToLowerInvariant() is ".pem" or ".pfx" or ".p12" or ".crt" or ".key") return true;
        return !SourceExtensions.Contains(extension)
            && (file.Contains("secret", StringComparison.OrdinalIgnoreCase) || file.Contains("credential", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Recorta conservando el principio y el final. Para instantáneas de página o listados, el principio (URL, título,
    /// cabecera) es tan importante como el final; recortar solo por delante los hacía desaparecer.
    /// </summary>
    public static string LimitHeadTail(string value, int length)
    {
        if (value.Length <= length) return value;
        var head = length * 2 / 3;
        var tail = length - head;
        return value[..head] + $"\n… {value.Length - length:N0} caracteres omitidos; pide una parte más concreta si los necesitas …\n" + value[^tail..];
    }
}
