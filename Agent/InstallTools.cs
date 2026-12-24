using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NexoraAI.Services;

namespace NexoraAI.Agent;

/// <summary>Consigue lo que falta para terminar un trabajo: programas con winget y archivos de Internet dentro del proyecto.</summary>
public sealed class InstallTools : IToolExecutor
{
    private const long MaxDownload = 2L * 1024 * 1024 * 1024;

    public IEnumerable<JsonElement> GetDefinitions(AppState state)
    {
        if (!AgentToolService.CanEdit(state.PermissionMode)) yield break;
        if (state.TerminalEnabled)
            yield return ToolHelpers.Definition("app_install",
                "Busca o instala programas de Windows (Node.js, Python, Git, SDK…) con winget, el instalador oficial. Primero search para obtener el id exacto y después install. " +
                "Instala solo lo que haga falta para la tarea y si no está ya disponible. Para dependencias del proyecto usa su gestor (npm, pip, dotnet) en terminal_run.",
                new
                {
                    type = "object",
                    properties = new Dictionary<string, object>
                    {
                        ["action"] = new { type = "string", @enum = new[] { "search", "install" } },
                        ["query"] = new { type = "string", description = "Para search: nombre del programa." },
                        ["id"] = new { type = "string", description = "Para install: id exacto, p. ej. OpenJS.NodeJS.LTS." },
                        ["reason"] = new { type = "string", description = "Para install: para qué hace falta." }
                    },
                    required = new[] { "action" },
                    additionalProperties = false
                });
        if (state.WebEnabled && ToolHelpers.HasWorkspace(state.WorkspacePath))
            yield return ToolHelpers.Definition("file_download", "Descarga un archivo de Internet (herramienta, imagen, fuente, datos) y lo guarda en el proyecto. Usa siempre la fuente oficial. Para programas prefiere app_install.",
                new
                {
                    type = "object",
                    properties = new Dictionary<string, object>
                    {
                        ["url"] = new { type = "string", description = "Dirección https directa del archivo." },
                        ["path"] = new { type = "string", description = "Ruta relativa donde guardarlo, con nombre de archivo. No reemplaza archivos existentes." },
                        ["sha256"] = new { type = "string", description = "Huella oficial, si se conoce: si no coincide, se descarta." }
                    },
                    required = new[] { "url", "path" },
                    additionalProperties = false
                });
    }

    public bool Handles(string toolName) => toolName is "app_install" or "file_download";

    private static ToolExecution Fail(string message) => new("Error: " + message, Failed: true);

    public async Task<ToolExecution> ExecuteAsync(ChatToolCall call, AppState state, Func<string, string, Task<bool>> confirm, CancellationToken cancellationToken)
    {
        if (!AgentToolService.CanEdit(state.PermissionMode)) return Fail("elige un modo de autonomía que permita editar.");
        using var args = ToolHelpers.ParseArguments(call.Function.Arguments);
        try
        {
            if (call.Function.Name == "file_download")
                return state.WebEnabled ? await DownloadAsync(args.RootElement, state, confirm, cancellationToken) : Fail("Internet está desactivado en Capacidades.");
            return state.TerminalEnabled ? await InstallAsync(args.RootElement, confirm, cancellationToken) : Fail("la terminal está desactivada en Capacidades.");
        }
        catch (HttpRequestException error) { return Fail((error.InnerException as InvalidOperationException)?.Message ?? error.Message); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return Fail(error.Message); }
        catch (System.ComponentModel.Win32Exception) { return Fail("winget no está disponible. El usuario puede instalar «Instalador de aplicación» desde Microsoft Store."); }
    }

    // ------------------------------------------------------------------ winget

