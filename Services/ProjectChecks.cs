using System.Diagnostics;
using System.Text;

namespace NexoraAI.Services;

public sealed partial record CheckResult(string Command, int? ExitCode, bool TimedOut, string Output, string? RawOutput = null)
{
    /// <summary>
    /// Script de prueba de relleno (p. ej. "echo Tests no configurados" con código 0): no prueba nada, así que no
    /// puede contar como comprobación satisfactoria aunque termine bien.
    /// </summary>
    public bool IsPlaceholder => ExitCode == 0
        && (Command.StartsWith("npm", StringComparison.Ordinal) || Command.StartsWith("pnpm", StringComparison.Ordinal))
        && Placeholder().IsMatch(Output);

    public bool Passed => ExitCode == 0 && !TimedOut && !IsPlaceholder;

    [System.Text.RegularExpressions.GeneratedRegex(
        @"no test specified|(?:tests?|pruebas?)\s+no\s+(?:configurad|definid|especificad|implementad)|no\s+(?:hay\s+)?(?:tests?|pruebas?)\s+(?:configurad|definid|especificad)|no tests? (?:configured|defined|found|yet)|tests? not (?:configured|implemented)|(?:build|command)\s+(?:command\s+)?not (?:configured|implemented)|build\s+no\s+configurad|placeholder",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex Placeholder();

    public override string ToString() =>
        $"{Command} · {(TimedOut ? "tiempo agotado" : $"código de salida {ExitCode}")}\n{Output}";
}

internal static class ProjectChecks
{
    /// <param name="Signal">Archivos que indican que la comprobación aplica al proyecto (patrones de nombre, p. ej. "go.mod" o "*.php").</param>
    /// <param name="PerFile">Si se indica, la herramienta se ejecuta una vez por archivo que coincida (p. ej. php -l solo acepta un archivo).</param>
    private sealed record Check(string Tool, string[] Args, bool RunsProjectCode = true, string[]? Signal = null, string[]? PerFile = null);
    private static readonly Dictionary<string, Check> Commands = new(StringComparer.Ordinal)
    {
        ["dotnet build"] = new("dotnet.exe", ["build", "--no-restore"], Signal: ["*.csproj", "*.sln", "*.slnx", "*.fsproj", "*.vbproj"]),
        ["dotnet test"] = new("dotnet.exe", ["test", "--no-restore"], Signal: ["*.csproj", "*.sln", "*.slnx", "*.fsproj"]),
        ["npm test"] = new("npm.cmd", ["test", "--ignore-scripts"], Signal: ["package.json"]),
        ["npm run build"] = new("npm.cmd", ["run", "build", "--ignore-scripts"], Signal: ["package.json"]),
        ["pnpm test"] = new("pnpm.cmd", ["test"], Signal: ["pnpm-lock.yaml", "pnpm-workspace.yaml"]),
        ["pnpm run build"] = new("pnpm.cmd", ["run", "build"], Signal: ["pnpm-lock.yaml", "pnpm-workspace.yaml"]),
        // Sintaxis sin ejecutar el código del proyecto: seguras y útiles cuando no hay pruebas.
        ["php lint"] = new("php.exe", ["-l"], false, Signal: ["*.php"], PerFile: ["*.php"]),
        ["node check"] = new("node.exe", ["--check"], false, Signal: ["*.js", "*.mjs", "*.cjs"], PerFile: ["*.js", "*.mjs", "*.cjs"]),
        ["python compile"] = new("python.exe", ["-m", "compileall", "-q", "-x", @"[\\/](\.?venv|env|node_modules|\.git|build|dist)[\\/]", "."], false, Signal: ["*.py"]),
        ["typescript check"] = new("npx.cmd", ["--no-install", "tsc", "--noEmit"], false, Signal: ["tsconfig.json"]),
        ["composer validate"] = new("composer.bat", ["validate", "--no-interaction", "--no-check-publish"], false, Signal: ["composer.json"]),
        ["go vet"] = new("go.exe", ["vet", "./..."], Signal: ["go.mod"]),
        // Ejecutan código del proyecto (pruebas o compilación con scripts): piden confirmación como npm test.
        ["pytest"] = new("python.exe", ["-m", "pytest", "-q"], Signal: ["pytest.ini", "conftest.py", "pyproject.toml", "test_*.py", "*_test.py"]),
        ["python unittest"] = new("python.exe", ["-m", "unittest", "discover", "-v"], Signal: ["test_*.py", "*_test.py"]),
        ["composer test"] = new("composer.bat", ["test", "--no-interaction"], Signal: ["composer.json"]),
        ["phpunit"] = new("php.exe", ["vendor/bin/phpunit"], Signal: ["phpunit.xml", "phpunit.xml.dist"]),
        ["go build"] = new("go.exe", ["build", "./..."], Signal: ["go.mod"]),
        ["go test"] = new("go.exe", ["test", "./..."], Signal: ["go.mod"]),
        ["cargo build"] = new("cargo.exe", ["build"], Signal: ["Cargo.toml"]),
        ["cargo test"] = new("cargo.exe", ["test"], Signal: ["Cargo.toml"]),
        ["mvn test"] = new("mvn.cmd", ["-q", "-B", "test"], Signal: ["pom.xml"]),
        ["gradle test"] = new("gradle.bat", ["test", "--console=plain"], Signal: ["build.gradle", "build.gradle.kts"]),
        ["git branch"] = new("git.exe", ["--no-optional-locks", "-c", "core.fsmonitor=false", "branch", "--show-current"], false),
        ["git status"] = new("git.exe", ["--no-optional-locks", "-c", "core.fsmonitor=false", "status", "--short"], false, Signal: [".git"]),
        ["git diff --stat"] = new("git.exe", ["--no-optional-locks", "-c", "core.fsmonitor=false", "diff", "--no-ext-diff", "--no-textconv", "--stat"], false, Signal: [".git"]),
        ["git inspector status"] = new("git.exe", ["--no-optional-locks", "-c", "core.fsmonitor=false", "status", "--porcelain=v1", "-z", "--untracked-files=all", "--", "."], false),
        ["git inspector prefix"] = new("git.exe", ["--no-optional-locks", "rev-parse", "--show-prefix"], false),
        ["git inspector changes"] = new("git.exe", ["--no-optional-locks", "-c", "core.fsmonitor=false", "diff", "--no-ext-diff", "--no-textconv", "--relative", "--numstat", "-z"], false),
        ["git inspector staged"] = new("git.exe", ["--no-optional-locks", "-c", "core.fsmonitor=false", "diff", "--no-ext-diff", "--no-textconv", "--cached", "--relative", "--numstat", "-z"], false)
    };

    public static IEnumerable<string> Available => Commands.Keys.Where(command =>
        command != "git branch" && !command.StartsWith("git inspector ", StringComparison.Ordinal));
    public static bool NeedsApproval(string command) => Commands[command].RunsProjectCode;

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "vendor", "bin", "obj", "dist", "build", "target", ".venv", "venv", "env",
        "__pycache__", ".nexora", ".playwright-mcp", ".idea", ".vs", ".next", ".nuxt", "coverage"
    };

    /// <summary>Comprobaciones que encajan con los archivos del proyecto y cuya herramienta está instalada.</summary>
    public static IReadOnlyList<string> ApplicableFor(string? workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace)) return [];
        var names = ProjectFileNames(workspace, 4_000);
        return Available.Where(command =>
        {
            var check = Commands[command];
            if (check.Signal is { } signal && !signal.Any(pattern => pattern == ".git"
                    ? Directory.Exists(Path.Combine(workspace, ".git")) || File.Exists(Path.Combine(workspace, ".git"))
                    : names.Any(name => Matches(name, pattern))))
                return false;
            return TryResolveTool(check.Tool, workspace) is not null;
        }).ToList();
    }

    /// <summary>Definición de workspace_run_check con la lista de comprobaciones útiles en esta carpeta.</summary>
    public static string ToolDefinition(string workspace)
    {
        var checks = ApplicableFor(workspace);
        if (checks.Count == 0) checks = ["git status"];
        var safe = checks.Where(c => !Commands[c].RunsProjectCode).ToList();
        var description = "Ejecuta una comprobación permitida en la carpeta del proyecto y cuenta como verificación si termina bien. " +
                          "Solo aparecen las que encajan con este proyecto y están instaladas." +
                          (safe.Count > 0 ? $" Sin ejecutar el código del proyecto: {string.Join(", ", safe)}." : string.Empty) +
                          " Un script de prueba de relleno no cuenta como verificación.";
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            type = "function",
            function = new
            {
                name = "workspace_run_check",
                description,
                parameters = new
                {
                    type = "object",
                    properties = new { check = new { type = "string", @enum = checks } },
                    required = new[] { "check" },
                    additionalProperties = false
                }
            }
        });
    }

    private static List<string> ProjectFileNames(string workspace, int max)
    {
        var names = new List<string>();
        var pending = new Stack<(string Path, int Depth)>([(workspace, 0)]);
        while (pending.Count > 0 && names.Count < max)
        {
            var (dir, depth) = pending.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir)) { names.Add(Path.GetFileName(file)); if (names.Count >= max) break; }
                if (depth < 6)
                    foreach (var sub in Directory.EnumerateDirectories(dir))
                        if (!SkippedDirectories.Contains(Path.GetFileName(sub))) pending.Push((sub, depth + 1));
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }
        return names;
    }

    private static List<string> ProjectFiles(string workspace, string[] patterns, int max)
    {
        var files = new List<string>();
        var pending = new Stack<(string Path, int Depth)>([(workspace, 0)]);
        while (pending.Count > 0 && files.Count < max)
        {
            var (dir, depth) = pending.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    var name = Path.GetFileName(file);
                    if (name.EndsWith(".min.js", StringComparison.OrdinalIgnoreCase)) continue;
                    if (patterns.Any(p => Matches(name, p))) files.Add(file);
                    if (files.Count >= max) break;
                }
                if (depth < 8)
                    foreach (var sub in Directory.EnumerateDirectories(dir))
                        if (!SkippedDirectories.Contains(Path.GetFileName(sub))) pending.Push((sub, depth + 1));
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }
        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files;
    }

    private static bool Matches(string name, string pattern) => pattern.StartsWith('*')
        ? name.EndsWith(pattern[1..], StringComparison.OrdinalIgnoreCase)
        : pattern.EndsWith('*') ? name.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase)
        : pattern.Contains('*')
            ? name.StartsWith(pattern[..pattern.IndexOf('*')], StringComparison.OrdinalIgnoreCase) && name.EndsWith(pattern[(pattern.IndexOf('*') + 1)..], StringComparison.OrdinalIgnoreCase)
            : name.Equals(pattern, StringComparison.OrdinalIgnoreCase);

    /// <summary>php -l / node --check aceptan un solo archivo: se ejecutan por archivo y se resume el resultado.</summary>
    private static async Task<CheckResult> RunPerFileAsync(string workspace, string command, Check check, CancellationToken token)
    {
        var files = ProjectFiles(workspace, check.PerFile!, 400);
        if (files.Count == 0) return new CheckResult(command, 0, false, "No hay archivos que comprobar.");
        var failures = new StringBuilder();
        var failed = 0;
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(workspace, file);
            var single = await RunProcessAsync(workspace, command, check with { Args = [.. check.Args, relative] }, false, token, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            if (single.Passed) continue;
            failed++;
            if (failures.Length < 8_000) failures.AppendLine($"✗ {relative}").AppendLine(single.Output.Trim()).AppendLine();
        }
        var summary = failed == 0
            ? $"{files.Count} archivos comprobados sin errores de sintaxis{(files.Count >= 400 ? " (límite de 400 alcanzado)" : string.Empty)}."
            : $"{failed} de {files.Count} archivos con errores:\n\n{failures}";
        return new CheckResult(command, failed == 0 ? 0 : 1, false, summary);
    }

    public static async Task<CheckResult> RunAsync(string workspace, string command, CancellationToken token)
    {
        var check = Commands[command];
        if (check.PerFile is not null) return await RunPerFileAsync(workspace, command, check, token).ConfigureAwait(false);
        var result = await RunProcessAsync(workspace, command, check, command.StartsWith("git inspector ", StringComparison.Ordinal), token, TimeSpan.FromMinutes(3)).ConfigureAwait(false);
        return result.IsPlaceholder
            ? result with { Output = "[Nexora] Este script de prueba es de relleno: no ejecuta pruebas reales, así que NO cuenta como comprobación. " +
                                     "No afirmes que el proyecto quedó verificado; comprueba de otra forma (por ejemplo php lint, server_start + navegador) o di que falta una prueba real.\n" + result.Output }
            : result;
    }

    private static async Task<CheckResult> RunProcessAsync(string workspace, string command, Check check, bool structuredOutput, CancellationToken token, TimeSpan limit)
    {
        var executable = ResolveTool(check.Tool, workspace);
        var start = new ProcessStartInfo
        {
            WorkingDirectory = workspace,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        Agent.ServerTool.ApplyLab(start.Environment, workspace);
        if (structuredOutput) start.StandardOutputEncoding = Encoding.UTF8;
        if (check.Tool.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || check.Tool.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            // Windows launchers for npm/pnpm are batch files. Only static arguments are used here.
            if (workspace.StartsWith(@"\\", StringComparison.Ordinal))
                throw new InvalidOperationException("El lanzador necesita una carpeta local o una unidad de red asignada.");
            if (executable.Any(c => c is '%' or '"' || char.IsControl(c)))
                throw new InvalidOperationException("La ruta del lanzador contiene caracteres que CMD no puede usar con seguridad.");
            start.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            start.Arguments = $"/d /v:off /s /c \"\"{executable}\" {string.Join(' ', check.Args)}\"";
        }
        else
        {
            start.FileName = executable;
            foreach (var arg in check.Args) start.ArgumentList.Add(arg);
        }

        var keepEnvironment = new HashSet<string>(["PATH", "SystemRoot", "WINDIR", "TEMP", "TMP", "PATHEXT",
            "COMSPEC", "ProgramFiles", "ProgramFiles(x86)", "ProgramData", "LOCALAPPDATA",
            "APPDATA", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "DOTNET_ROOT"], StringComparer.OrdinalIgnoreCase);
        foreach (var key in start.Environment.Keys.Where(key => !keepEnvironment.Contains(key)).ToArray())
            start.Environment.Remove(key);
        // Preserve normal tool discovery while preventing project-relative PATH entries.
        start.Environment["PATH"] = string.Join(Path.PathSeparator, ToolDirectories(workspace));
        if (check.Tool == "git.exe")
        {
            // Respect the user's Git settings for line endings and attributes.
            // Read-only queries still disable fsmonitor, external diff and textconv as applicable.
            start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        }

        token.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(limit);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"No se pudo iniciar {check.Tool}.");
        // Cancellation must interrupt both pipes, even if a child still has one open after the parent exits.
        var stdout = new OutputTail(structuredOutput ? 512_000 : 9_000);
        var stderr = new OutputTail();
        var drains = Task.WhenAll(stdout.DrainAsync(process.StandardOutput, deadline.Token), stderr.DrainAsync(process.StandardError, deadline.Token));
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(deadline.Token), drains).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (structuredOutput && stdout.Truncated)
                throw new InvalidDataException("Hay demasiados cambios para mostrar una lista fiable.");
            return new CheckResult(command, process.ExitCode, false, Format(), structuredOutput ? stdout.ToString() : null);

        }
        catch (OperationCanceledException)
        {
            StopProcess(process);
            token.ThrowIfCancellationRequested();
            return new CheckResult(command, null, true, Format());
        }
        catch
        {
            StopProcess(process);
            throw;
        }
        string Format() => stdout + (stderr.HasOutput ? "\n[stderr]\n" + stderr : string.Empty);
    }

    private static void StopProcess(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static string? TryResolveTool(string fileName, string workspace) =>
        ToolDirectories(workspace).Select(dir => Path.Combine(dir, fileName)).FirstOrDefault(File.Exists);

    private static string ResolveTool(string fileName, string workspace) => TryResolveTool(fileName, workspace)
        ?? throw new InvalidOperationException($"No se encontró {fileName}. Instálalo y vuelve a abrir Nexora para actualizar PATH.");

    private static IEnumerable<string> ToolDirectories(string workspace)
    {
        var root = Path.GetFullPath(workspace);
        foreach (var segment in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var entry = segment.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(entry)) continue;
            string full;
            try { full = Path.GetFullPath(entry); }
            catch (ArgumentException) { continue; }
            var relative = Path.GetRelativePath(root, full);
            if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
                yield return full;
        }
    }

    private sealed class OutputTail(int maxChars = 9_000)
    {
        private readonly StringBuilder _text = new();
        public bool Truncated { get; private set; }
        public bool HasOutput => _text.Length > 0;

        public async Task DrainAsync(StreamReader source, CancellationToken token)
        {
            var buffer = new char[2_048];
            while (await source.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false) is var count && count > 0)
            {
                _text.Append(buffer, 0, count);
                if (_text.Length <= maxChars) continue;
                _text.Remove(0, _text.Length - maxChars);
                Truncated = true;
            }
        }

        public override string ToString() => (Truncated ? "… salida anterior recortada …\n" : string.Empty) + _text;
    }
}
