using System.Diagnostics;
using System.Text;
using NexoraAI.Services;

namespace NexoraAI.Agent;

public sealed record CheckpointChange(string Path, char Kind, string Detail);
public sealed record CheckpointRestoreResult(int Restored, int Preserved);

/// <summary>
/// Puntos de control por ejecución para poder deshacer todo lo que hizo el agente.
/// En repos Git se guarda una instantánea completa del árbol de trabajo (incluidos archivos nuevos no ignorados)
/// como commit huérfano en refs/nexora/checkpoints/*, sin tocar el índice, las ramas ni el stash del usuario.
/// Sin Git se usan las copias de seguridad que el motor guarda antes de cada edición.
/// </summary>
public static class Checkpoints
{
    private static readonly Dictionary<string, string> Identity = new()
    {
        ["GIT_AUTHOR_NAME"] = "Nexora AI", ["GIT_AUTHOR_EMAIL"] = "nexora@localhost",
        ["GIT_COMMITTER_NAME"] = "Nexora AI", ["GIT_COMMITTER_EMAIL"] = "nexora@localhost"
    };

    public static async Task<string?> CreateAsync(string workspace, string runLabel)
    {
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace)) return null;
        if (await GitService.BranchAsync(workspace) is null) return "files";
        var tree = await SnapshotTreeAsync(workspace);
        if (tree is null) return "files";
        var head = await Git(workspace, null, "rev-parse", "--verify", "-q", "HEAD");
        var args = new List<string> { "commit-tree", tree, "-m", "Nexora checkpoint " + runLabel };
        if (head.Ok) { args.Add("-p"); args.Add(head.Output.Trim()); }
        var commit = await Git(workspace, Identity, [.. args]);
        if (!commit.Ok) return "files";
        var sha = commit.Output.Trim();
        await Git(workspace, null, "update-ref", $"refs/nexora/checkpoints/{DateTime.UtcNow:yyyyMMddHHmmss}-{sha[..8]}", sha);
        return "git:" + sha;
    }

    /// <summary>Lista lo que se restauraría: cambios desde el punto de control hasta el estado actual.</summary>
    public static async Task<IReadOnlyList<CheckpointChange>> PreviewAsync(string workspace, string checkpoint, string? afterCheckpoint, IEnumerable<ConversationMessage> runMessages)
    {
        if (checkpoint.StartsWith("git:", StringComparison.Ordinal))
        {
            if (afterCheckpoint is not { } after || !after.StartsWith("git:", StringComparison.Ordinal))
                return [new CheckpointChange(string.Empty, '!', "No hay instantánea final; se conserva el estado actual por seguridad.")];
            var current = await SnapshotTreeAsync(workspace);
            if (current is null) throw new InvalidOperationException("No se pudo inspeccionar el árbol de trabajo actual.");
            var diff = await Git(workspace, null, "diff", "--name-status", "--no-renames", "--relative", "-z", checkpoint[4..], after[4..]);
            if (!diff.Ok) throw new InvalidOperationException("No se pudieron comparar las instantáneas: " + diff.Error.Trim());
            var parts = diff.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            var changes = new List<CheckpointChange>();
            for (var i = 0; i + 1 < parts.Length; i += 2)
            {
                var kind = parts[i][0];
                var path = parts[i + 1];
                var currentDiff = await Git(workspace, null, "diff", "--quiet", after[4..], current, "--", path);
                if (currentDiff.ExitCode > 1) throw new InvalidOperationException("No se pudo comprobar un archivo: " + currentDiff.Error.Trim());
                changes.Add(currentDiff.ExitCode == 1
                    ? new CheckpointChange(path, '!', "cambio posterior a la ejecución; se conservará")
                    : new CheckpointChange(path, kind, kind switch
                {
                    'A' => "creado por la ejecución → se enviará a la Papelera",
                    'D' => "borrado por la ejecución → se restaurará",
                    _ => "modificado → vuelve a la versión anterior"
                }));
            }
            return changes;
        }
        var fileChanges = new List<CheckpointChange>();
        foreach (var entry in FileBackups(runMessages))
        {
            var actual = await FileHashAsync(ResolveWorkspacePath(workspace, entry.Path));
            fileChanges.Add(actual is null || entry.ExpectedHash is null || !actual.Equals(entry.ExpectedHash, StringComparison.OrdinalIgnoreCase)
                ? new CheckpointChange(entry.Path, '!', "archivo cambiado después de la edición o sin huella verificable; se conservará")
                : new CheckpointChange(entry.Path, entry.Backup is null ? 'A' : 'M',
                    entry.Backup is null ? "creado por el agente → se enviará a la Papelera" : "editado por el agente → se restaurará la copia"));
        }
        return fileChanges;
    }

    public static async Task<CheckpointRestoreResult> RestoreAsync(string workspace, string checkpoint, string? afterCheckpoint, IEnumerable<ConversationMessage> runMessages)
    {
        var restored = 0;
        var preserved = 0;
        if (checkpoint.StartsWith("git:", StringComparison.Ordinal))
        {
            var sha = checkpoint[4..];
            if (afterCheckpoint is not { } after || !after.StartsWith("git:", StringComparison.Ordinal)) return new(0, 1);
            foreach (var change in await PreviewAsync(workspace, checkpoint, afterCheckpoint, runMessages))
            {
                if (change.Kind == '!') { preserved++; continue; }
                var current = await SnapshotTreeAsync(workspace);
                if (current is null) throw new InvalidOperationException("No se pudo inspeccionar el árbol de trabajo actual.");
                var unchanged = await Git(workspace, null, "diff", "--quiet", after[4..], current, "--", change.Path);
                if (unchanged.ExitCode == 1) { preserved++; continue; }
                if (unchanged.ExitCode > 1) throw new InvalidOperationException("No se pudo verificar el archivo antes de restaurarlo: " + unchanged.Error.Trim());
                if (change.Kind == 'A') Recycle(Path.Combine(workspace, change.Path));
                else
                {
                    // Solo el árbol de trabajo: el índice (staging) del usuario no se toca.
                    var result = await Git(workspace, null, "restore", $"--source={sha}", "--worktree", "--", change.Path);
                    if (!result.Ok) throw new InvalidOperationException($"No se pudo restaurar {change.Path}: {result.Error.Trim()}");
                }
                restored++;
            }
            return new(restored, preserved);
        }
        foreach (var entry in FileBackups(runMessages))
        {
            var full = ResolveWorkspacePath(workspace, entry.Path);
            var actual = await FileHashAsync(full);
            if (actual is null || entry.ExpectedHash is null || !actual.Equals(entry.ExpectedHash, StringComparison.OrdinalIgnoreCase))
            { preserved++; continue; }
            if (entry.Backup is null) Recycle(full);
            else if (File.Exists(entry.Backup)) File.Copy(entry.Backup, full, overwrite: true);
            else { preserved++; continue; }
            restored++;
        }
        return new(restored, preserved);
    }

    private sealed record FileBackup(string Path, string? Backup, string? ExpectedHash);

    /// <summary>Primera copia de seguridad de cada archivo editado en la ejecución (null = archivo nuevo).</summary>
    private static IEnumerable<FileBackup> FileBackups(IEnumerable<ConversationMessage> messages)
    {
        var entries = new Dictionary<string, FileBackup>(StringComparer.OrdinalIgnoreCase);
        foreach (var message in messages.Where(m => m.Role == "tool" && m.ToolChanged))
        {
            var lines = message.Content.Replace("\r\n", "\n").Split('\n');
            var saved = message.ToolChangedPath;
            if (saved is null && lines.FirstOrDefault(l => l.StartsWith("Archivo guardado: ", StringComparison.Ordinal)) is { } savedLine)
                saved = savedLine["Archivo guardado: ".Length..].Trim();
            var backup = lines.FirstOrDefault(l => l.StartsWith("Respaldo: ", StringComparison.Ordinal));
            if (saved is null || (backup is null && !entries.ContainsKey(saved))) continue;
            var value = backup is null ? null : backup["Respaldo: ".Length..].Trim();
            string? backupPath = null;
            if (value is not null && value != "archivo nuevo")
            {
                var backupRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(AppStateStore.DataDirectory, "backups")));
                backupPath = Path.GetFullPath(value);
                if (!backupPath.StartsWith(backupRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            }
            if (entries.TryGetValue(saved, out var existing))
                entries[saved] = existing with { ExpectedHash = message.ToolChangedHash ?? existing.ExpectedHash };
            else entries[saved] = new FileBackup(saved, value == "archivo nuevo" ? null : backupPath, message.ToolChangedHash);
        }
        return entries.Values;
    }

    private static string ResolveWorkspacePath(string workspace, string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Contains(':'))
            throw new InvalidOperationException("La ruta del punto de control no es relativa al proyecto.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        var full = Path.GetFullPath(Path.Combine(root, relative));
        var rootPrefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!full.Equals(root, StringComparison.OrdinalIgnoreCase)
            && !full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("La ruta del punto de control queda fuera del proyecto.");
        var current = root;
        foreach (var part in Path.GetRelativePath(root, full).Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("La ruta del punto de control atraviesa un enlace simbólico.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return full;
    }

    private static async Task<string?> FileHashAsync(string path)
    {
        try
        {
            await using var stream = File.OpenRead(path);
            return Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(stream));
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void Recycle(string path)
    {
        if (File.Exists(path))
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
    }

    /// <summary>Árbol Git del estado actual (con archivos nuevos no ignorados) usando un índice temporal.</summary>
    private static async Task<string?> SnapshotTreeAsync(string workspace)
    {
        var index = Path.Combine(Path.GetTempPath(), "nexora-index-" + Guid.NewGuid().ToString("N"));
        var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = index };
        try
        {
            await Git(workspace, env, "read-tree", "HEAD"); // acelera; falla sin commits y no importa
            var add = await Git(workspace, env, "add", "-A", "--", ".");
            if (!add.Ok) return null;
            var tree = await Git(workspace, env, "write-tree");
            return tree.Ok ? tree.Output.Trim() : null;
        }
        finally { try { File.Delete(index); } catch { } }
    }

    private static async Task<GitResult> Git(string workspace, IReadOnlyDictionary<string, string>? env, params string[] args)
    {
        var start = new ProcessStartInfo("git.exe")
        {
            WorkingDirectory = workspace, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in new[] { "--no-optional-locks", "--literal-pathspecs", "-c", "core.quotepath=false", "-c", "core.autocrlf=false", "-c", "core.safecrlf=false" }.Concat(args))
            start.ArgumentList.Add(arg);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var (key, value) in env ?? new Dictionary<string, string>()) start.Environment[key] = value;
        try
        {
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            return new GitResult(process.ExitCode, await stdout, await stderr);
        }
        catch (System.ComponentModel.Win32Exception) { return new GitResult(-1, string.Empty, "Git no está disponible."); }
    }
}
