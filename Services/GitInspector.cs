using System.Globalization;

namespace NexoraAI.Services;

internal sealed record GitFileChange(string Path, char Code, bool Staged, int? Added, int? Removed, string? PreviousPath);
internal sealed record GitSnapshot(string Branch, IReadOnlyList<GitFileChange> Files);

internal static class GitInspector
{
    public static async Task<GitSnapshot> ReadAsync(string workspace, CancellationToken token = default)
    {
        var results = await Task.WhenAll(
            ProjectChecks.RunAsync(workspace, "git branch", token),
            ProjectChecks.RunAsync(workspace, "git inspector status", token),
            ProjectChecks.RunAsync(workspace, "git inspector changes", token),
            ProjectChecks.RunAsync(workspace, "git inspector staged", token),
            ProjectChecks.RunAsync(workspace, "git inspector prefix", token));
        if (results.FirstOrDefault(result => !result.Passed) is { } failure)
            throw new InvalidOperationException(failure.TimedOut ? "Git tardó demasiado." : failure.Output.Trim());
        return Parse(results[0].Output.Trim(), results[1].RawOutput!, results[2].RawOutput!, results[3].RawOutput!, results[4].Output.Trim());
    }

    /// <param name="prefix">Carpeta del proyecto dentro del repositorio ("web/"): "status" da rutas desde la raíz del
    /// repositorio y el resto de Nexora usa rutas relativas al proyecto.</param>
    internal static GitSnapshot Parse(string branch, string status, string workingDiff, string stagedDiff, string prefix = "")
    {
        string Relative(string value) => prefix.Length > 0 && value.StartsWith(prefix, StringComparison.Ordinal) ? value[prefix.Length..] : value;
        var working = ReadCounts(workingDiff);
        var staged = ReadCounts(stagedDiff);
        var rows = new List<GitFileChange>();
        var records = status.Split('\0');
        for (var i = 0; i < records.Length; i++)
        {
            var entry = records[i];
            if (entry.Length < 4 || entry[2] != ' ') continue;
            var path = Relative(entry[3..]);
            var indexCode = entry[0];
            var workCode = entry[1];
            var renamed = indexCode is 'R' or 'C' || workCode is 'R' or 'C';
            var previous = renamed && i + 1 < records.Length ? Relative(records[++i]) : null;
            if (indexCode == '!' || workCode == '!') continue;

            if (indexCode == '?')
                Add('?', false, working);
            else if (indexCode == 'U' || workCode == 'U' || entry[..2] is "AA" or "DD")
                Add('U', false, working);
            else
            {
                if (indexCode != ' ') Add(indexCode, true, staged);
                if (workCode != ' ') Add(workCode, false, working);
            }

            void Add(char code, bool isStaged, Dictionary<string, (int? Added, int? Removed)> counts)
            {
                counts.TryGetValue(path, out var lines);
                rows.Add(new GitFileChange(path, code, isStaged, lines.Added, lines.Removed, previous));
            }
        }
        return new GitSnapshot(branch, rows);
    }

    private static Dictionary<string, (int? Added, int? Removed)> ReadCounts(string output)
    {
        var counts = new Dictionary<string, (int?, int?)>(StringComparer.Ordinal);
        var records = output.Split('\0');
        for (var i = 0; i < records.Length; i++)
        {
            var parts = records[i].Split('\t', 3);
            if (parts.Length != 3) continue;
            var path = parts[2];
            if (path.Length == 0)
            {
                // Under -z, renames have two NUL-delimited paths after the empty field.
                if (i + 2 >= records.Length) break;
                path = records[i + 2];
                i += 2;
            }
            counts[path] = (ParseNumber(parts[0]), ParseNumber(parts[1]));
        }
        return counts;
    }

    private static int? ParseNumber(string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
}
