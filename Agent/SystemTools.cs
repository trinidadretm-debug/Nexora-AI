using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using NexoraAI.Services;


namespace NexoraAI.Agent;

/// <summary>Conoce el equipo sin cambiarlo: aplicaciones instaladas (de escritorio y de la Store) y estado de Windows.</summary>
public sealed class SystemTools : IToolExecutor
{
    internal sealed record App(string Name, string Version, string Publisher, string Source, string? Folder, string? Program, DateTime? Installed, long? Size, string? PackageName = null);

    /// <summary>Proveedores a los que el usuario ya permitió enviar datos del equipo en esta sesión.</summary>
    private readonly HashSet<string> _allowed = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<JsonElement> GetDefinitions(AppState state)
    {
        if (!state.TerminalEnabled) yield break;
        yield return ToolHelpers.Definition("app_list",
            "Aplicaciones instaladas en este PC (escritorio y Microsoft Store). search: busca por nombre o editor, o las lista todas. analyze: una aplicación a fondo (carpeta, tamaño, firma, procesos y consumo, " +
            "inicio con Windows, servicios). updates: las que tienen actualización. No cambia nada; para instalar o actualizar usa app_install o terminal_run.",
            new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["action"] = new { type = "string", @enum = new[] { "search", "analyze", "updates" } },
                    ["query"] = new { type = "string", description = "Parte del nombre o del editor. Obligatorio en analyze." },
                    ["sort"] = new { type = "string", @enum = new[] { "name", "size", "date" }, description = "Orden de search: nombre, más grandes o más recientes." }
                },
                required = new[] { "action" },
                additionalProperties = false
            });
        yield return ToolHelpers.Definition("system_info",
            "Estado de este PC: versión de Windows, tiempo encendido, procesador, memoria, gráfica, espacio en discos, procesos que más memoria usan, programas que arrancan con Windows y reinicio pendiente. No cambia nada.",
            new { type = "object", properties = new Dictionary<string, object>(), additionalProperties = false });
    }

    public bool Handles(string toolName) => toolName is "app_list" or "system_info";

    public async Task<ToolExecution> ExecuteAsync(ChatToolCall call, AppState state, Func<string, string, Task<bool>> confirm, CancellationToken token)
    {
        if (!state.TerminalEnabled) return Fail("la terminal está desactivada en Capacidades.");
        using var args = ToolHelpers.ParseArguments(call.Function.Arguments);
        var root = args.RootElement;
        var action = call.Function.Name == "system_info" ? "info" : ToolHelpers.GetString(root, "action") ?? "search";
        var query = ToolHelpers.GetString(root, "query")?.Trim() ?? string.Empty;
        if (action == "analyze" && query.Length < 2) return Fail("analyze necesita query con el nombre de la aplicación.");
        if (action is not ("info" or "search" or "analyze" or "updates")) return Fail("action debe ser search, analyze o updates.");
        if (!_allowed.Contains(state.ProviderName))
        {
            if (!await confirm("Consultar datos de este PC", $"El agente leerá las aplicaciones instaladas y el estado de Windows. No cambia nada.\n\nEsa información se envía al modelo que usas ({state.ProviderName}). Se pregunta una vez por sesión."))
                return "El usuario rechazó compartir los datos del equipo.";
            _allowed.Add(state.ProviderName);
        }
        try
        {
            return action switch
            {
                "info" => new(await Task.Run(Info, token), Summary: "Estado del PC"),
                "updates" => await UpdatesAsync(token),
                "analyze" => await AnalyzeAsync(query, token),
                _ => await Task.Run(() => Search(query, ToolHelpers.GetString(root, "sort") ?? "name"), token)
            };
        }
        catch (System.ComponentModel.Win32Exception) { return Fail("winget no está disponible en este equipo."); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException or System.Security.SecurityException) { return Fail(error.Message); }
    }

    private static ToolExecution Fail(string message) => new("Error: " + message, Failed: true);

    // ------------------------------------------------------------------ Aplicaciones

    private static ToolExecution Search(string query, string sort)
    {
        var apps = Find(query);
        if (apps.Count == 0) return new($"No hay ninguna aplicación instalada que coincida con «{query}». Puede ser portátil: búscala con terminal_run.", Summary: "Sin coincidencias");
        var ordered = sort switch
        {
            "size" => apps.OrderByDescending(a => a.Size ?? -1),
            "date" => apps.OrderByDescending(a => a.Installed ?? DateTime.MinValue),
            _ => apps.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
        };
        var text = new StringBuilder($"{apps.Count} aplicaciones{(query.Length > 0 ? $" para «{query}»" : string.Empty)} (nombre | versión | editor | origen | instalada | tamaño declarado):\n");
        foreach (var app in ordered.Take(150))
            text.AppendLine($"{app.Name} | {app.Version} | {app.Publisher} | {app.Source} | {app.Installed:yyyy-MM-dd} | {(app.Size is { } size ? Bytes(size) : "?")}");
        if (apps.Count > 150) text.AppendLine($"… y {apps.Count - 150} más: afina con query.");
        return new(text.ToString(), Summary: $"{apps.Count} aplicaciones");
    }

    private static async Task<ToolExecution> AnalyzeAsync(string query, CancellationToken token)
    {
        var apps = Find(query);
        if (apps.Count == 0) return new($"No hay ninguna aplicación instalada que coincida con «{query}».", Summary: "Sin coincidencias");
        var chosen = apps.Where(a => a.Name.Equals(query, StringComparison.CurrentCultureIgnoreCase)).ToList();
        if (chosen.Count == 0) chosen = apps.OrderBy(a => a.Name.Length).Take(3).ToList();
        var text = new StringBuilder();
        foreach (var app in chosen.Take(3))
        {
            token.ThrowIfCancellationRequested();
            text.AppendLine(await DescribeAsync(app, token)).AppendLine();
        }
        var rest = apps.Except(chosen).Select(a => a.Name).Take(20).ToList();
        if (rest.Count > 0) text.AppendLine("Otras coincidencias: " + string.Join("; ", rest));
        return new(text.ToString().TrimEnd(), Summary: "Analizada: " + string.Join(", ", chosen.Take(3).Select(a => a.Name)));
    }

    private static async Task<string> DescribeAsync(App app, CancellationToken token)
    {
        var text = new StringBuilder($"## {app.Name}\nVersión: {Or(app.Version)} · Editor: {Or(app.Publisher)} · Origen: {app.Source} · Instalada: {(app.Installed is { } date ? date.ToString("yyyy-MM-dd") : "?")}\n");
        var folder = OwnFolder(app);
        text.AppendLine($"Carpeta: {folder ?? "no declarada"}");
        text.AppendLine($"Programa: {app.Program ?? "no identificado"}");
        if (folder is not null)
        {
            var (size, files, complete) = await Task.Run(() => Measure(folder, TimeSpan.FromSeconds(6)), token);
            text.AppendLine($"Ocupa: {(complete ? string.Empty : "más de ")}{Bytes(size)} en {files:N0} archivos (sin contar sus datos de usuario)");
        }
        else if (app.Size is { } declared) text.AppendLine($"Tamaño declarado: {Bytes(declared)}");
        if (app.Program is not null) text.AppendLine("Firma digital: " + await SignatureAsync(app.Program, token));
        if (app.PackageName is not null) text.AppendLine($"Para abrirla: explorer.exe \"shell:AppsFolder\\{app.PackageName}\"");
        if (folder is not null)
        {
            var running = Running(folder);
            text.AppendLine(running.Count == 0 ? "Procesos: no se ve ninguno en marcha" : $"Procesos: {running.Count} en marcha, {Bytes(running.Sum(p => p.Memory))} de memoria ({string.Join(", ", running.GroupBy(p => p.Name).Select(g => $"{g.Key} ×{g.Count()}").Take(8))})");
            var startup = Startup().Where(s => s.Command.Contains(folder, StringComparison.OrdinalIgnoreCase)).Select(s => s.Name).ToList();
            text.AppendLine("Arranca con Windows: " + (startup.Count == 0 ? "no se encontró entrada" : string.Join(", ", startup)));
            var services = Services(folder);
            text.AppendLine("Servicios: " + (services.Count == 0 ? "ninguno" : string.Join(", ", services)));
        }
        return text.ToString().TrimEnd();
    }

    private static async Task<ToolExecution> UpdatesAsync(CancellationToken token)
    {
        var (code, output) = await InstallTools.WingetAsync(["upgrade", "--source", "winget", "--accept-source-agreements", "--disable-interactivity"], TimeSpan.FromSeconds(90), token);
        return code == 0 || output.Length > 0 && code != -1
            ? new((output.Length == 0 ? "winget no encontró actualizaciones." : output) + "\n\nPara actualizar una: winget upgrade --id <Id> --exact (con permiso del usuario).", Summary: "Actualizaciones disponibles")
            : Fail("no se pudieron consultar las actualizaciones. " + output);
    }

    internal static List<App> Find(string query)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool Match(App app) => words.All(w => CultureInfo.CurrentCulture.CompareInfo.IndexOf(app.Name + " " + app.Publisher, w, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0);
        return Desktop().Concat(Store()).Where(Match).DistinctBy(a => (a.Name.ToLowerInvariant(), a.Version)).ToList();
    }

    /// <summary>Las mismas entradas que muestra «Aplicaciones instaladas»: Registro de 64 y 32 bits, del equipo y del usuario.</summary>
    private static List<App> Desktop()
    {
        var apps = new List<App>();
        foreach (var (hive, view, source) in new[]
                 {
                     (RegistryHive.LocalMachine, RegistryView.Registry64, "escritorio"), (RegistryHive.LocalMachine, RegistryView.Registry32, "escritorio (32 bits)"),
                     (RegistryHive.CurrentUser, RegistryView.Default, "escritorio (solo este usuario)")
                 })
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var uninstall = baseKey.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
            if (uninstall is null) continue;
            foreach (var id in uninstall.GetSubKeyNames())
            {
                try
                {
                    using var key = uninstall.OpenSubKey(id);
                    var name = Text(key, "DisplayName");
                    // Componentes internos y parches: Windows tampoco los enseña en su lista.
                    if (key is null || name.Length == 0 || key.GetValue("SystemComponent") is 1 || Text(key, "ParentKeyName").Length > 0) continue;
                    var folder = Text(key, "InstallLocation").Trim('"');
                    var icon = Text(key, "DisplayIcon");
                    var comma = icon.LastIndexOf(',');
                    if (comma > 2) icon = icon[..comma];
                    icon = Environment.ExpandEnvironmentVariables(icon.Trim('"', ' '));
                    var program = icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(icon) && !IsUninstaller(icon) ? icon : MainProgram(folder, name);
                    apps.Add(new App(name, Text(key, "DisplayVersion"), Text(key, "Publisher"), source, folder.Length > 3 && Directory.Exists(folder) ? Path.TrimEndingDirectorySeparator(folder) : null, program,
                        DateTime.TryParseExact(Text(key, "InstallDate"), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null,
                        key.GetValue("EstimatedSize") is int kilobytes ? (long)(uint)kilobytes * 1024 : null));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            }
        }
        return apps;
    }

    private static List<App> Store()
    {
        var apps = new List<App>();
        try
        {
            foreach (var package in new Windows.Management.Deployment.PackageManager().FindPackagesForUser(string.Empty))
            {
                try
                {
                    if (package.IsFramework || package.IsResourcePackage || package.SignatureKind == Windows.ApplicationModel.PackageSignatureKind.System) continue;
                    // Sin entrada en el menú Inicio es un componente, no una aplicación.
                    if (package.GetAppListEntries() is not { Count: > 0 } entries) continue;
                    var version = package.Id.Version;
                    apps.Add(new App(package.DisplayName, $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}", package.PublisherDisplayName, "Microsoft Store", package.InstalledLocation?.Path, null,
                        package.InstalledDate.LocalDateTime, null, entries[0].AppUserModelId));
                }
                catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException or ArgumentException) { }
            }
        }
        // Equipos sin servicio de la Store: quedan las de escritorio.
        catch (Exception error) when (error is COMException or UnauthorizedAccessException) { }
        return apps;
    }

    private static bool IsUninstaller(string path) => Path.GetFileName(path).Contains("unins", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(path).Contains("setup", StringComparison.OrdinalIgnoreCase);

    private static string? MainProgram(string folder, string name)
    {
        if (folder.Length <= 3 || !Directory.Exists(folder)) return null;
        try
        {
            var programs = Directory.EnumerateFiles(folder, "*.exe").Where(f => !IsUninstaller(f)).Take(200).ToList();
            var first = name.Split(' ')[0];
            return programs.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Contains(first, StringComparison.OrdinalIgnoreCase))
                ?? programs.OrderByDescending(f => new FileInfo(f).Length).FirstOrDefault();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Carpeta exclusiva de la aplicación. Una compartida (Archivos de programa, Windows) atribuiría a una app lo de las demás.</summary>
    private static string? OwnFolder(App app)
    {
        var folder = app.Folder ?? (app.Program is null ? null : Path.GetDirectoryName(app.Program));
        if (folder is null || Path.GetPathRoot(folder)?.TrimEnd('\\') == folder.TrimEnd('\\')) return null;
        var shared = new[]
        {
            Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ApplicationData,
            Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.CommonProgramFiles
        }.Select(Environment.GetFolderPath);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return shared.Contains(folder, StringComparer.OrdinalIgnoreCase) || folder.StartsWith(windows, StringComparison.OrdinalIgnoreCase) ? null : folder;
    }

    private static (long Size, int Files, bool Complete) Measure(string folder, TimeSpan limit)
    {
        var watch = Stopwatch.StartNew();
        long size = 0;
        var files = 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", options))
        {
            try { size += file.Length; files++; } catch (IOException) { }
            if (watch.Elapsed > limit) return (size, files, false);
        }
        return (size, files, true);
    }

    /// <summary>Windows valida la firma; la ruta viaja en una variable para que no pueda interpretarse como código.</summary>
    private static async Task<string> SignatureAsync(string program, CancellationToken token)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "[Console]::OutputEncoding=[Text.Encoding]::UTF8; $s=Get-AuthenticodeSignature -LiteralPath $env:NEXORA_FILE; \"$($s.Status)|$($s.SignerCertificate.Subject)\""])
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 };
        start.Environment["NEXORA_FILE"] = program;
        // La ruta de módulos de PowerShell 7 impide que la versión 5.1 cargue los suyos.
        start.Environment.Remove("PSModulePath");
        using var process = Process.Start(start)!;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var output = (await process.StandardOutput.ReadToEndAsync(limit.Token)).Trim();
            var split = output.IndexOf('|');
            if (split < 0) return "no se pudo comprobar";
            var signer = output[(split + 1)..];
            return output[..split] switch { "Valid" => "válida, " + signer, "NotSigned" => "sin firmar (no significa que sea maliciosa)", var other => $"⚠ {other} {signer}" };
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(); } catch (InvalidOperationException) { }
            token.ThrowIfCancellationRequested();
            return "no se pudo comprobar a tiempo";
        }
    }

    private static List<(string Name, long Memory)> Running(string folder)
    {
        var found = new List<(string, long)>();
        foreach (var process in Process.GetProcesses())
            using (process)
            {
                try { if (ImagePath(process.Id) is { } path && path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase)) found.Add((process.ProcessName, process.WorkingSet64)); }
                catch (InvalidOperationException) { }
            }
        return found;
    }

    /// <summary>Con el permiso mínimo: Process.MainModule enumera los módulos de cada proceso y tarda decenas de segundos.</summary>
    private static string? ImagePath(int id)
    {
        const uint queryLimitedInformation = 0x1000;
        var handle = OpenProcess(queryLimitedInformation, false, id);
        if (handle == 0) return null;
        try
        {
            var buffer = new char[1024];
            var length = buffer.Length;
            return QueryFullProcessImageName(handle, 0, buffer, ref length) ? new string(buffer, 0, length) : null;
        }
        finally { CloseHandle(handle); }
    }

    [DllImport("kernel32.dll")] private static extern nint OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(nint process, uint flags, [Out] char[] path, ref int length);
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    // ------------------------------------------------------------------ Windows

    private static List<(string Name, string Command)> Startup()
    {
        var entries = new List<(string, string)>();
        foreach (var (hive, view) in new[] { (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32), (RegistryHive.CurrentUser, RegistryView.Default) })
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var run = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            using var approved = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\" + (view == RegistryView.Registry32 ? "Run32" : "Run"));
            foreach (var name in run?.GetValueNames() ?? [])
                // Primer byte impar: el usuario la desactivó en el Administrador de tareas.
                if (!(approved?.GetValue(name) is byte[] { Length: > 0 } state && (state[0] & 1) == 1)) entries.Add((name, Environment.ExpandEnvironmentVariables(run!.GetValue(name)?.ToString() ?? string.Empty)));
        }
        foreach (var special in new[] { Environment.SpecialFolder.Startup, Environment.SpecialFolder.CommonStartup })
        {
            var folder = Environment.GetFolderPath(special);
            if (Directory.Exists(folder)) entries.AddRange(Directory.EnumerateFiles(folder).Where(f => !f.EndsWith("desktop.ini", StringComparison.OrdinalIgnoreCase)).Select(f => (Path.GetFileNameWithoutExtension(f), f)));
        }
        return entries.DistinctBy(e => e.Item1, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<string> Services(string folder)
    {
        var found = new List<string>();
        using var services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
        foreach (var id in services?.GetSubKeyNames() ?? [])
        {
            try
            {
                using var key = services!.OpenSubKey(id);
                if (Text(key, "ImagePath").Contains(folder + "\\", StringComparison.OrdinalIgnoreCase))
                    found.Add($"{id} ({key!.GetValue("Start") switch { 2 => "automático", 3 => "manual", 4 => "desactivado", _ => "del sistema" }})");
            }
            catch (System.Security.SecurityException) { }
        }
        return found;
    }

    private static string Info()
    {
        using var windows = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        using var processor = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
        // El Registro sigue diciendo «Windows 10» en Windows 11.
        var name = Text(windows, "ProductName");
        if (Environment.OSVersion.Version.Build >= 22000) name = name.Replace("Windows 10", "Windows 11");
        var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
        var text = new StringBuilder();
        text.AppendLine($"Windows: {name} {Text(windows, "DisplayVersion")} (compilación {Environment.OSVersion.Version.Build}), {RuntimeInformation.OSArchitecture}");
        text.AppendLine($"Encendido desde hace {(int)uptime.TotalDays} d {uptime.Hours} h {uptime.Minutes} min");
        text.AppendLine($"Procesador: {Text(processor, "ProcessorNameString").Trim()} · {Environment.ProcessorCount} hilos");
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (GlobalMemoryStatusEx(ref memory)) text.AppendLine($"Memoria: {Bytes((long)(memory.TotalPhysical - memory.AvailablePhysical))} en uso de {Bytes((long)memory.TotalPhysical)} ({memory.Load} %)");
        text.AppendLine("Gráfica: " + string.Join(", ", Graphics().DefaultIfEmpty("no identificada")));
        text.AppendLine("Discos:");
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable))
        {
            try { text.AppendLine($"  {drive.Name} {drive.VolumeLabel} ({drive.DriveFormat}): {Bytes(drive.AvailableFreeSpace)} libres de {Bytes(drive.TotalSize)}{(drive.AvailableFreeSpace < drive.TotalSize / 10 ? "  ⚠ poco espacio" : string.Empty)}"); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        var processes = new List<(string Name, long Memory)>();
        foreach (var process in Process.GetProcesses())
            using (process)
                try { processes.Add((process.ProcessName, process.WorkingSet64)); } catch (InvalidOperationException) { }
        text.AppendLine($"Procesos: {processes.Count}. Los que más memoria usan:");
        foreach (var group in processes.GroupBy(p => p.Name).Select(g => (g.Key, Count: g.Count(), Memory: g.Sum(p => p.Memory))).OrderByDescending(g => g.Memory).Take(10))
            text.AppendLine($"  {group.Key}{(group.Count > 1 ? $" ×{group.Count}" : string.Empty)}: {Bytes(group.Memory)}");
        var startup = Startup();
        text.AppendLine($"Arrancan con Windows ({startup.Count}): {(startup.Count == 0 ? "ninguno" : string.Join(", ", startup.Select(s => s.Name)))}");
        using var reboot = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");
        text.AppendLine("Reinicio pendiente por actualizaciones: " + (reboot is null ? "no" : "sí"));
        return text.ToString().TrimEnd();
    }

    private static List<string> Graphics()
    {
        var names = new List<string>();
        using var adapters = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
        foreach (var id in adapters?.GetSubKeyNames().Where(n => n.All(char.IsAsciiDigit)) ?? [])
        {
            try
            {
                using var key = adapters!.OpenSubKey(id);
                if (Text(key, "DriverDesc") is { Length: > 0 } name) names.Add(name);
            }
            catch (System.Security.SecurityException) { }
        }
        return names.Distinct().ToList();
    }

    private static string Text(RegistryKey? key, string name) => key?.GetValue(name)?.ToString()?.Trim() ?? string.Empty;

    private static string Or(string value) => value.Length == 0 ? "?" : value;

    private static string Bytes(long value) => value switch
    {
        >= 1L << 30 => $"{value / (double)(1L << 30):N1} GB",
        >= 1L << 20 => $"{value / (double)(1L << 20):N0} MB",
        _ => $"{value / 1024.0:N0} KB"
    };
}
