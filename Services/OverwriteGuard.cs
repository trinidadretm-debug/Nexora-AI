using System.Collections.Concurrent;

namespace NexoraAI.Services;

/// <summary>
/// Evita que workspace_write_file sustituya a ciegas un archivo existente que el modelo no ha leído (p. ej. creer que
/// includes/header.php no existe y "crearlo" desde cero, perdiendo 60 líneas). El primer intento se rechaza con una
/// explicación; si el modelo repite la misma escritura, se acepta como reemplazo deliberado.
/// </summary>
internal static class OverwriteGuard
{
    private static readonly ConcurrentDictionary<string, DateTime> Seen = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, DateTime> Warned = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan Memory = TimeSpan.FromHours(2);

    /// <summary>El modelo leyó o escribió el archivo: ya conoce su contenido.</summary>
    public static void Note(string fullPath) => Seen[fullPath] = DateTime.UtcNow;

    public static string? Check(string fullPath, string relativePath, string previous, string content)
    {
        if (previous.Trim().Length < 200) return null;                 // archivos vacíos o mínimos: sin riesgo
        if (Seen.TryGetValue(fullPath, out var seen) && DateTime.UtcNow - seen < Memory) return null;
        if (Warned.TryGetValue(fullPath, out var warned) && DateTime.UtcNow - warned < TimeSpan.FromMinutes(15))
        {
            Warned.TryRemove(fullPath, out _);
            return null;                                                // segundo intento: reemplazo deliberado
        }
        Warned[fullPath] = DateTime.UtcNow;
        var oldLines = previous.Split('\n').Length;
        var newLines = content.Split('\n').Length;
        return $"Error: {relativePath} YA EXISTE ({oldLines} líneas) y no lo has leído en esta tarea; tu versión tiene {newLines} líneas y reemplazaría todo su contenido. " +
               "Léelo primero con workspace_read_file y cambia solo lo necesario con workspace_edit_file. " +
               "Si de verdad quieres sustituirlo entero, repite exactamente la misma llamada.";
    }
}
