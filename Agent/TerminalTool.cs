using System.Diagnostics;
using System.Text;
using System.Text.Json;
using NexoraAI.Services;

namespace NexoraAI.Agent;

/// <summary>Terminal integrada: PowerShell 7 / Windows PowerShell / CMD con salida en tiempo real.</summary>
public sealed partial class TerminalTool : IToolExecutor
{
    private const string ToolName = "terminal_run";

    public static string? FindPowerShell7() => FindOnPath("pwsh.exe")
        ?? new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "PowerShell", "7", "pwsh.exe")
        }.FirstOrDefault(File.Exists);

    public static IReadOnlyList<string> AvailableShells => FindPowerShell7() is null
        ? ["powershell", "cmd"] : ["pwsh", "powershell", "cmd"];

    public static string DefaultShell => FindPowerShell7() is null ? "powershell" : "pwsh";

    /// <summary>Salida en vivo: (toolCallId, fragmento).</summary>
    public event Action<string, string>? LiveOutput;

    public IEnumerable<JsonElement> GetDefinitions(AppState state)
    {
        if (!state.TerminalEnabled || !ToolHelpers.HasWorkspace(state.WorkspacePath) || !AgentToolService.CanEdit(state.PermissionMode))
            yield break;
        var shells = AvailableShells;
        var shellHint = shells.Contains("pwsh")
            ? "PowerShell 7 admite &&."
            : "Solo está disponible Windows PowerShell 5.1, que no admite &&; encadena comandos con ; o usa cmd.";
        yield return ToolHelpers.Definition(ToolName,
            $"Ejecuta comandos locales dentro del proyecto con {string.Join(", ", shells)}. {shellHint} " +
            "Devuelve stdout, stderr y el código de salida; espera a que el comando termine, así que NO lo uses para servidores que se quedan escuchando (php -S, npm run dev, python -m http.server…): para eso usa server_start." + ToolHint + " Si un comando falla, informa del fallo; no des el paso por completado. En Acceso total los comandos se ejecutan sin pedir confirmación, salvo los que Guardrails marca como destructivos.",
            new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["command"] = new { type = "string", description = "Comando a ejecutar." },
                    ["shell"] = new { type = "string", @enum = shells, @default = state.TerminalShell is { } configured && shells.Contains(configured) ? configured : DefaultShell },
                    ["working_directory"] = new { type = "string", description = "Carpeta relativa al proyecto." },
                    ["timeout_seconds"] = new { type = "integer", minimum = 1, maximum = 3600 }
                },
                required = new[] { "command" },
                additionalProperties = false
            });
    }

    public bool Handles(string toolName) => toolName == ToolName;

    /// <summary>
    /// Carpetas de herramientas de desarrollo instaladas que suelen faltar en el PATH (XAMPP solo añade PHP):
    /// así el agente puede usar mysql, mysqld, php… sin rutas absolutas.
    /// </summary>
    internal static IReadOnlyList<string> ExtraToolPaths { get; } = FindExtraToolPaths();

    private static List<string> FindExtraToolPaths()
    {
        var candidates = new List<string>();
        foreach (var drive in new[] { "C:", "D:", "J:" })
        {
            candidates.Add($@"{drive}\xampp\php");
            candidates.Add($@"{drive}\xampp\mysql\bin");
        }
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        try
        {
            var mysql = Path.Combine(programFiles, "MySQL");
            if (Directory.Exists(mysql)) candidates.AddRange(Directory.GetDirectories(mysql, "MySQL Server*").Select(d => Path.Combine(d, "bin")));
        }
        catch { }
        return candidates.Concat(AndroidSdk.ToolFolders).Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Texto para la descripción de las herramientas: qué hay disponible y cómo usar MySQL sin tocar el del usuario.</summary>
    internal static string ToolHint
    {
        get
        {
            var mysqlBin = ExtraToolPaths.FirstOrDefault(p => File.Exists(Path.Combine(p, "mysql.exe")));
            if (mysqlBin is null) return string.Empty;
            return $" El cliente mysql está disponible ({mysqlBin}). Para pruebas arranca antes lab_start: mysql -u root apuntará al laboratorio. No uses el MySQL del usuario (puerto 3306) salvo que lo pida. " +
                   "Para importar un .sql usa cmd. Si el script no crea la base (no tiene CREATE DATABASE/USE), créala primero con el nombre que usa la configuración del proyecto (DB_NAME, dbname=…): " +
                   "mysql -u root -e \"CREATE DATABASE IF NOT EXISTS nombre CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci\" y luego mysql -u root --default-character-set=utf8mb4 nombre < archivo.sql " +
                   "(sin --default-character-set=utf8mb4 las tildes y la ñ se guardan como ??; PowerShell no admite <, usa shell cmd sin envolver en cmd /c). " +
                   "Para REIMPORTAR una base que ya tiene tablas: mysql -u root -e \"DROP DATABASE IF EXISTS nombre\" y créala e impórtala de nuevo (Guardrails pedirá confirmación).";
        }
    }

    /// <summary>
    /// Corrige dos errores frecuentes de los modelos: envolver en "cmd /c" un comando que ya se ejecuta con cmd (rompe las
    /// comillas anidadas) y usar la redirección de entrada "&lt;" en PowerShell, que no la admite (p. ej. mysql &lt; db.sql).
    /// </summary>
    internal static (string Shell, string Command, string? Note) NormalizeCommand(string shell, string command)
    {
        var trimmed = command.Trim();
        var wrapper = CmdWrapper().Match(trimmed);
        var inner = wrapper.Success ? wrapper.Groups["inner"].Value.Trim() : trimmed;
        // cmd /c "mysql -u root < x.sql": comillas que envuelven todo el comando, sin otras comillas dentro.
        if (wrapper.Success && inner.Length > 1 && inner[0] == '"' && inner[^1] == '"' && inner.Count(c => c == '"') == 2 && inner.Contains(' '))
            inner = inner[1..^1];
        if (shell == "cmd" && wrapper.Success)
            return ("cmd", inner, "Se quitó el «cmd /c» sobrante: terminal_run con shell cmd ya ejecuta el comando en cmd.");
        if (shell is "powershell" or "pwsh" && (wrapper.Success || HasInputRedirection(inner)))
            return ("cmd", inner, wrapper.Success
                ? "Se ejecutó directamente con cmd (el «cmd /c» dentro de PowerShell rompe las comillas y la redirección)."
                : "PowerShell no admite la redirección de entrada «<»: el comando se ejecutó con cmd.");
        // Windows PowerShell 5.1 no admite && (error de sintaxis): "a && b" se convierte en "a; if ($?) { b }".
        if (shell == "powershell" && SplitOutsideQuotes(trimmed, "&&") is { Count: > 1 } steps && !steps.Any(s => s.Contains("||")))
        {
            var chained = steps[0].Trim() + string.Concat(steps.Skip(1).Select(s => "; if ($?) { " + s.Trim())) + new string('}', steps.Count - 1).Replace("}", " }");
            return (shell, chained, "Windows PowerShell 5.1 no admite «&&»: se encadenó con «; if ($?) { … }».");
        }
        return (shell, command, null);
    }

    private static List<string> SplitOutsideQuotes(string command, string separator)
    {
        var parts = new List<string>();
        var quote = '\0';
        var last = 0;
        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') { quote = c; continue; }
            if (string.CompareOrdinal(command, i, separator, 0, separator.Length) == 0)
            {
                parts.Add(command[last..i]);
                i += separator.Length - 1;
                last = i + 1;
            }
        }
        parts.Add(command[last..]);
        return parts;
    }

    // Servidores de desarrollo que no terminan solos. "npm start" se incluye porque casi siempre arranca un servidor.
    [System.Text.RegularExpressions.GeneratedRegex(
        @"(?:^|[;&|]\s*)(?:php(?:\.exe)?\s+-S\s|python3?(?:\.exe)?\s+-m\s+http\.server|npm\s+(?:run\s+)?(?:dev|start|serve)\b|pnpm\s+(?:run\s+)?(?:dev|start|serve)\b|yarn\s+(?:run\s+)?(?:dev|start|serve)\b|npx\s+(?:-y\s+)?(?:serve|http-server|live-server)(?:\s|$)|(?:npx\s+)?vite(?:\s+(?:dev|serve|preview))?\s*$|ng\s+serve\b|mysqld(?:\.exe)?\b(?![^;&|]*--(?:version|help|initialize|install|remove|verbose))|flask\s+run\b|uvicorn\s|rails\s+s(?:erver)?\b|(?:python3?\s+)?manage\.py\s+runserver\b|dotnet\s+watch\b)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex LongRunningServer();

    /// <summary>"&lt;" fuera de comillas: en PowerShell siempre es un error de sintaxis.</summary>
    private static bool HasInputRedirection(string command)
    {
        var quoted = false;
        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (c is '"' or '\'') quoted = !quoted;
            else if (c == '<' && !quoted && (i + 1 >= command.Length || command[i + 1] != '#')) return true;
        }
        return false;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^cmd(?:\.exe)?\s+/[cCkK]\s+(?<inner>.+)$", System.Text.RegularExpressions.RegexOptions.Singleline)]
    private static partial System.Text.RegularExpressions.Regex CmdWrapper();

    /// <summary>Proceso del shell con salida redirigida en UTF-8 (compartido con los servidores en segundo plano).</summary>
    internal static ProcessStartInfo? CreateStartInfo(string shell, string command, string directory)
    {
        var start = new ProcessStartInfo
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment["NO_COLOR"] = "1";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (ExtraToolPaths.Count > 0)
        {
            var current = start.Environment.TryGetValue("PATH", out var path) ? path ?? string.Empty : string.Empty;
            var missing = ExtraToolPaths.Where(dir => !current.Split(';').Contains(dir, StringComparer.OrdinalIgnoreCase));
            start.Environment["PATH"] = string.Join(';', missing.Append(current));
        }
        AndroidSdk.Apply(start.Environment, directory);
        ServerTool.ApplyLab(start.Environment, directory);
        switch (shell)
        {
            case "cmd":
                start.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                start.Arguments = "/d /s /c \"chcp 65001>nul & " + command + "\"";
                break;
            case "pwsh":
            case "powershell":
                start.FileName = shell == "pwsh" ? FindPowerShell7()!
                    : Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
                foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command",
                             "[Console]::OutputEncoding=[Text.Encoding]::UTF8; $ProgressPreference='SilentlyContinue'; " + command })
                    start.ArgumentList.Add(arg);
                break;
            default:
                return null;
        }
        return start;
    }

    public async Task<ToolExecution> ExecuteAsync(ChatToolCall call, AppState state, Func<string, string, Task<bool>> confirm, CancellationToken cancellationToken)
    {
        using var args = ToolHelpers.ParseArguments(call.Function.Arguments);
        var command = ToolHelpers.GetString(args.RootElement, "command");
        if (string.IsNullOrWhiteSpace(command)) return "Error: falta el comando.";
        var shell = ToolHelpers.GetString(args.RootElement, "shell") ??
            (AvailableShells.Contains(state.TerminalShell) ? state.TerminalShell : DefaultShell);
        if (shell == "pwsh" && FindPowerShell7() is null)
            return "Error: se solicitó PowerShell 7 (pwsh), pero no está instalado o no se encuentra. Elige powershell o cmd en Configuración → Capacidades.";
        if (!AvailableShells.Contains(shell)) return "Error: shell no válido. Usa uno de los shells disponibles en la definición de terminal_run.";
        // Se normaliza antes de comprobar y confirmar: el usuario debe aprobar exactamente lo que se va a ejecutar.
        (shell, command, var adjustment) = NormalizeCommand(shell, command);
        // Un servidor que se queda escuchando bloquearía terminal_run hasta agotar el tiempo (5 min por defecto).
        if (LongRunningServer().IsMatch(command))
            return new ToolExecution("Error: ese comando arranca un servidor que se queda escuchando y bloquearía terminal_run hasta agotar el tiempo. " +
                                     $"Usa server_start {{\"command\":{JsonSerializer.Serialize(command.Trim())}}} (añade \"port\" si lo conoces).", Failed: true);
        var timeout = Math.Clamp(ToolHelpers.GetInt(args.RootElement, "timeout_seconds") ?? 300, 1, 3600);
        var directory = ToolHelpers.Resolve(state.WorkspacePath, ToolHelpers.GetString(args.RootElement, "working_directory"));
        if (!Directory.Exists(directory)) return "Error: la carpeta de trabajo no existe.";

        var guardrail = state.GuardrailsEnabled ? Guardrails.Check(command) : null;
        if (guardrail is not null)
        {
            if (!await confirm("guardrail:" + guardrail, $"{shell}> {command}\n\nCarpeta: {directory}"))
                return $"Bloqueado por Guardrail ({guardrail}): el usuario rechazó la ejecución. Busca una alternativa no destructiva.";
        }
        else if (state.PermissionMode != "full" || state.GuardrailsEnabled)
        {
            var title = state.PermissionMode == "full" ? "Confirmar comando con Guardrails" : "Ejecutar comando";
            if (!await confirm(title, $"{shell}> {command}\n\nCarpeta: {directory}\n\nEn Acceso total, Guardrails solicita confirmación para cada comando."))
                return "El usuario rechazó la ejecución del comando.";
        }

        var start = CreateStartInfo(shell, command, directory);
        if (start is null) return "Error: shell no válido.";

        // Las órdenes de solo lectura también pasan por aquí: no hay forma fiable de saber qué escribirá un comando.
        var guard = await Task.Run(() => ConsoleGuard.Remember(state.WorkspacePath), cancellationToken);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
        var output = new StringBuilder();
        var gate = new object();
        var watch = Stopwatch.StartNew();
        using var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        void OnLine(string? line, bool error)
        {
            if (line is null) return;
            var text = (error ? "[stderr] " : string.Empty) + line + "\n";
            lock (gate)
            {
                output.Append(text);
                if (output.Length > 200_000) output.Remove(0, output.Length - 120_000);
            }
            LiveOutput?.Invoke(call.Id, text);
        }
        process.OutputDataReceived += (_, e) => OnLine(e.Data, false);
        process.ErrorDataReceived += (_, e) => OnLine(e.Data, true);
        if (!process.Start()) return "Error: no se pudo iniciar la terminal.";
        ChildProcessJob.Add(process);
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            process.WaitForExit(); // vacía los eventos pendientes de salida
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); process.WaitForExit(3_000); } catch { }
            if (cancellationToken.IsCancellationRequested) guard.Review();
            cancellationToken.ThrowIfCancellationRequested();
            timedOut = true;
        }

        string text;
        lock (gate) text = output.ToString();
        var header = timedOut
            ? $"$ {command}\n[tiempo agotado tras {timeout} s]"
            : $"$ {command}\n[código de salida {process.ExitCode} · {watch.Elapsed.TotalSeconds:0.0} s]";
        if (adjustment is not null) header = $"[Nexora] {adjustment}\n{header}";
        var (notice, emptied) = await Task.Run(guard.Review, CancellationToken.None);
        return new ToolExecution(header + "\n" + ToolHelpers.Limit(text, 16_000) + (notice is null ? string.Empty : "\n" + notice),
            Summary: timedOut ? "Tiempo agotado" : emptied ? "Vació archivos: contenido restaurado" : $"Salida {process.ExitCode}",
            Failed: timedOut || emptied || process.ExitCode != 0,
            // Cambiar archivos con un comando también obliga a comprobar el resultado.
            Changed: guard.Touched.Count > 0, Touched: guard.Touched);
    }

    internal static string? FindOnPath(string fileName) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Select(dir => { try { return Path.Combine(dir.Trim().Trim('"'), fileName); } catch { return null; } })
        .FirstOrDefault(path => path is not null && File.Exists(path));
}
