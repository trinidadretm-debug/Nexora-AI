using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NexoraAI.Services;

namespace NexoraAI.Agent;

/// <summary>Búsqueda regex paralela y árbol de directorios del proyecto.</summary>
public sealed class FileSearchTools : IToolExecutor
{
    public IEnumerable<JsonElement> GetDefinitions(AppState state)
    {
        if (!state.FileSystemEnabled || !ToolHelpers.HasWorkspace(state.WorkspacePath)) yield break;
        yield return ToolHelpers.Definition("fs_regex_search",
            "Búsqueda regex ultrarrápida y paralela en los archivos de texto del proyecto. Devuelve ruta:línea: texto.",
            new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["pattern"] = new { type = "string", description = "Expresión regular .NET." },
                    ["glob"] = new { type = "string", description = "Filtro de archivo, p. ej. *.cs o *.ts" },
                    ["directory"] = new { type = "string", description = "Ruta relativa a la raiz del proyecto seleccionado; usa . para la raiz y no inventes subcarpetas." },
                    ["case_sensitive"] = new { type = "boolean" },
                    ["max_results"] = new { type = "integer", minimum = 1, maximum = 500 }
                },
                required = new[] { "pattern" },
                additionalProperties = false
            });
        yield return ToolHelpers.Definition("fs_tree",
            "Muestra el árbol de directorios del proyecto (omite dependencias y compilaciones).",
            new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["directory"] = new { type = "string", description = "Ruta relativa a la raiz del proyecto seleccionado; usa . para la raiz y no inventes subcarpetas." },
                    ["depth"] = new { type = "integer", minimum = 1, maximum = 8 }
                },
                additionalProperties = false
            });
    }

    public bool Handles(string toolName) => toolName is "fs_regex_search" or "fs_tree";

    public async Task<ToolExecution> ExecuteAsync(ChatToolCall call, AppState state, Func<string, string, Task<bool>> confirm, CancellationToken cancellationToken)
    {
        using var args = ToolHelpers.ParseArguments(call.Function.Arguments);
        var root = args.RootElement;
        var directory = ToolHelpers.Resolve(state.WorkspacePath, ToolHelpers.GetString(root, "directory"));
        if (!Directory.Exists(directory)) return "Error: la carpeta no existe.";
        return call.Function.Name == "fs_tree"
            ? Tree(state.WorkspacePath, directory, Math.Clamp(ToolHelpers.GetInt(root, "depth") ?? 3, 1, 8))
            : await SearchAsync(state.WorkspacePath, directory, root, cancellationToken);
    }

    private static async Task<ToolExecution> SearchAsync(string workspace, string directory, JsonElement args, CancellationToken token)
    {
        var pattern = ToolHelpers.GetString(args, "pattern");
        if (string.IsNullOrEmpty(pattern)) return "Error: falta el patrón.";
        var caseSensitive = args.TryGetProperty("case_sensitive", out var cs) && cs.ValueKind == JsonValueKind.True;
        Regex regex;
        try { regex = new Regex(pattern, (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase) | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)); }
        catch (ArgumentException error) { return "Error: expresión regular inválida. " + error.Message; }
        var glob = ToolHelpers.GetString(args, "glob");
        Regex? globRegex = string.IsNullOrWhiteSpace(glob) ? null
            : CodeTools.GlobPattern(glob);
        var max = Math.Clamp(ToolHelpers.GetInt(args, "max_results") ?? 100, 1, 500);

        var files = EnumerateFiles(workspace, directory).Where(file => globRegex is null || globRegex.IsMatch(Path.GetRelativePath(workspace, file).Replace('\\', '/'))
            // El modelo también escribe el filtro relativo a la carpeta que indicó.
            || globRegex.IsMatch(Path.GetRelativePath(directory, file).Replace('\\', '/'))).Take(50_000).ToList();
        var results = new ConcurrentBag<(string File, int Line, string Text)>();
        var count = 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            await Parallel.ForEachAsync(files, new ParallelOptions { CancellationToken = stop.Token, MaxDegreeOfParallelism = Environment.ProcessorCount },
                async (file, ct) =>
                {
                    var info = new FileInfo(file);
                    if (info.Length is 0 or > 2_000_000) return;
                    string content;
                    try { content = await File.ReadAllTextAsync(file, ct); } catch { return; }
                    if (content.AsSpan(0, Math.Min(content.Length, 4096)).Contains('\0')) return;
                    var number = 0;
                    foreach (var line in content.Split('\n'))
                    {
                        number++;
                        bool match;
                        try { match = regex.IsMatch(line); } catch (RegexMatchTimeoutException) { return; }
                        if (!match) continue;
                        results.Add((Path.GetRelativePath(workspace, file), number, line.TrimEnd('\r').Trim()));
                        if (Interlocked.Increment(ref count) >= max) { stop.Cancel(); return; }
                    }
                });
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }

        if (results.IsEmpty) return $"Sin coincidencias en {files.Count} archivos.";
        var output = new StringBuilder();
        foreach (var (file, line, text) in results.OrderBy(r => r.File, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Line).Take(max))
            output.Append(file).Append(':').Append(line).Append(": ").AppendLine(text.Length > 300 ? text[..300] + "…" : text);
        if (count >= max) output.AppendLine($"… límite de {max} resultados alcanzado …");
        return new ToolExecution(output.ToString(), Summary: $"{Math.Min(count, max)} coincidencias en {files.Count} archivos");
    }

    internal static IEnumerable<string> EnumerateFiles(string workspace, string directory)
    {
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.TryPop(out var current))
        {
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(current).ToArray(); } catch { continue; }
            foreach (var entry in entries)
            {
                var name = Path.GetFileName(entry);
                FileAttributes attributes;
                try { attributes = File.GetAttributes(entry); } catch { continue; }
                if ((attributes & FileAttributes.ReparsePoint) != 0 || ToolHelpers.IsSecretPath(workspace, entry)) continue;
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (!ToolHelpers.IgnoredDirectories.Contains(name)) pending.Push(entry);
                }
                else if (!ToolHelpers.IsSecretName(name)) yield return entry;
            }
        }
    }

    private static ToolExecution Tree(string workspace, string directory, int depth)
    {
        var output = new StringBuilder();
        output.AppendLine(Path.GetRelativePath(workspace, directory) is "." ? Path.GetFileName(workspace) + "/" : Path.GetRelativePath(workspace, directory) + "/");
        var lines = 0;
        void Walk(string current, string indent, int level)
        {
            if (level > depth || lines > 800) return;
            string[] entries;
            try { entries = Directory.EnumerateFileSystemEntries(current).OrderBy(e => !Directory.Exists(e)).ThenBy(e => e, StringComparer.OrdinalIgnoreCase).ToArray(); }
            catch { return; }
            foreach (var entry in entries)
            {
                var name = Path.GetFileName(entry);
                var isDir = Directory.Exists(entry);
                if ((isDir && (ToolHelpers.IgnoredDirectories.Contains(name) || ToolHelpers.IsReparsePoint(entry)))
                    || ToolHelpers.IsSecretPath(workspace, entry)) continue;
                if (++lines > 800) { output.AppendLine(indent + "…"); return; }
                output.Append(indent).Append(isDir ? "📁 " : "  ").AppendLine(name + (isDir ? "/" : string.Empty));
                if (isDir) Walk(entry, indent + "  ", level + 1);
            }
        }
        Walk(directory, "  ", 1);
        return output.ToString();
    }
}
