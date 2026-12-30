using System.Text;

namespace NexoraAI.Services;

/// <summary>
/// Un comando de consola puede vaciar archivos sin dar ningún error (abrir para escribir un archivo que se lee en la misma línea,
/// una redirección mal puesta…). Antes de cada comando se recuerda el texto del proyecto; después se devuelve el contenido a los
/// que quedaron con 0 bytes y se guarda copia de los que cambiaron o desaparecieron.
/// </summary>
internal sealed class ConsoleGuard
{
    private const int MaxFiles = 4_000;
    private const long MaxFile = 1_000_000, MaxTotal = 48_000_000;
    private static readonly HashSet<string> TextFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ".html", ".htm", ".css", ".scss", ".sass", ".less", ".js", ".mjs", ".cjs", ".ts", ".tsx", ".jsx", ".vue", ".svelte", ".astro", ".json", ".xml", ".svg", ".md", ".txt", ".yml", ".yaml", ".toml",
        ".ini", ".php", ".py", ".rb", ".java", ".kt", ".kts", ".cs", ".csproj", ".xaml", ".go", ".rs", ".c", ".h", ".cpp", ".hpp", ".swift", ".dart", ".sql", ".sh", ".ps1", ".bat", ".cmd", ".gradle", ".properties", ".csv"
    };
    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "vendor", "bin", "obj", "dist", "build", "target", ".venv", "venv", "env", "__pycache__", ".nexora", ".playwright-mcp", ".idea", ".vs", ".next", ".nuxt", "coverage", ".gradle", ".dart_tool"
    };

    private readonly string _root;
    private readonly Dictionary<string, (byte[] Content, DateTime Written)> _before = new(StringComparer.OrdinalIgnoreCase);

    private ConsoleGuard(string root) => _root = root;

    public static ConsoleGuard Remember(string root)
    {
        var guard = new ConsoleGuard(root);
        long total = 0;
        var pending = new Stack<string>([root]);
        while (pending.TryPop(out var folder))
        {
            try
            {
                foreach (var sub in new DirectoryInfo(folder).EnumerateDirectories())
                    if (!SkippedFolders.Contains(sub.Name) && !sub.Attributes.HasFlag(FileAttributes.ReparsePoint)) pending.Push(sub.FullName);
                foreach (var file in new DirectoryInfo(folder).EnumerateFiles())
                {
                    if (file.Length is 0 or > MaxFile || !TextFiles.Contains(file.Extension) || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    if (guard._before.Count >= MaxFiles || total + file.Length > MaxTotal) return guard;
                    try { guard._before[file.FullName] = (File.ReadAllBytes(file.FullName), file.LastWriteTimeUtc); total += file.Length; }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return guard;
    }

    /// <summary>Archivos que el último comando cambió o quitó (sin contar los que se restauraron).</summary>
    public IReadOnlyList<string> Touched { get; private set; } = [];

    /// <summary>Aviso para el modelo, o null si el comando no tocó archivos de texto que ya existían.</summary>
    public (string? Notice, bool Emptied) Review()
    {
        List<string> emptied = [], blocked = [], changed = [], deleted = [];
        string? folder = null;
        foreach (var (path, (content, written)) in _before)
        {
            try
            {
                var now = new FileInfo(path);
                var relative = Path.GetRelativePath(_root, path);
                if (now.Exists && now.Length == content.Length && now.LastWriteTimeUtc == written) continue;
                if (now.Exists && now.Length == 0)
                {
                    try { File.WriteAllBytes(path, content); emptied.Add(relative); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { blocked.Add(relative); Save(relative, content); }
                    continue;
                }
                if (now.Exists && now.Length == content.Length && File.ReadAllBytes(path).AsSpan().SequenceEqual(content)) continue;
                Save(relative, content);
                (now.Exists ? changed : deleted).Add(relative);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        Touched = [.. changed, .. deleted];
        var text = new StringBuilder();
        if (emptied.Count > 0)
            text.AppendLine($"[Nexora] ATENCIÓN: el comando dejó vacíos {emptied.Count} archivos ({List(emptied)}). Nexora ya les devolvió su contenido anterior: NO los vuelvas a crear. " +
                "No edites archivos con comandos de consola: usa workspace_edit_file o workspace_multi_edit. (Abrir un archivo para escribir y leerlo en la misma orden lo vacía antes de leerlo.)");
        if (blocked.Count > 0) text.AppendLine($"[Nexora] ATENCIÓN: el comando dejó vacíos {List(blocked)} y no se pudieron restaurar. Su contenido anterior está en {folder}.");
        if (changed.Count > 0) text.AppendLine($"[Nexora] El comando modificó {changed.Count} archivos: {List(changed)}. Comprueba que siguen completos.");
        if (deleted.Count > 0) text.AppendLine($"[Nexora] El comando quitó {deleted.Count} archivos: {List(deleted)}.");
        if (changed.Count + deleted.Count > 0) text.AppendLine($"Copia de cómo estaban antes: {folder}");
        return (text.Length == 0 ? null : text.ToString().TrimEnd(), emptied.Count + blocked.Count > 0);

        void Save(string relative, byte[] content)
        {
            folder ??= Path.Combine(AppStateStore.DataDirectory, "backups", "consola", $"{DateTimeOffset.Now:yyyyMMdd-HHmmssfff}-{Guid.NewGuid().ToString("N")[..6]}");
            var copy = Path.Combine(folder, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.WriteAllBytes(copy, content);
        }
        static string List(List<string> files) => string.Join(", ", files.Take(12)) + (files.Count > 12 ? $" y {files.Count - 12} más" : string.Empty);
    }
}
