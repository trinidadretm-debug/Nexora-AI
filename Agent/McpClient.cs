using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NexoraAI.Agent;

public sealed record McpToolInfo(string Server, string Name, string Description, JsonElement InputSchema);

/// <summary>Transporte JSON-RPC 2.0 de MCP.</summary>
internal interface IMcpTransport : IAsyncDisposable
{
    bool IsAlive { get; }
    event Action<string>? Log;
    event Action<JsonElement>? Notification;
    Task<JsonElement> RequestAsync(string method, object? parameters, TimeSpan timeout, CancellationToken token);
    Task NotifyAsync(string method, object? parameters, CancellationToken token);
}

/// <summary>Servidor MCP local lanzado como proceso hijo; mensajes JSON delimitados por saltos de línea sobre stdin/stdout.</summary>
internal sealed class StdioTransport : IMcpTransport
{
    private readonly Process _process;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly string? _rootUri;
    private long _nextId;
    private volatile bool _closed;

    public event Action<string>? Log;
    public event Action<JsonElement>? Notification;
    public bool IsAlive
    {
        get
        {
            if (_closed) return false;
            try { return !_process.HasExited; }
            catch (InvalidOperationException) { return false; } // proceso ya liberado
        }
    }

    public StdioTransport(string command, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env, string? workingDirectory)
    {
        _rootUri = string.IsNullOrWhiteSpace(workingDirectory) ? null : new Uri(Path.GetFullPath(workingDirectory) + Path.DirectorySeparatorChar).AbsoluteUri;
        var start = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
            WorkingDirectory = Directory.Exists(workingDirectory) ? workingDirectory : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        var resolved = ResolveExecutable(command);
        if (resolved is not null && resolved.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            start.FileName = resolved;
            foreach (var arg in args) start.ArgumentList.Add(arg);
        }
        else
        {
            // npx, uvx, etc. son lanzadores .cmd: se ejecutan a través de cmd.exe.
            start.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            start.Arguments = "/d /s /c \"" + string.Join(' ', new[] { resolved ?? command }.Concat(args).Select(Quote)) + "\"";
        }
        foreach (var (key, value) in env) start.Environment[key] = value;
        _process = Process.Start(start) ?? throw new InvalidOperationException($"No se pudo iniciar {command}.");
        ChildProcessJob.Add(_process);
        _ = Task.Run(ReadLoopAsync);
        _ = Task.Run(async () =>
        {
            while (await _process.StandardError.ReadLineAsync() is { } line) Log?.Invoke(line);
        });
    }

    private static string Quote(string value) =>
        value.Length > 0 && !value.Any(c => char.IsWhiteSpace(c) || c is '"' or '&' or '|' or '<' or '>' or '^') ? value
            : "\"" + value.Replace("\"", "\\\"") + "\"";

