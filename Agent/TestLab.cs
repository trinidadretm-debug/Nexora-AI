using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NexoraAI.Services;

namespace NexoraAI.Agent;

/// <summary>
/// Laboratorio de pruebas: un MySQL/MariaDB propio de cada proyecto, con sus datos aparte y solo accesible desde este equipo.
/// Nunca abre los datos ni la configuración del MySQL que ya tenga el usuario; de él solo aprovecha el programa.
/// </summary>
public sealed partial class ServerTool
{
    private const string LabCommand = "MySQL de pruebas (laboratorio)";
    private static readonly string LabsDirectory = Path.Combine(AppStateStore.DataDirectory, "lab");

    private sealed record LabInfo(string Workspace, string Engine, int Port, string Password, string Database);

    /// <summary>Laboratorios en marcha por proyecto: sus consolas, pruebas y servidores reciben la conexión en variables de entorno.</summary>
    private static readonly ConcurrentDictionary<string, LabInfo> Labs = new(StringComparer.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ Puertos

    /// <summary>Puertos del 9000 en adelante que usan programas conocidos (PHP-FPM, Prometheus, Elasticsearch, depuradores…).</summary>
    private static readonly HashSet<int> CommonPorts =
        [9000, 9001, 9002, 9003, 9009, 9042, 9080, 9090, 9091, 9092, 9093, 9094, 9100, 9160, 9191, 9200, 9222, 9229, 9300, 9418, 9443, 9500, 9515, 9600, 9869, 9870, 9876, 9898, 9944, 9977, 9999];

    /// <summary>Puerto libre de 4 cifras, del 9000 en adelante y poco habitual. Conserva el preferido si sigue libre.</summary>
    internal static int FreePort(int preferred = 0)
    {
        var used = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(e => e.Port).ToHashSet();
        bool Free(int port)
        {
            if (used.Contains(port)) return false;
            // Windows también puede tener el puerto reservado: solo vale si se deja abrir.
            try
            {
                using var probe = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
                probe.Start();
                return true;
            }
            catch (SocketException) { return false; }
        }
        if (preferred is >= 9000 and <= 9999 && Free(preferred)) return preferred;
        var candidates = Enumerable.Range(9000, 1000).Where(p => !CommonPorts.Contains(p)).ToArray();
        Random.Shared.Shuffle(candidates);
        foreach (var port in candidates)
            if (Free(port)) return port;
        throw new InvalidOperationException("no queda ningún puerto libre entre 9000 y 9999.");
    }

    // ------------------------------------------------------------------ Conexión para el proyecto

    private static string WorkspaceKey(string workspace) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));

    private static LabInfo? LabFor(string directory)
    {
        var path = WorkspaceKey(directory);
        return Labs.Where(l => path.Equals(l.Key, StringComparison.OrdinalIgnoreCase) || path.StartsWith(Path.TrimEndingDirectorySeparator(l.Key) + "\\", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(l => l.Key.Length).Select(l => l.Value).FirstOrDefault();
    }

    /// <summary>
    /// Mientras el laboratorio está en marcha, lo que se ejecute en el proyecto recibe su conexión. Las variables reales tienen
    /// prioridad sobre el .env en Laravel, Symfony y dotenv, y el cliente mysql también las usa: así las pruebas no tocan otra base.
    /// </summary>
    internal static void ApplyLab(IDictionary<string, string?> environment, string directory)
    {
        if (LabFor(directory) is not { } lab) return;
        foreach (var (name, value) in Variables(lab)) environment[name] = value;
    }

    private static Dictionary<string, string> Variables(LabInfo lab)
    {
        var port = lab.Port.ToString();
        return new()
        {
            ["DB_CONNECTION"] = "mysql", ["DB_HOST"] = "127.0.0.1", ["DB_PORT"] = port,
            ["DB_DATABASE"] = lab.Database, ["DB_NAME"] = lab.Database,
            ["DB_USERNAME"] = "root", ["DB_USER"] = "root", ["DB_PASSWORD"] = lab.Password, ["DB_PASS"] = lab.Password,
            ["DATABASE_URL"] = $"mysql://root:{lab.Password}@127.0.0.1:{port}/{lab.Database}",
            ["MYSQL_HOST"] = "127.0.0.1", ["MYSQL_TCP_PORT"] = port, ["MYSQL_PWD"] = lab.Password
        };
    }

    // ------------------------------------------------------------------ Herramientas

    private static IEnumerable<JsonElement> LabDefinitions()
    {
        yield return ToolHelpers.Definition("lab_start",
            "Laboratorio de pruebas: arranca un MySQL/MariaDB propio de este proyecto, aislado, en un puerto libre del 9000 en adelante y solo accesible desde este equipo. " +
            "Úsalo siempre que el trabajo necesite MySQL, en lugar del MySQL del usuario (puerto 3306), que no debes tocar salvo que lo pida. " +
            "Crea la base, puede importar un .sql del proyecto y conserva los datos entre sesiones. Mientras está en marcha, terminal_run, las comprobaciones y server_start " +
            "reciben la conexión en DB_HOST, DB_PORT, DB_DATABASE, DB_USERNAME, DB_PASSWORD y DATABASE_URL. Se detiene con server_stop.",
            new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["database"] = new { type = "string", description = "Nombre de la base que usa el proyecto (opcional)." },
                    ["import"] = new { type = "string", description = "Ruta relativa de un .sql del proyecto que se importará (opcional)." },
                    ["fresh"] = new { type = "boolean", description = "true borra los datos de este laboratorio y empieza de cero." }
                },
                additionalProperties = false
            });
        yield return ToolHelpers.Definition("lab_sql", "Ejecuta SQL en el MySQL del laboratorio del proyecto y devuelve el resultado. Necesita lab_start antes.",
            new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["sql"] = new { type = "string", description = "Una o varias sentencias terminadas en punto y coma." },
                    ["database"] = new { type = "string", description = "Otra base del laboratorio (opcional)." }
                },
                required = new[] { "sql" },
                additionalProperties = false
            });
    }

    private static ToolExecution LabFail(string message) => new("Error: " + message, Failed: true);

    private readonly SemaphoreSlim _labGate = new(1, 1);

    private async Task<ToolExecution> LabStartAsync(JsonElement args, AppState state, Func<string, string, Task<bool>> confirm, CancellationToken token)
    {
        await _labGate.WaitAsync(token);
        try { return await LabStartCoreAsync(args, state, confirm, token); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or HttpRequestException
                                          or JsonException or InvalidDataException or System.ComponentModel.Win32Exception)
        { return LabFail(error.Message); }
        finally { _labGate.Release(); }
    }

    private async Task<ToolExecution> LabStartCoreAsync(JsonElement args, AppState state, Func<string, string, Task<bool>> confirm, CancellationToken token)
    {
        var workspace = WorkspaceKey(state.WorkspacePath);
        var root = Path.Combine(LabsDirectory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(workspace.ToLowerInvariant())))[..12].ToLowerInvariant());
        var data = Path.Combine(root, "datos");
        var infoPath = Path.Combine(root, "lab.json");
        var fresh = args.TryGetProperty("fresh", out var value) && value.ValueKind == JsonValueKind.True;

        var requested = ToolHelpers.GetString(args, "database")?.Trim();
        if (!string.IsNullOrEmpty(requested) && !DatabaseName().IsMatch(requested)) return LabFail("database solo admite letras, números y guion bajo (máximo 64).");
        string? script = null;
        if (ToolHelpers.GetString(args, "import")?.Trim() is { Length: > 0 } import)
        {
            script = ToolHelpers.Resolve(state.WorkspacePath, import);
            if (ToolHelpers.IsSecretPath(state.WorkspacePath, script)) return LabFail("la ruta está protegida.");
            if (!script.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) || !File.Exists(script)) return LabFail($"no existe el archivo .sql {import}.");
        }

        var saved = File.Exists(infoPath) ? JsonSerializer.Deserialize<LabInfo>(await File.ReadAllTextAsync(infoPath, token)) : null;
        var database = !string.IsNullOrEmpty(requested) ? requested : saved?.Database ?? DefaultDatabase(workspace);
        var engine = FindEngine();
        if (!await confirm("Iniciar laboratorio de pruebas",
                $"MySQL aislado para {workspace}\nBase: {database}" + (script is null ? string.Empty : $"\nImportar: {Path.GetFileName(script)}") +
                (fresh ? "\n⚠ Se borrarán los datos anteriores de este laboratorio." : string.Empty) +
                (engine is null ? "\n\nNo hay MySQL en este equipo: se descargará MariaDB portátil desde mariadb.org (unos 100 MB)." : string.Empty) +
                "\n\nSolo accesible desde este equipo. No usa ni modifica tu MySQL ni tus bases de datos."))
            return "El usuario rechazó iniciar el laboratorio.";

        engine ??= await DownloadEngineAsync(token);
        var version = FileVersionInfo.GetVersionInfo(Tool(engine, "mysqld", "mariadbd")!).FileVersion ?? "?";
        var identity = $"{engine}|{version}";

        Entry? running;
        lock (_gate) running = _servers.Values.FirstOrDefault(s => s.Running && s.LabWorkspace == workspace);
        if (fresh)
        {
            if (running is not null) { Stop(running.Id); running = null; }
            await DeleteLabAsync(root, token);
            saved = null;
        }

        var lab = running is not null && Labs.TryGetValue(workspace, out var active) ? active with { Database = database } : null;
        if (lab is null)
        {
            if (saved is not null && Directory.Exists(data) && saved.Engine != identity)
                return LabFail("el MySQL de este equipo ha cambiado de versión y los datos del laboratorio son de la anterior. Vuelve a llamar con fresh:true para empezar de cero (se pierden los datos de prueba).");
            lab = new LabInfo(workspace, identity, FreePort(saved?.Port ?? 0), saved?.Password ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant(), database);
            if (saved is null || !Directory.Exists(data))
            {
                await DeleteLabAsync(root, token);
                Directory.CreateDirectory(root);
                var problem = await InitializeAsync(engine, data, lab, token);
                if (problem is not null) { await DeleteLabAsync(root, CancellationToken.None); return LabFail("no se pudieron crear los datos del laboratorio.\n" + problem); }
            }
            var (entry, failure) = await LaunchLabAsync(engine, root, data, lab, saved is null, token);
            if (failure is not null) return LabFail(failure);
            running = entry;
        }

        await File.WriteAllTextAsync(infoPath, JsonSerializer.Serialize(lab), token);
        Labs[workspace] = lab;
        var created = await SqlAsync(engine, lab, null, $"CREATE DATABASE IF NOT EXISTS `{database}` CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;", token);
        if (created.Code != 0) return LabFail("MySQL arrancó, pero no se pudo crear la base.\n" + created.Output);
        var note = string.Empty;
        if (script is not null)
        {
            await using var stream = File.OpenRead(script);
            var imported = await ClientAsync(engine, lab, database, stream, TimeSpan.FromMinutes(10), token);
            if (imported.Code != 0) return LabFail($"el laboratorio está en marcha en el puerto {lab.Port}, pero la importación de {Path.GetFileName(script)} falló.\n{imported.Output}");
            note = $"Importado {Path.GetFileName(script)}.\n";
        }
        var tables = await SqlAsync(engine, lab, null, "SELECT VERSION() AS version; SELECT table_schema AS base, COUNT(*) AS tablas FROM information_schema.tables WHERE table_schema NOT IN ('mysql','information_schema','performance_schema','sys') GROUP BY table_schema;", token);
        ServersChanged?.Invoke();
        return new($"Laboratorio en marcha: MySQL #{running!.Id} en 127.0.0.1:{lab.Port}, base {database}.\n{note}{tables.Output}\n" +
                   $"Conexión: host 127.0.0.1, puerto {lab.Port}, usuario root, contraseña {lab.Password} (solo vale para este laboratorio).\n" +
                   "Ya está en las variables DB_HOST, DB_PORT, DB_DATABASE, DB_USERNAME, DB_PASSWORD y DATABASE_URL de todo lo que ejecutes en el proyecto; el comando mysql también apunta aquí. " +
                   "Si el código tiene la conexión fija, haz que lea esas variables y conserve sus valores actuales como predeterminados; no escribas esta contraseña en el proyecto.\n" +
                   $"Reinicia los servidores web que ya estuvieran abiertos. Detenlo con server_stop {{\"id\":{running.Id}}}; los datos se conservan.",
            Summary: $"MySQL en el puerto {lab.Port}");
    }

    private async Task<ToolExecution> LabSqlAsync(JsonElement args, AppState state, Func<string, string, Task<bool>> confirm, CancellationToken token)
    {
        var sql = ToolHelpers.GetString(args, "sql")?.Trim();
        if (string.IsNullOrEmpty(sql)) return LabFail("falta sql.");
        if (LabFor(state.WorkspacePath) is not { } lab || FindEngine() is not { } engine) return LabFail("el laboratorio no está en marcha. Arráncalo antes con lab_start.");
        var database = ToolHelpers.GetString(args, "database")?.Trim() is { Length: > 0 } other ? other : lab.Database;
        if (!DatabaseName().IsMatch(database)) return LabFail("database no es un nombre válido.");
        if (!await confirm("Ejecutar SQL en el laboratorio", $"Base de pruebas: {database}\n\n{ToolHelpers.Limit(sql, 3_000)}")) return "El usuario rechazó la consulta.";
        try
        {
            var (code, output) = await SqlAsync(engine, lab, database, sql.EndsWith(';') ? sql : sql + ";", token);
            return code == 0
                ? new(output.Length == 0 ? "Hecho, sin filas que mostrar." : output, Summary: "SQL ejecutado")
                : new("Error de MySQL:\n" + output, Summary: "Error de SQL", Failed: true);
        }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception) { return LabFail(error.Message); }
    }

    // ------------------------------------------------------------------ Motor

    /// <summary>Carpeta bin del MySQL/MariaDB disponible: el portátil de Nexora o uno ya instalado (solo se usa el programa).</summary>
    private static string? FindEngine()
    {
        var folders = new List<string>();
        void Add(string parent, string pattern)
        {
            try { if (Directory.Exists(parent)) folders.AddRange(Directory.GetDirectories(parent, pattern).OrderDescending().Select(d => Path.Combine(d, "bin"))); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        Add(Path.Combine(LabsDirectory, "motor"), "mariadb-*");
        folders.AddRange(TerminalTool.ExtraToolPaths);
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "MariaDB*");
        Add(@"C:\laragon\bin\mysql", "*");
        Add(@"C:\wamp64\bin\mysql", "*");
        Add(@"C:\wamp64\bin\mariadb", "*");
        return folders.FirstOrDefault(f => Tool(f, "mysqld", "mariadbd") is not null && Tool(f, "mysql", "mariadb") is not null);
    }

    private static string? Tool(string folder, params string[] names) => names.Select(n => Path.Combine(folder, n + ".exe")).FirstOrDefault(File.Exists);

    /// <summary>Descarga la versión de soporte largo de MariaDB en zip (sin instalador) y comprueba su huella oficial.</summary>
    private static async Task<string> DownloadEngineAsync(CancellationToken token)
    {
        var (url, hash) = await FindDownloadAsync(token);
        var target = Path.Combine(LabsDirectory, "motor");
        var work = Path.Combine(LabsDirectory, "motor.descarga");
        if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        Directory.CreateDirectory(work);
        try
        {
            var zip = Path.Combine(work, "mariadb.zip");
            var file = await InstallTools.FetchAsync(url, zip, hash, token);
            if (file.Error is not null) throw new InvalidOperationException("no se pudo descargar MariaDB: " + file.Error);
            var unpacked = Path.Combine(work, "contenido");
            await Task.Run(() => ZipFile.ExtractToDirectory(zip, unpacked), token);
            Directory.CreateDirectory(target);
            foreach (var folder in Directory.GetDirectories(unpacked, "mariadb-*"))
            {
                var final = Path.Combine(target, Path.GetFileName(folder));
                if (!Directory.Exists(final)) Directory.Move(folder, final);
            }
        }
        finally { try { Directory.Delete(work, recursive: true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } }
        return FindEngine() ?? throw new InvalidOperationException("la descarga de MariaDB no contiene los programas esperados.");
    }

    internal static async Task<(Uri Url, string Sha256)> FindDownloadAsync(CancellationToken token)
    {
        const string api = "https://downloads.mariadb.org/rest-api/mariadb/";
        async Task<JsonDocument> Get(string path) => JsonDocument.Parse(await WebTools.Public.GetStringAsync(api + path, token));
        using var majors = await Get(string.Empty);
        var major = majors.RootElement.GetProperty("major_releases").EnumerateArray()
            .First(r => r.GetProperty("release_status").GetString() == "Stable" && r.GetProperty("release_support_type").GetString() == "Long Term Support")
            .GetProperty("release_id").GetString();
        using var latest = await Get(major + "/latest/");
        foreach (var release in latest.RootElement.GetProperty("releases").EnumerateObject())
            foreach (var file in release.Value.GetProperty("files").EnumerateArray())
                if (Regex.IsMatch(file.GetProperty("file_name").GetString() ?? string.Empty, @"^mariadb-[\d.]+-winx64\.zip$")
                    && file.GetProperty("checksum").GetProperty("sha256sum").GetString() is { Length: 64 } hash)
                    return (new Uri($"{api}{release.Name}/{file.GetProperty("file_name").GetString()}"), hash);
        throw new InvalidOperationException("mariadb.org no ofrece ahora una versión portátil para Windows.");
    }

    // ------------------------------------------------------------------ Arranque

    private static async Task<string?> InitializeAsync(string engine, string data, LabInfo lab, CancellationToken token)
    {
        var installer = Tool(engine, "mysql_install_db", "mariadb-install-db");
        var (code, output) = installer is not null
            ? await RunAsync(installer, [$"--datadir={data}", $"--password={lab.Password}"], null, null, TimeSpan.FromMinutes(3), token)
            : await RunAsync(Tool(engine, "mysqld")!, ["--no-defaults", "--initialize-insecure", $"--basedir={Path.GetDirectoryName(engine)}", $"--datadir={data}", "--console"], null, null, TimeSpan.FromMinutes(3), token);
        return code == 0 && Directory.Exists(data) ? null : output;
    }

    private async Task<(Entry? Entry, string? Failure)> LaunchLabAsync(string engine, string root, string data, LabInfo lab, bool firstTime, CancellationToken token)
    {
        var files = Path.Combine(root, "archivos");
        Directory.CreateDirectory(files);
        // --no-defaults va primero: impide leer el my.ini (y por tanto los datos) del MySQL del usuario.
        var start = StartInfo(Tool(engine, "mysqld", "mariadbd")!,
        [
            "--no-defaults", $"--basedir={Path.GetDirectoryName(engine)}", $"--datadir={data}", $"--port={lab.Port}", "--bind-address=127.0.0.1", "--console",
            $"--secure-file-priv={files}", "--local-infile=0", "--character-set-server=utf8mb4", "--innodb-buffer-pool-size=64M", "--loose-mysqlx=0"
        ]);
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        Entry entry;
        lock (_gate)
            entry = new Entry
            {
                Id = _nextId++, Command = LabCommand, Directory = lab.Workspace, Process = process, Port = lab.Port, Url = $"127.0.0.1:{lab.Port}", LabWorkspace = lab.Workspace,
                Shutdown = () => ShutdownLab(engine, lab, process)
            };
        void OnLine(string? line)
        {
            if (line is null) return;
            lock (entry.Log)
            {
                entry.Log.AppendLine(line);
                if (entry.Log.Length > 200_000) entry.Log.Remove(0, entry.Log.Length - 120_000);
            }
        }
        process.OutputDataReceived += (_, e) => OnLine(e.Data);
        process.ErrorDataReceived += (_, e) => OnLine(e.Data);
        process.Exited += (_, _) =>
        {
            if (Labs.TryGetValue(lab.Workspace, out var current) && current.Port == lab.Port) Labs.TryRemove(lab.Workspace, out var _);
            ServersChanged?.Invoke();
        };
        process.Start();
        ChildProcessJob.Add(process);
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        lock (_gate) _servers[entry.Id] = entry;
        ServersChanged?.Invoke();

        // El Oracle MySQL recién creado aún no tiene contraseña: se pone en la primera conexión.
        var setPassword = firstTime && Tool(engine, "mysql_install_db", "mariadb-install-db") is null;
        var watch = Stopwatch.StartNew();
        var last = string.Empty;
        try
        {
            while (entry.Running && watch.Elapsed < TimeSpan.FromSeconds(60))
            {
                await Task.Delay(300, token);
                if (!await IsListeningAsync(lab.Port, token)) continue;
                var (code, output) = await SqlAsync(engine, setPassword ? lab with { Password = string.Empty } : lab, null,
                    setPassword ? $"ALTER USER 'root'@'localhost' IDENTIFIED BY '{lab.Password}';" : "SELECT 1;", token);
                if (code == 0 && entry.Running) return (entry, null);
                last = output;
            }
        }
        catch (OperationCanceledException) { Stop(entry.Id); throw; }
        string log;
        lock (entry.Log) log = entry.Log.ToString();
        Stop(entry.Id);
        return (null, $"MySQL no arrancó en el puerto {lab.Port}.\n{last}\n{ToolArguments.LimitHeadTail(log, 4_000)}");
    }

    /// <summary>Apagado ordenado: MySQL cierra sus archivos. Si no responde, quien llama termina el proceso.</summary>
    private static void ShutdownLab(string engine, LabInfo lab, Process process)
    {
        Labs.TryRemove(lab.Workspace, out _);
        if (process.HasExited || Tool(engine, "mysqladmin", "mariadb-admin") is not { } admin) return;
        using var stop = Process.Start(StartInfo(admin, ["--no-defaults", "--protocol=tcp", "--host=127.0.0.1", $"--port={lab.Port}", "--user=root", "--connect-timeout=3", "shutdown"], lab.Password));
        if (stop is null) return;
        if (!stop.WaitForExit(5_000)) stop.Kill();
        process.WaitForExit(8_000);
    }

    /// <summary>Borra únicamente la carpeta de este laboratorio, dentro de los datos de Nexora.</summary>
    private static async Task DeleteLabAsync(string root, CancellationToken token)
    {
        for (var attempt = 0; Directory.Exists(root); attempt++)
        {
            try { Directory.Delete(root, recursive: true); }
            // MySQL puede tardar un instante en soltar sus archivos.
            catch (Exception error) when (error is IOException or UnauthorizedAccessException && attempt < 10) { await Task.Delay(300, token); }
        }
    }

    // ------------------------------------------------------------------ Cliente

    private static Task<(int Code, string Output)> SqlAsync(string engine, LabInfo lab, string? database, string sql, CancellationToken token) =>
        ClientAsync(engine, lab, database, new MemoryStream(Encoding.UTF8.GetBytes(sql)), TimeSpan.FromMinutes(2), token);

    /// <summary>--binary-mode desactiva las órdenes propias del cliente (\!, source, tee): un .sql no puede ejecutar programas ni leer archivos.</summary>
    private static Task<(int Code, string Output)> ClientAsync(string engine, LabInfo lab, string? database, Stream input, TimeSpan timeout, CancellationToken token)
    {
        List<string> arguments = ["--no-defaults", "--protocol=tcp", "--host=127.0.0.1", $"--port={lab.Port}", "--user=root", "--default-character-set=utf8mb4", "--binary-mode", "--table", "--connect-timeout=10"];
        if (database is not null) arguments.Add("--database=" + database);
        return RunAsync(Tool(engine, "mysql", "mariadb")!, arguments, lab.Password, input, timeout, token);
    }

    private static ProcessStartInfo StartInfo(string program, IEnumerable<string> arguments, string? password = null)
    {
        var start = new ProcessStartInfo(program, arguments)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var name in new[] { "MYSQL_PWD", "MYSQL_HOST", "MYSQL_TCP_PORT", "MYSQL_HOME" }) start.Environment.Remove(name);
        if (!string.IsNullOrEmpty(password)) start.Environment["MYSQL_PWD"] = password;
        return start;
    }

    private static async Task<(int Code, string Output)> RunAsync(string program, IEnumerable<string> arguments, string? password, Stream? input, TimeSpan timeout, CancellationToken token)
    {
        using var process = Process.Start(StartInfo(program, arguments, password))!;
        ChildProcessJob.Add(process);
        var stdout = ReadLimitedAsync(process.StandardOutput);
        var stderr = ReadLimitedAsync(process.StandardError);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        try
        {
            try { if (input is not null) await input.CopyToAsync(process.StandardInput.BaseStream, limit.Token); process.StandardInput.Close(); }
            // El cliente cierra la entrada en cuanto encuentra un error: su mensaje explica el motivo.
            catch (IOException) { }
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            token.ThrowIfCancellationRequested();
            return (-1, "Se agotó el tiempo de espera.");
        }
        return (process.ExitCode, ToolArguments.LimitHeadTail((await stdout + "\n" + await stderr).Trim(), 12_000));
    }

    /// <summary>Un SELECT puede devolver millones de filas: se consume todo, pero solo se guarda el principio.</summary>
    private static async Task<string> ReadLimitedAsync(StreamReader reader)
    {
        var text = new StringBuilder();
        var buffer = new char[8192];
        int read;
        while ((read = await reader.ReadAsync(buffer)) > 0)
            if (text.Length < 200_000) text.Append(buffer, 0, read);
        return text.ToString();
    }

    private static string DefaultDatabase(string workspace)
    {
        var name = Regex.Replace(Path.GetFileName(workspace).ToLowerInvariant(), "[^a-z0-9_]+", "_").Trim('_');
        return name.Length == 0 ? "laboratorio" : name.Length > 60 ? name[..60] : name;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_]{1,64}$")]
    private static partial Regex DatabaseName();
}
