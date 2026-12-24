using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NexoraAI.Services;

namespace NexoraAI.Agent;

/// <summary>
/// Servidores de desarrollo en segundo plano (php -S, npm run dev, python -m http.server…): siguen vivos entre
/// rondas y ejecuciones para que el agente y el usuario puedan probarlos; se cierran con server_stop o al salir de Nexora.
/// </summary>
public sealed partial class ServerTool : IToolExecutor, IDisposable
{
    private sealed class Entry
    {
        public required int Id { get; init; }
        public required string Command { get; init; }
        /// <summary>Comando tal como lo pidió el agente, con {port} sin sustituir.</summary>
        public string? Request { get; init; }
        public required string Directory { get; init; }
        public required Process Process { get; init; }
        public StringBuilder Log { get; } = new();
        public int? Port { get; set; }
        public string? Url { get; set; }
        /// <summary>Proyecto del laboratorio al que pertenece este MySQL; null en los servidores normales.</summary>
        public string? LabWorkspace { get; init; }
        /// <summary>Apagado ordenado previo a terminar el proceso.</summary>
        public Action? Shutdown { get; init; }
        public DateTime Started { get; } = DateTime.Now;
        /// <summary>Tolera un proceso ya liberado: la interfaz puede preguntar mientras otro hilo lo detiene.</summary>
        public bool Running
        {
            get { try { return !Process.HasExited; } catch (InvalidOperationException) { return false; } }
        }
        public string ExitText
        {
            get { try { return $"código {Process.ExitCode}"; } catch (InvalidOperationException) { return "detenido"; } }
        }
    }

    private readonly Dictionary<int, Entry> _servers = [];
    private readonly object _gate = new();
    private int _nextId = 1;

    /// <summary>Se dispara al iniciar o detener un servidor.</summary>
    public event Action? ServersChanged;