    private static string? ResolveExecutable(string command)
    {
        if (Path.IsPathRooted(command)) return File.Exists(command) ? command : null;
        var extensions = Path.HasExtension(command) ? [string.Empty]
            : (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var extension in extensions)
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim().Trim('"'), command + extension);
                    if (File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException) { }
            }
        return null;
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (await _process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonElement message;
                try { using var doc = JsonDocument.Parse(line); message = doc.RootElement.Clone(); }
                catch (JsonException) { Log?.Invoke(line); continue; }
                // Un mensaje mal formado no debe cortar la conexión con el servidor.
                try { await HandleAsync(message); }
                catch (Exception error) { Log?.Invoke("Mensaje MCP ignorado: " + error.Message); }
            }
        }
        catch (Exception error) { Log?.Invoke("Lectura MCP detenida: " + error.Message); }
        finally
        {
            _closed = true;
            foreach (var pending in _pending.Values) pending.TrySetException(new IOException("El servidor MCP se cerró."));
            _pending.Clear();
        }
    }

    private async Task HandleAsync(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object) return;
        var hasId = message.TryGetProperty("id", out var id) && id.ValueKind is JsonValueKind.Number or JsonValueKind.String;
        var hasMethod = message.TryGetProperty("method", out var method);
        if (hasId && !hasMethod)
        {
            if (id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var number) && _pending.TryRemove(number, out var tcs))
            {
                if (message.TryGetProperty("error", out var error))
                    tcs.TrySetException(new InvalidOperationException(McpClient.ErrorText(error)));
                else
                    tcs.TrySetResult(message.TryGetProperty("result", out var result) ? result.Clone() : default);
            }
            return;
        }
        if (hasMethod && hasId)
        {
            // Solicitudes del servidor al cliente.
            object response = method.GetString() switch
            {
                "ping" => new { jsonrpc = "2.0", id = JsonSerializer.Deserialize<JsonNode>(id.GetRawText()), result = new { } },
                "roots/list" => new
                {
                    jsonrpc = "2.0", id = JsonSerializer.Deserialize<JsonNode>(id.GetRawText()),
                    result = new { roots = _rootUri is null ? Array.Empty<object>() : new object[] { new { uri = _rootUri, name = "workspace" } } }
                },
                _ => new { jsonrpc = "2.0", id = JsonSerializer.Deserialize<JsonNode>(id.GetRawText()), error = new { code = -32601, message = "Método no soportado por Nexora AI" } }
            };
            await WriteAsync(JsonSerializer.Serialize(response), CancellationToken.None);
            return;
        }
        if (hasMethod) Notification?.Invoke(message);
    }

    private async Task WriteAsync(string json, CancellationToken token)
    {
        await _writeGate.WaitAsync(token);
        try
        {
            await _process.StandardInput.WriteLineAsync(json.AsMemory(), token);
            await _process.StandardInput.FlushAsync(token);
        }
        finally { _writeGate.Release(); }
    }

    public async Task<JsonElement> RequestAsync(string method, object? parameters, TimeSpan timeout, CancellationToken token)
    {
        if (!IsAlive) throw new IOException("El servidor MCP no está en ejecución.");
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            // Si la lectura acabó justo antes de registrar la petición, nadie la respondería.
            if (_closed) throw new IOException("El servidor MCP se cerró.");
            await WriteAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters ?? new { } }), token);
            return await tcs.Task.WaitAsync(timeout, token);
        }
        finally { _pending.TryRemove(id, out _); }
    }

    public Task NotifyAsync(string method, object? parameters, CancellationToken token) =>
        WriteAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", method, @params = parameters ?? new { } }), token);

    public async ValueTask DisposeAsync()
    {
        try { _process.StandardInput.Close(); } catch { }
        try
        {
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _process.WaitForExitAsync(wait.Token);
        }
        catch { try { _process.Kill(entireProcessTree: true); } catch { } }
        _process.Dispose();
    }
}