    private static async Task<ToolExecution> InstallAsync(JsonElement args, Func<string, string, Task<bool>> confirm, CancellationToken token)
    {
        if (ToolHelpers.GetString(args, "action") != "install")
        {
            var query = ToolHelpers.GetString(args, "query")?.Trim() ?? string.Empty;
            if (query.Length is 0 or > 100 || query.StartsWith('-')) return Fail("search necesita query con el nombre del programa.");
            var (_, found) = await WingetAsync(["search", "--query", query, "--source", "winget", "--count", "15", "--accept-source-agreements", "--disable-interactivity"], TimeSpan.FromSeconds(60), token);
            return new(found.Length == 0 ? "Sin resultados." : found, Summary: $"Programas para «{query}»");
        }
        var id = ToolHelpers.GetString(args, "id")?.Trim() ?? string.Empty;
        if (!Regex.IsMatch(id, @"^[A-Za-z0-9][\w.+-]{1,120}$")) return Fail("install necesita el id exacto que devuelve search, por ejemplo OpenJS.NodeJS.LTS.");
        if (!await confirm("Instalar programa", $"{id} (winget)\nMotivo: {ToolHelpers.GetString(args, "reason") ?? "no indicado"}\n\nSe aceptará la licencia del programa. Windows puede pedir permiso de administrador."))
            return "El usuario rechazó la instalación.";
        var (code, output) = await WingetAsync(["install", "--id", id, "--exact", "--source", "winget", "--silent", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity"], TimeSpan.FromMinutes(20), token);
        RefreshPath();
        const int alreadyInstalled = unchecked((int)0x8A15002B);
        if (code == alreadyInstalled) return new($"{id} ya estaba instalado y actualizado.\n{output}", Summary: $"{id} ya estaba instalado");
        return code == 0
            ? new($"{id} instalado. Las consolas nuevas ya lo encuentran.\n{output}", Summary: $"{id} instalado")
            : Fail($"winget terminó con el código 0x{code:X8}.\n{output}");
    }

    internal static async Task<(int Code, string Output)> WingetAsync(string[] arguments, TimeSpan timeout, CancellationToken token)
    {
        var start = new ProcessStartInfo("winget", arguments)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            token.ThrowIfCancellationRequested();
            return (-1, "Se agotó el tiempo de espera.");
        }
        return (process.ExitCode, Clean(await stdout + "\n" + await stderr));
    }

    /// <summary>Quita las barras de progreso y los giros que winget dibuja aunque no haya consola.</summary>
    internal static string Clean(string output) => ToolArguments.LimitHeadTail(string.Join('\n', output.Split('\r', '\n').Select(line => line.TrimEnd())
        .Where(line => line.Trim().Length > 2 && !line.Contains('█') && !line.Contains('▒') && !Regex.IsMatch(line, @"^\s*[\d.,]+ [KMG]?B / "))), 8_000);

    /// <summary>Los programas recién instalados cambian el PATH del Registro, no el de este proceso.</summary>
    private static void RefreshPath()
    {
        var known = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();
        foreach (var scope in new[] { EnvironmentVariableTarget.Machine, EnvironmentVariableTarget.User })
            foreach (var entry in (Environment.GetEnvironmentVariable("PATH", scope) ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries))
                if (!known.Contains(entry, StringComparer.OrdinalIgnoreCase)) known.Add(entry);
        Environment.SetEnvironmentVariable("PATH", string.Join(';', known));
    }

    // ------------------------------------------------------------------ Descargas

    private static async Task<ToolExecution> DownloadAsync(JsonElement args, AppState state, Func<string, string, Task<bool>> confirm, CancellationToken token)
    {
        if (!Uri.TryCreate(ToolHelpers.GetString(args, "url")?.Trim(), UriKind.Absolute, out var url) || url.Scheme != "https" || url.UserInfo.Length > 0) return Fail("url debe ser una dirección https directa y sin credenciales.");
        var relative = ToolHelpers.GetString(args, "path")?.Trim();
        if (string.IsNullOrEmpty(relative) || relative.EndsWith('/') || relative.EndsWith('\\')) return Fail("path debe incluir el nombre del archivo.");
        string target;
        try { target = ToolHelpers.Resolve(state.WorkspacePath, relative); }
        catch (InvalidOperationException error) { return Fail(error.Message); }
        if (ToolHelpers.IsSecretPath(state.WorkspacePath, target)) return Fail("la ruta está protegida.");
        if (File.Exists(target) || Directory.Exists(target)) return Fail("ya existe algo en esa ruta; elige otro nombre.");
        var expected = ToolHelpers.GetString(args, "sha256")?.Trim();
        if (!await confirm("Descargar archivo", $"{url}\nSe guardará en: {relative}")) return "El usuario rechazó la descarga.";

        var file = await FetchAsync(url, target, expected, token);
        if (file.Error is not null) return Fail(file.Error);
        // Marca de Internet: Windows (SmartScreen) revisa el archivo si se ejecuta.
        try { File.WriteAllText(target + ":Zone.Identifier", $"[ZoneTransfer]\r\nZoneId=3\r\nHostUrl={file.Url.GetLeftPart(UriPartial.Path)}\r\n"); } catch (IOException) { }
        return new($"Descargado {relative} ({file.Size:N0} bytes, {file.Type}) desde {file.Url.Host}.\nSHA-256: {file.Hash}", Summary: $"Descargado {relative}");
    }

    internal sealed record Fetched(Uri Url, string? Error = null, string Hash = "", long Size = 0, string? Type = null);

    /// <summary>Descarga por https a target, siguiendo redirecciones cifradas y comprobando la huella si se conoce.</summary>
    internal static async Task<Fetched> FetchAsync(Uri url, string target, string? expected, CancellationToken token)
    {
        Fetched Failed(string message) => new(url, message);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(20));
        var partial = target + ".descarga";
        try
        {
            for (var hop = 0; hop < 8; hop++)
            {
                using var response = await WebTools.Public.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    url = new Uri(url, location);
                    if (url.Scheme != "https") return Failed("la descarga redirige a una dirección sin cifrar.");
                    continue;
                }
                if (!response.IsSuccessStatusCode) return Failed($"el servidor respondió HTTP {(int)response.StatusCode}.");
                if (response.Content.Headers.ContentLength > MaxDownload) return Failed("el archivo supera 2 GB.");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                string hash;
                long size = 0;
                await using (var input = await response.Content.ReadAsStreamAsync(limit.Token))
                await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write))
                using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    var buffer = new byte[128 * 1024];
                    int read;
                    while ((read = await input.ReadAsync(buffer, limit.Token)) > 0)
                    {
                        if ((size += read) > MaxDownload) return Failed("el archivo supera 2 GB.");
                        sha.AppendData(buffer, 0, read);
                        await output.WriteAsync(buffer.AsMemory(0, read), limit.Token);
                    }
                    hash = Convert.ToHexString(sha.GetHashAndReset());
                }
                if (!string.IsNullOrEmpty(expected) && !hash.Equals(expected, StringComparison.OrdinalIgnoreCase)) return Failed($"la huella no coincide ({hash}); se descartó el archivo.");
                File.Move(partial, target);
                return new(url, null, hash, size, response.Content.Headers.ContentType?.MediaType);
            }
            return Failed("demasiadas redirecciones.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Failed("se agotó el tiempo de la descarga."); }
        finally { try { File.Delete(partial); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } }
    }
}
