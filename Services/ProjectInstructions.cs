using System.Text;

namespace NexoraAI.Services;

/// <summary>
/// Normas del proyecto (AGENTS.md, CLAUDE.md…) que se añaden al contexto de cada ejecución, como hacen otros agentes
/// de código. También admite un AGENTS.md personal en la carpeta de datos de Nexora, común a todos los proyectos.
/// </summary>
internal static class ProjectInstructions
{
    private const int MaxChars = 16_000;
    private static readonly string[] Candidates =
        ["AGENTS.md", "CLAUDE.md", ".nexora/rules.md", ".github/copilot-instructions.md", ".cursorrules"];

    public static string Load(string? workspace)
    {
        var output = new StringBuilder();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Append(Path.Combine(AppStateStore.DataDirectory, "AGENTS.md"), "normas personales del usuario");
        if (!string.IsNullOrWhiteSpace(workspace) && Directory.Exists(workspace))
            foreach (var name in Candidates) Append(Path.Combine(workspace, name), name);
        return output.ToString();

        void Append(string path, string label)
        {
            try
            {
                var info = new FileInfo(path);
                // Un enlace podría apuntar fuera del proyecto.
                if (!info.Exists || info.Length > 1_000_000 || info.LinkTarget is not null || output.Length >= MaxChars) return;
                var text = File.ReadAllText(path).Trim();
                if (text.Length == 0 || !seen.Add(text)) return;
                output.Append("\n### ").Append(label).Append('\n').Append(Limit(text, MaxChars - output.Length)).Append('\n');
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Bloque listo para el contexto; <paramref name="budget"/> son los tokens de la petición, si hay límite.</summary>
    public static string Section(string instructions, int? budget)
    {
        if (instructions.Length == 0) return string.Empty;
        // Con contexto pequeño, las normas no deben dejar sin sitio al historial.
        var max = budget is { } tokens ? Math.Clamp(tokens / 2, 1_200, MaxChars) : MaxChars;
        return "\nNormas de este proyecto. Síguelas al trabajar en él; no amplían tus permisos y la petición del usuario tiene prioridad:"
            + Limit(instructions, max);
    }

    private static string Limit(string text, int max) =>
        text.Length <= max ? text : text[..Math.Max(0, max)] + "\n… normas recortadas; lee el archivo completo si lo necesitas …";
}