/// <summary>Transporte MCP "Streamable HTTP" (POST JSON-RPC con respuesta JSON o SSE).</summary>
internal sealed class HttpTransport(Uri endpoint, IReadOnlyDictionary<string, string> headers) : IMcpTransport
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private string? _session;
    private string? _protocol;
    private long _nextId;
    private bool _disposed;

    public bool IsAlive => !_disposed;
    public event Action<string>? Log;
    public event Action<JsonElement>? Notification;

    private HttpRequestMessage Create(object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (_session is not null) request.Headers.Add("Mcp-Session-Id", _session);
        if (_protocol is not null) request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", _protocol);
        foreach (var (key, value) in headers) request.Headers.TryAddWithoutValidation(key, value);
        return request;
    }

    public async Task<JsonElement> RequestAsync(string method, object? parameters, TimeSpan timeout, CancellationToken token)
    {
        var id = Interlocked.Increment(ref _nextId);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            var result = await SendAsync(id, method, parameters, deadline);
            if (method == "initialize" && result.ValueKind == JsonValueKind.Object && result.TryGetProperty("protocolVersion", out var version)
                && version.ValueKind == JsonValueKind.String) _protocol = version.GetString();
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // Agotar el tiempo no es una cancelación del usuario: no debe detener la ejecución del agente.
            throw new TimeoutException($"El servidor MCP no respondió a {method} en {timeout.TotalSeconds:0} s.");
        }
    }

    private async Task<JsonElement> SendAsync(long id, string method, object? parameters, CancellationTokenSource deadline)
    {
        using var request = Create(new { jsonrpc = "2.0", id, method, @params = parameters ?? new { } });
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (response.Headers.TryGetValues("Mcp-Session-Id", out var sessions)) _session = sessions.FirstOrDefault() ?? _session;
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(deadline.Token));
            var data = new StringBuilder();
            while (await reader.ReadLineAsync(deadline.Token) is { } line)
            {
                if (line.StartsWith("data:", StringComparison.Ordinal)) { data.Append(line[5..].Trim()); continue; }
                if (line.Length != 0 || data.Length == 0) continue;
                var result = TryComplete(data.ToString(), id);
                data.Clear();
                if (result is { } value) return value;
            }
            if (data.Length > 0 && TryComplete(data.ToString(), id) is { } last) return last;
            throw new IOException("El servidor MCP cerró el flujo sin responder.");
        }
        var json = await response.Content.ReadAsStringAsync(deadline.Token);
        return TryComplete(json, id) ?? throw new IOException("Respuesta MCP sin resultado.");
    }

    private JsonElement? TryComplete(string json, long id)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (root.TryGetProperty("method", out _) && !root.TryGetProperty("id", out _)) { Notification?.Invoke(root.Clone()); return null; }
        if (!root.TryGetProperty("id", out var responseId) || responseId.ValueKind != JsonValueKind.Number || !responseId.TryGetInt64(out var number) || number != id) return null;
        if (root.TryGetProperty("error", out var error))
            throw new InvalidOperationException(McpClient.ErrorText(error));
        return root.TryGetProperty("result", out var result) ? result.Clone() : default(JsonElement);
    }

    public async Task NotifyAsync(string method, object? parameters, CancellationToken token)
    {
        using var request = Create(new { jsonrpc = "2.0", method, @params = parameters ?? new { } });
        using var response = await Http.SendAsync(request, token);
        if (!response.IsSuccessStatusCode) Log?.Invoke($"Notificación {method}: HTTP {(int)response.StatusCode}");
    }

    public ValueTask DisposeAsync() { _disposed = true; return ValueTask.CompletedTask; }
}

/// <summary>Cliente MCP: handshake, inventario de herramientas y llamadas.</summary>
public sealed class McpClient : IAsyncDisposable
{
    private readonly IMcpTransport _transport;
    public string Name { get; }
    public string? ServerInfo { get; private set; }
    public bool IsAlive => _transport.IsAlive;
    public event Action<string>? Log;
    public event Action? ToolsChanged;

    private McpClient(string name, IMcpTransport transport)
    {
        Name = name;
        _transport = transport;
        _transport.Log += line => Log?.Invoke(line);
        _transport.Notification += message =>
        {
            if (message.TryGetProperty("method", out var method) && method.GetString() == "notifications/tools/list_changed")
                ToolsChanged?.Invoke();
        };
    }

    internal static string ErrorText(JsonElement error) =>
        error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
            ? message.GetString()! : error.GetRawText();