    public IEnumerable<JsonElement> GetDefinitions(AppState state)
    {
        if (!state.TerminalEnabled || !ToolHelpers.HasWorkspace(state.WorkspacePath) || !AgentToolService.CanEdit(state.PermissionMode))
            yield break;
        var shells = TerminalTool.AvailableShells;
        yield return ToolHelpers.Definition("server_start",
            "Inicia en segundo plano un servidor de desarrollo que se queda escuchando (por ejemplo `php -S localhost:{port}`, `npm run dev -- --port {port}`, `python -m http.server {port} --bind 127.0.0.1`) " +
            "y espera a que responda. Escribe {port} en el comando y Nexora pondrá un puerto libre y poco común del 9000 en adelante (también llega en la variable PORT); usa un puerto fijo solo si el proyecto lo exige. Devuelve el id, la URL y las primeras líneas del log. El servidor sigue activo después de esta llamada: " +
            "úsalo para probar la app (por ejemplo con el navegador MCP) y deténlo con server_stop cuando ya no haga falta. Si la app necesita MySQL, arranca antes lab_start.",
            new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["command"] = new { type = "string", description = "Comando que arranca el servidor; debe escuchar en localhost." },
                    ["port"] = new { type = "integer", minimum = 1, maximum = 65535, description = "Solo si el puerto es fijo; no hace falta con {port}." },
                    ["path"] = new { type = "string", description = "Ruta de la página a abrir, por ejemplo /index.php (opcional)." },
                    ["working_directory"] = new { type = "string", description = "Carpeta relativa al proyecto (por ejemplo la raíz pública)." },
                    ["shell"] = new { type = "string", @enum = shells, @default = TerminalTool.DefaultShell }
                },
                required = new[] { "command" },
                additionalProperties = false
            });
        yield return ToolHelpers.Definition("server_logs", "Muestra las últimas líneas de salida de un servidor iniciado con server_start (errores PHP, peticiones, etc.).",
            new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["id"] = new { type = "integer", minimum = 1 },
                    ["lines"] = new { type = "integer", minimum = 1, maximum = 400 }
                },
                required = new[] { "id" },
                additionalProperties = false
            });
        yield return ToolHelpers.Definition("server_stop", "Detiene un servidor iniciado con server_start (o todos con id 0).",
            new
            {
                type = "object",
                properties = new Dictionary<string, object> { ["id"] = new { type = "integer", minimum = 0 } },
                required = new[] { "id" },
                additionalProperties = false
            });
        foreach (var definition in LabDefinitions()) yield return definition;
        yield return ToolHelpers.Definition("server_list", "Lista los servidores en segundo plano con su estado y URL.",
            new { type = "object", properties = new Dictionary<string, object>(), additionalProperties = false });
    }

    public bool Handles(string toolName) => toolName is "server_start" or "server_logs" or "server_stop" or "server_list" or "lab_start" or "lab_sql";

    public async Task<ToolExecution> ExecuteAsync(ChatToolCall call, AppState state, Func<string, string, Task<bool>> confirm, CancellationToken cancellationToken)
    {
        using var args = ToolHelpers.ParseArguments(call.Function.Arguments);
        var root = args.RootElement;
        return call.Function.Name switch
        {
            "server_start" => await StartAsync(root, state, confirm, cancellationToken),
            "lab_start" => await LabStartAsync(root, state, confirm, cancellationToken),
            "lab_sql" => await LabSqlAsync(root, state, confirm, cancellationToken),
            "server_logs" => ToolHelpers.GetInt(root, "id") is { } logId
                ? Logs(logId, Math.Clamp(ToolHelpers.GetInt(root, "lines") ?? 60, 1, 400))
                : "Error: falta id (número del servidor). " + List(),
            // Sin id válido no se detiene nada: antes un id ilegible equivalía a 0 y detenía todos los servidores.
            "server_stop" => ToolHelpers.GetInt(root, "id") is { } stopId
                ? Stop(stopId)
                : "Error: falta id (número del servidor; usa 0 para detenerlos todos). " + List(),
            _ => List()
        };
    }

    private async Task<ToolExecution> StartAsync(JsonElement root, AppState state, Func<string, string, Task<bool>> confirm, CancellationToken cancellationToken)
    {
        var command = ToolHelpers.GetString(root, "command");
        if (string.IsNullOrWhiteSpace(command))
        {
            return "Error: falta el argumento \"command\". Llama así, por ejemplo:\n" +
                   "  servidor web PHP: server_start {\"command\":\"php -S localhost:{port}\"}\n" +
                   "  Node: server_start {\"command\":\"npm run dev -- --port {port}\"}\n" +
                   "  MySQL de pruebas: lab_start {}";
        }
        var shell = ToolHelpers.GetString(root, "shell") ?? (TerminalTool.AvailableShells.Contains(state.TerminalShell) ? state.TerminalShell : TerminalTool.DefaultShell);
        if (!TerminalTool.AvailableShells.Contains(shell)) return "Error: shell no válido.";
        var request = shell + ">" + command.Trim();
        // Puerto automático: libre, de 4 cifras y poco habitual, para no chocar con lo que ya use el equipo.
        int? assigned = command.Contains("{port}", StringComparison.OrdinalIgnoreCase) ? FreePort(ToolHelpers.GetInt(root, "port") ?? 0) : null;
        if (assigned is not null) command = command.Replace("{port}", assigned.ToString(), StringComparison.OrdinalIgnoreCase);
        // Se normaliza antes de comprobar y confirmar: el usuario debe aprobar exactamente lo que se va a ejecutar.
        (shell, command, var adjustment) = TerminalTool.NormalizeCommand(shell, command);
        var directory = ToolHelpers.Resolve(state.WorkspacePath, ToolHelpers.GetString(root, "working_directory"));
        if (!Directory.Exists(directory)) return "Error: la carpeta de trabajo no existe.";
        var port = assigned ?? ToolHelpers.GetInt(root, "port") ?? GuessPort(command);
        var path = ToolHelpers.GetString(root, "path") ?? "/";
        if (!path.StartsWith('/')) path = "/" + path;

        lock (_gate)
        {
            // Con {port} cada llamada elegía un puerto nuevo y dejaba otro servidor igual en marcha.
            var twin = assigned is null ? null : _servers.Values.FirstOrDefault(s => s.Running && s.Url is not null && s.Request == request && s.Directory == directory);
            if (twin is not null)
                return new ToolExecution($"Ya hay un servidor #{twin.Id} activo con ese comando y esa carpeta: {twin.Url}. Sigue sirviendo los archivos actuales; úsalo. Si necesitas reiniciarlo, deténlo antes con server_stop {{\"id\":{twin.Id}}}.", Summary: twin.Url);
            var same = _servers.Values.FirstOrDefault(s => s.Running && port is not null && s.Port == port);
            if (same is not null)
                return $"Ya hay un servidor #{same.Id} activo en el puerto {port} ({same.Command}). URL: {same.Url}. Reutilízalo o detenlo con server_stop.";
        }
        if (port is { } busy && await IsListeningAsync(busy, cancellationToken))
            return new ToolExecution($"Error: el puerto {busy} ya está en uso por otro programa. Usa {{port}} en el comando para que Nexora elija uno libre (por ejemplo {FreePort()}).", Failed: true);

        var guardrail = state.GuardrailsEnabled ? Guardrails.Check(command) : null;
        if (guardrail is not null)
        {
            if (!await confirm("guardrail:" + guardrail, $"{shell}> {command}\n\nCarpeta: {directory}"))
                return $"Bloqueado por Guardrail ({guardrail}): el usuario rechazó iniciar el servidor.";
        }
        else if (state.PermissionMode != "full" || state.GuardrailsEnabled)
        {
            if (!await confirm("Iniciar servidor de desarrollo", $"{shell}> {command}\n\nCarpeta: {directory}\n\nQuedará activo en segundo plano hasta que se detenga o se cierre Nexora."))
                return "El usuario rechazó iniciar el servidor.";
        }

        var start = TerminalTool.CreateStartInfo(shell, command, directory);
        if (start is null) return "Error: shell no válido.";
        if (port is not null) start.Environment["PORT"] = port.ToString();
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        Entry entry;
        lock (_gate) entry = new Entry { Id = _nextId++, Command = command, Request = request, Directory = directory, Process = process, Port = port };
        void OnLine(string? line, bool error)
        {
            if (line is null) return;
            lock (entry.Log)
            {
                entry.Log.Append(error ? "[stderr] " : string.Empty).AppendLine(line);
                if (entry.Log.Length > 200_000) entry.Log.Remove(0, entry.Log.Length - 120_000);
            }
            if (entry.Port is null && LocalUrl().Match(line) is { Success: true } match && int.TryParse(match.Groups["port"].Value, out var detected))
                entry.Port = detected;
        }
        process.OutputDataReceived += (_, e) => OnLine(e.Data, false);
        process.ErrorDataReceived += (_, e) => OnLine(e.Data, true);
        process.Exited += (_, _) => ServersChanged?.Invoke();
        try
        {
            if (!process.Start()) return new ToolExecution("Error: no se pudo iniciar el servidor.", Failed: true);
        }
        catch (Exception error) { return new ToolExecution($"Error al iniciar el servidor: {error.Message}", Failed: true); }
        ChildProcessJob.Add(process);
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        lock (_gate) _servers[entry.Id] = entry;
        ServersChanged?.Invoke();

        // Espera a que el puerto responda (o a que el proceso muera) durante un máximo de 30 s.
        var watch = Stopwatch.StartNew();
        var ready = false;
        while (watch.Elapsed < TimeSpan.FromSeconds(30))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!entry.Running) break;
            if (entry.Port is { } p && await IsListeningAsync(p, cancellationToken)) { ready = true; break; }
            await Task.Delay(400, cancellationToken);
        }

        string log;
        lock (entry.Log) log = entry.Log.ToString();
        if (!entry.Running)
        {
            lock (_gate) _servers.Remove(entry.Id);
            ServersChanged?.Invoke();
            return new ToolExecution($"Error: el servidor terminó al arrancar ({entry.ExitText}).\n$ {command}\n{ToolHelpers.Limit(log, 6_000)}",
                Summary: "El servidor no arrancó", Failed: true);
        }
        // Bases de datos (MySQL, PostgreSQL, MongoDB, Redis): no son páginas web.
        if (entry.Port is { } finalPort)
            entry.Url = finalPort is 3306 or 5432 or 27017 or 6379 ? $"localhost:{finalPort} (base de datos, no HTTP)" : $"http://localhost:{finalPort}{path}";
        var probe = ready && entry.Url?.StartsWith("http", StringComparison.Ordinal) == true
            ? await ProbePageAsync(entry.Url, directory, cancellationToken)
            : string.Empty;
        ServersChanged?.Invoke();
        if (ready && entry.Url?.StartsWith("http", StringComparison.Ordinal) == true) ServerReady?.Invoke(entry.Url);
        var status = ready
            ? $"Servidor #{entry.Id} en marcha: {entry.Url}"
            : entry.Port is null
                ? $"Servidor #{entry.Id} iniciado, pero no se detectó el puerto. Indica `port` o revisa server_logs."
                : $"Servidor #{entry.Id} iniciado, pero el puerto {entry.Port} aún no responde tras 30 s. Revisa server_logs.";
        if (adjustment is not null) status = $"[Nexora] {adjustment}\n{status}";
        return new ToolExecution($"{status}\n{probe}$ {command}\nCarpeta: {directory}\nPID {process.Id}. Sigue activo en segundo plano; detenlo con server_stop {{\"id\":{entry.Id}}}.\n" +
                                 (log.Length > 0 ? "Log inicial:\n" + ToolHelpers.Limit(log, 3_000) : string.Empty),
            Summary: ready ? entry.Url : "Servidor iniciado");
    }

    private string Logs(int id, int lines)
    {
        Entry? entry;
        lock (_gate) _servers.TryGetValue(id, out entry);
        if (entry is null) return $"Error: no hay ningún servidor #{id}. Usa server_list.";
        string log;
        lock (entry.Log) log = entry.Log.ToString();
        var tail = log.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').TakeLast(lines);
        var state = entry.Running ? "activo" : $"terminado ({entry.ExitText})";
        return $"Servidor #{id} · {state} · {entry.Url ?? "sin URL"}\n$ {entry.Command}\n" + (log.Length == 0 ? "(sin salida todavía)" : string.Join('\n', tail));
    }

    private string Stop(int id)
    {
        List<Entry> targets;
        lock (_gate)
        {
            targets = id == 0 ? _servers.Values.ToList() : _servers.TryGetValue(id, out var e) ? [e] : [];
            // Se quitan de la lista antes de liberar el proceso para que nadie lo consulte después.
            foreach (var entry in targets) _servers.Remove(entry.Id);
        }
        if (targets.Count == 0) return id == 0 ? "No hay servidores activos." : $"Error: no hay ningún servidor #{id}.";
        foreach (var entry in targets) Kill(entry);
        ServersChanged?.Invoke();
        return $"Detenido(s): {string.Join(", ", targets.Select(t => $"#{t.Id} {t.Url ?? t.Command}"))}.";
    }

    private string List()
    {
        List<Entry> all;
        lock (_gate) all = _servers.Values.OrderBy(s => s.Id).ToList();
        if (all.Count == 0) return "No hay servidores en segundo plano.";
        return string.Join('\n', all.Select(s =>
            $"#{s.Id} · {(s.Running ? "activo" : "terminado")} · {s.Url ?? "sin URL"} · desde {s.Started:HH:mm:ss} · {s.Command}"));
    }

    /// <summary>Última web en marcha de esa carpeta de proyecto (o de una subcarpeta).</summary>
    public string? LocalSite(string? workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace)) return null;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)) + Path.DirectorySeparatorChar;
        lock (_gate) return _servers.Values.Where(s => s.Running && s.Url?.StartsWith("http", StringComparison.Ordinal) == true
            && (s.Directory + Path.DirectorySeparatorChar).StartsWith(root, StringComparison.OrdinalIgnoreCase)).OrderByDescending(s => s.Id).FirstOrDefault()?.Url;
    }

    /// <summary>Servidores activos, para mostrarlos en la interfaz.</summary>
    public IReadOnlyList<(int Id, string Command, string? Url)> Active
    {
        get { lock (_gate) return _servers.Values.Where(s => s.Running).OrderBy(s => s.Id).Select(s => (s.Id, s.Command, s.Url)).ToList(); }
    }

    public void StopAll() => Stop(0);

    /// <summary>Para la interfaz: detener un servidor concreto.</summary>
    public string StopServer(int id) => Stop(id);

    /// <summary>Para la interfaz: últimas líneas del log de un servidor.</summary>
    public string ReadLogs(int id, int lines = 200) => Logs(id, lines);

    /// <summary>Se dispara con la URL HTTP de un servidor recién iniciado y listo (para abrirlo en el navegador integrado).</summary>
    public event Action<string>? ServerReady;

    public void Dispose() => StopAll();

    private static void Kill(Entry entry)
    {
        try { entry.Shutdown?.Invoke(); } catch { }
        try { if (!entry.Process.HasExited) entry.Process.Kill(entireProcessTree: true); } catch { }
        try { entry.Process.Dispose(); } catch { }
    }

    private static async Task<bool> IsListeningAsync(int port, CancellationToken cancellationToken)
    {
        foreach (var host in new[] { "127.0.0.1", "::1" })
        {
            try
            {
                using var client = new TcpClient(host.Contains(':') ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(400);
                await client.ConnectAsync(host, port, timeout.Token);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { }
        }
        return false;
    }

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };

    /// <summary>
    /// Pide la página recién servida y resume lo que responde, para que el modelo vea un error (p. ej. de base de datos)
    /// antes de abrir el navegador o de declarar que funciona.
    /// </summary>
    private static async Task<string> ProbePageAsync(string url, string directory, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await Http.GetAsync(url, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var text = HtmlTags().Replace(body, " ");
            text = System.Net.WebUtility.HtmlDecode(Spaces().Replace(text, " ")).Trim();
            var summary = $"La página responde HTTP {(int)response.StatusCode} ({body.Length:N0} bytes)" +
                          (text.Length == 0 ? ", sin texto visible." : $": «{(text.Length > 300 ? text[..300] + "…" : text)}»") + "\n";
            // "base de datos" sola puede aparecer en un dashboard normal: exige además una palabra de error.
            if (DatabaseError().IsMatch(body) && ErrorWord().IsMatch(text))
            {
                summary += LabFor(directory) is { } lab
                    ? $"⚠ La página muestra un error de base de datos y el laboratorio está en marcha en el puerto {lab.Port}: revisa que el proyecto lea DB_HOST, DB_PORT, DB_DATABASE, DB_USERNAME y DB_PASSWORD, que use la base {lab.Database} y que las tablas estén importadas.\n"
                    : "⚠ La página muestra un error de base de datos. Arranca el MySQL de pruebas con lab_start (puede importar el .sql del proyecto) y reinicia este servidor.\n";
            }
            else if ((int)response.StatusCode >= 500 || PhpError().IsMatch(body))
                summary += "⚠ La página muestra un error del servidor: revisa server_logs y corrige el código antes de dar la prueba por buena.\n";
            return summary;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error) { return $"No se pudo pedir la página ({error.Message}).\n"; }
    }

    [GeneratedRegex(@"<script[\s\S]*?</script>|<style[\s\S]*?</style>|<[^>]+>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTags();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"(?:base de datos|database|SQLSTATE|mysqli?_connect|PDOException|Connection refused|Access denied for user|Unknown database)", RegexOptions.IgnoreCase)]
    private static partial Regex DatabaseError();

    [GeneratedRegex(@"error|no se pudo|failed|denied|refused|unknown|rechaz", RegexOptions.IgnoreCase)]
    private static partial Regex ErrorWord();

    [GeneratedRegex(@"(?:Fatal error|Parse error|Uncaught |Warning</b>:|Notice</b>:|Traceback \(most recent call last\))", RegexOptions.IgnoreCase)]
    private static partial Regex PhpError();

    private static int? GuessPort(string command)
    {
        var match = CommandPort().Match(command);
        if (match.Success && int.TryParse(match.Groups["port"].Value, out var port)) return port;
        // Puertos por defecto de servidores habituales que no lo indican en el comando.
        if (command.Contains("mysqld", StringComparison.OrdinalIgnoreCase)) return 3306;
        if (command.Contains("http.server", StringComparison.OrdinalIgnoreCase)) return 8000;
        if (command.Contains("postgres", StringComparison.OrdinalIgnoreCase)) return 5432;
        return null;
    }

    [GeneratedRegex(@"(?:localhost|127\.0\.0\.1|0\.0\.0\.0|\[::1?\]):(?<port>\d{2,5})|(?:--port[= ]|-p )(?<port>\d{2,5})|http\.server\s+(?<port>\d{2,5})", RegexOptions.IgnoreCase)]
    private static partial Regex CommandPort();

    [GeneratedRegex(@"https?://(?:localhost|127\.0\.0\.1|0\.0\.0\.0|\[::1?\]):(?<port>\d{2,5})", RegexOptions.IgnoreCase)]
    private static partial Regex LocalUrl();
}
