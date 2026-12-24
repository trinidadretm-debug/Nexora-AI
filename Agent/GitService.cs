using System.Diagnostics;
using System.Text;

namespace NexoraAI.Agent;

public sealed record GitResult(int ExitCode, string Output, string Error)
{
    public bool Ok => ExitCode == 0;
}

/// <summary>Operaciones Git del inspector (diff, preparar, revertir, commit) con git.exe.</summary>
public static class GitService
{
    public static async Task<GitResult> RunAsync(string workspace, CancellationToken token, params string[] args)
    {
        var start = new ProcessStartInfo("git.exe")
        {
            WorkingDirectory = workspace,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in new[] { "--no-optional-locks", "--literal-pathspecs", "-c", "core.quotepath=false", "-c", "color.ui=false" }.Concat(args))
            start.ArgumentList.Add(arg);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        try
        {
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync(token);
            var stderr = process.StandardError.ReadToEndAsync(token);
            try { await process.WaitForExitAsync(token); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }
            return new GitResult(process.ExitCode, await stdout, await stderr);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new GitResult(-1, string.Empty, "Git no está instalado o no está en PATH.");
        }
    }

    public static async Task<string?> BranchAsync(string workspace, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace)) return null;
        var result = await RunAsync(workspace, token, "rev-parse", "--abbrev-ref", "HEAD");
        if (result.Ok) return result.Output.Trim() is "HEAD" ? "HEAD desacoplado" : result.Output.Trim();
        // Repositorio sin commits todavía.
        var symbolic = await RunAsync(workspace, token, "symbolic-ref", "--short", "HEAD");
        return symbolic.Ok ? symbolic.Output.Trim() : null;
    }

    public static async Task<string> DiffAsync(string workspace, string path, bool staged, bool untracked, CancellationToken token = default)
    {
        GitResult result;
        if (untracked)
            result = await RunAsync(workspace, token, "diff", "--no-ext-diff", "--no-index", "--", "/dev/null", path);
        else if (staged)
            result = await RunAsync(workspace, token, "diff", "--no-ext-diff", "--cached", "--", path);
        else
            result = await RunAsync(workspace, token, "diff", "--no-ext-diff", "--", path);
        var text = result.Output;
        return string.IsNullOrWhiteSpace(text) ? (string.IsNullOrWhiteSpace(result.Error) ? "(sin diferencias de texto)" : result.Error) : text;
    }

    // "add -A -- .": si el proyecto es una subcarpeta del repositorio, no se preparan cambios de fuera.
    public static Task<GitResult> StageAsync(string workspace, string? path) =>
        RunAsync(workspace, default, "add", "-A", "--", path ?? ".");

    public static async Task<GitResult> UnstageAsync(string workspace, string path, string? previousPath = null)
    {
        // Sin commits todavía no hay HEAD del que restaurar el índice.
        if (!(await RunAsync(workspace, default, "rev-parse", "--verify", "-q", "HEAD")).Ok)
            return await RunAsync(workspace, default, "rm", "--cached", "-f", "--quiet", "--", path);
        return previousPath is null
            ? await RunAsync(workspace, default, "restore", "--staged", "--", path)
            : await RunAsync(workspace, default, "restore", "--staged", "--", path, previousPath);
    }

    /// <summary>Descarta los cambios de un archivo. Los archivos nuevos se envían a la Papelera de reciclaje.</summary>
    public static async Task<GitResult> RevertAsync(string workspace, string path, char code, string? previousPath = null)
    {
        var full = Path.GetFullPath(Path.Combine(workspace, path));
        if (code is '?' or 'A' or 'R' or 'C')
        {
            // Renombrado: primero vuelve el archivo original; el nombre nuevo no existe en HEAD.
            if (code == 'R' && previousPath is not null)
            {
                var original = await RunAsync(workspace, default, "restore", "--source=HEAD", "--staged", "--worktree", "--", previousPath);
                if (!original.Ok) return original;
            }
            if (code != '?')
            {
                var removed = await RunAsync(workspace, default, "rm", "--cached", "-f", "--quiet", "--", path);
                if (!removed.Ok) return removed;
            }
            if (File.Exists(full))
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(full,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            return new GitResult(0, "Archivo enviado a la Papelera.", string.Empty);
        }
        // Archivo nuevo ya preparado y editado después: no está en HEAD, se vuelve a la versión preparada.
        var inHead = await RunAsync(workspace, default, "cat-file", "-e", "HEAD:./" + path);
        return inHead.Ok
            ? await RunAsync(workspace, default, "restore", "--source=HEAD", "--staged", "--worktree", "--", path)
            : await RunAsync(workspace, default, "restore", "--worktree", "--", path);
    }

    public static Task<GitResult> CommitAsync(string workspace, string message) =>
        RunAsync(workspace, default, "commit", "-m", message);
}