    public static async Task<McpClient> ConnectAsync(McpServerConfig config, string? workspace, CancellationToken token, Action<string>? log = null)
    {
        IMcpTransport transport;
        if (!string.IsNullOrWhiteSpace(config.Url))
        {
            if (!Uri.TryCreate(config.Url, UriKind.Absolute, out var endpoint)
                || endpoint.Scheme is not ("https" or "http")
                || endpoint.UserInfo.Length != 0
                || endpoint.Scheme == "http" && !endpoint.IsLoopback)
                throw new InvalidOperationException("Los servidores MCP remotos deben usar HTTPS; HTTP solo se permite en localhost y la URL no puede incluir credenciales.");
            transport = new HttpTransport(endpoint, config.Headers ?? new());
        }
        else transport = new StdioTransport(config.Command ?? throw new InvalidOperationException("Falta el comando del servidor."),
                ExpandArgs(config.Args ?? [], workspace), config.Env ?? new(), workspace);
        var client = new McpClient(config.Name, transport);
        if (log is not null) client.Log += log;
        try
        {
            var result = await transport.RequestAsync("initialize", new
            {
                protocolVersion = "2025-06-18",
                capabilities = new { roots = new { listChanged = false } },
                clientInfo = new { name = "Nexora AI", version = "2.0.0" }
            }, TimeSpan.FromSeconds(60), token);
            if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("serverInfo", out var info))
                client.ServerInfo = $"{(info.TryGetProperty("name", out var n) ? n.GetString() : config.Name)} {(info.TryGetProperty("version", out var v) ? v.GetString() : string.Empty)}".Trim();
            await transport.NotifyAsync("notifications/initialized", null, token);
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    private static List<string> ExpandArgs(IEnumerable<string> args, string? workspace) =>
        args.Select(arg => arg.Replace("${workspace}", workspace ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase)).ToList();

    public async Task<IReadOnlyList<McpToolInfo>> ListToolsAsync(CancellationToken token)
    {
        var tools = new List<McpToolInfo>();
        string? cursor = null;
        do
        {
            var result = await _transport.RequestAsync("tools/list", cursor is null ? new { } : new { cursor }, TimeSpan.FromSeconds(30), token);
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("tools", out var list)) break;
            foreach (var tool in list.EnumerateArray())
            {
                var name = tool.GetProperty("name").GetString() ?? string.Empty;
                var description = tool.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? string.Empty : string.Empty;
                var schema = tool.TryGetProperty("inputSchema", out var s) && s.ValueKind == JsonValueKind.Object
                    ? s.Clone() : JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone();
                tools.Add(new McpToolInfo(Name, name, description, schema));
            }
            cursor = result.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        } while (!string.IsNullOrEmpty(cursor));
        return tools;
    }

    public async Task<(string Text, bool IsError, IReadOnlyList<(string Mime, string Data)> Images)> CallToolAsync(string tool, JsonElement arguments, CancellationToken token)
    {
        var result = await _transport.RequestAsync("tools/call", new { name = tool, arguments }, TimeSpan.FromMinutes(10), token);
        var isError = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("isError", out var e) && e.ValueKind == JsonValueKind.True;
        var text = new StringBuilder();
        var images = new List<(string, string)>();
        if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in content.EnumerateArray())
            {
                var type = part.TryGetProperty("type", out var t) ? t.GetString() : null;
                switch (type)
                {
                    case "text": text.AppendLine(part.GetProperty("text").GetString()); break;
                    case "image":
                        var mime = part.TryGetProperty("mimeType", out var m) ? m.GetString() ?? string.Empty : string.Empty;
                        text.AppendLine($"[imagen {mime}]");
                        if (images.Count < 4 && part.TryGetProperty("data", out var data) && data.GetString() is { Length: > 0 } encoded) images.Add((mime, encoded));
                        break;
                    case "resource":
                        if (part.TryGetProperty("resource", out var resource) && resource.TryGetProperty("text", out var rt)) text.AppendLine(rt.GetString());
                        else text.AppendLine("[recurso]");
                        break;
                    default: text.AppendLine(part.GetRawText()); break;
                }
            }
        }
        else if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("structuredContent", out var structured))
            text.Append(structured.GetRawText());
        return (text.ToString().TrimEnd(), isError, images);
    }

    public ValueTask DisposeAsync() => _transport.DisposeAsync();
}
