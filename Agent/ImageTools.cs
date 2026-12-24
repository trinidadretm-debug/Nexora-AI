using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using NexoraAI.Services;

namespace NexoraAI.Agent;

/// <summary>
/// Genera imágenes con un servidor de este equipo y las guarda en el proyecto. Reconoce LlamaDesk (crear_imagen por MCP),
/// la API de imágenes de OpenAI (LocalAI, sd-server…) y Automatic1111/Forge. Si ninguno responde, no se ofrece.
/// </summary>
public sealed class ImageTools : IToolExecutor
{
    internal enum Kind { LlamaDesk, OpenAi, Automatic1111 }
    internal sealed record Backend(Kind Kind, string Url);
    private sealed record Probe(Task<Backend?> Result, DateTime Started);

    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(2) }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly ConcurrentDictionary<string, Probe> _probes = new();
    /// <summary>Otros servidores locales que se comprueban cuando el proveedor actual no genera imágenes.</summary>
    internal string[] Fallbacks { get; init; } = ["http://127.0.0.1:11434/v1", "http://127.0.0.1:7860"];

    public IEnumerable<JsonElement> GetDefinitions(AppState state)
    {
        if (!Usable(state)) yield break;
        var probe = Detect(state);
        // La primera vez se espera un instante; después se usa lo que se sepa y se actualiza en segundo plano.
        if (!probe.Result.IsCompleted) probe.Result.Wait(400);
        if (!probe.Result.IsCompletedSuccessfully || probe.Result.Result is null) yield break;
        yield return ToolHelpers.Definition("image_generate",
            "Genera una imagen con el modelo local y la guarda en el proyecto. Úsala cuando el trabajo necesite ilustraciones, fotos, fondos o portadas que no existan; para iconos, logotipos sencillos y diagramas escribe SVG. " +
            "Puede tardar minutos: pide solo las necesarias, míralas al terminar y enlázalas en el código con su texto alternativo.",
            new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["prompt"] = new { type = "string", description = "Descripción detallada en inglés: sujeto, estilo, luz, composición y colores del proyecto." },
                    ["path"] = new { type = "string", description = "Ruta relativa donde guardarla, p. ej. public/img/portada.png." },
                    ["width"] = new { type = "integer", minimum = 256, maximum = 2048 },
                    ["height"] = new { type = "integer", minimum = 256, maximum = 2048 },
                    ["negative"] = new { type = "string", description = "Lo que no debe aparecer." },
                    ["replace"] = new { type = "boolean", description = "true para reemplazar una imagen existente." }
                },
                required = new[] { "prompt", "path" },
                additionalProperties = false
            });
    }

    private static bool Usable(AppState state) => AgentToolService.CanEdit(state.PermissionMode) && ToolHelpers.HasWorkspace(state.WorkspacePath);
    public bool Handles(string toolName) => toolName == "image_generate";
    private static ToolExecution Fail(string message) => new("Error: " + message, Failed: true);

    // ------------------------------------------------------------------ Detección

    private Probe Detect(AppState state)
    {
        var key = state.BaseUrl;
        var apiKey = state.ApiKey;
        if (_probes.TryGetValue(key, out var known) && (!known.Result.IsCompleted || DateTime.UtcNow - known.Started < TimeSpan.FromMinutes(1))) return known;
        var fresh = new Probe(Task.Run(() => FindAsync(key, apiKey)), DateTime.UtcNow);
        _probes[key] = fresh;
        // Mientras se vuelve a comprobar, sigue valiendo lo último que se supo.
        return known is { Result.IsCompletedSuccessfully: true } ? known : fresh;
    }

    private async Task<Backend?> FindAsync(string baseUrl, string? apiKey)
    {
        var candidates = new List<(string Url, string? Key)>();
        // localhost puede tardar 2 s en Windows si el servidor solo escucha en IPv4.
        if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && uri.IsLoopback) candidates.Add((baseUrl.Replace("//localhost", "//127.0.0.1").TrimEnd('/'), apiKey));
        foreach (var url in Fallbacks) if (candidates.All(c => c.Url != url)) candidates.Add((url, null));
        foreach (var (url, key) in candidates)
        {
            var origin = new Uri(url).GetLeftPart(UriPartial.Authority);
            using (var tools = await TryAsync(origin + "/mcp", key, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}"""))
                if (tools is { StatusCode: HttpStatusCode.OK } && (await tools.Content.ReadAsStringAsync()).Contains("\"crear_imagen\"", StringComparison.Ordinal)) return new(Kind.LlamaDesk, origin + "/mcp");
            // Una petición vacía no genera nada: 400 o 422 significan que la ruta existe y valida sus datos.
            if (url.Contains("/v1", StringComparison.Ordinal))
                using (var images = await TryAsync(url + "/images/generations", key, "{}"))
                    if (images?.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity) return new(Kind.OpenAi, url + "/images/generations");
            using (var options = await TryAsync(origin + "/sdapi/v1/options", key, null))
                if (options is { StatusCode: HttpStatusCode.OK } && options.Content.Headers.ContentType?.MediaType == "application/json"
                    && (await options.Content.ReadAsStringAsync()).Contains("sd_model_checkpoint", StringComparison.Ordinal)) return new(Kind.Automatic1111, origin + "/sdapi/v1/txt2img");
        }
        return null;
    }

    private static async Task<HttpResponseMessage?> TryAsync(string url, string? key, string? body)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { return await Http.SendAsync(Request(url, key, body), limit.Token); }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException) { return null; }
    }

    private static HttpRequestMessage Request(string url, string? key, string? body)
    {
        var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (!string.IsNullOrWhiteSpace(key)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Trim());
        return request;
    }

    // ------------------------------------------------------------------ Generación

    public async Task<ToolExecution> ExecuteAsync(ChatToolCall call, AppState state, Func<string, string, Task<bool>> confirm, CancellationToken cancellationToken)
    {
        if (!Usable(state)) return Fail("elige un proyecto y un modo que permita editar.");
        using var args = ToolHelpers.ParseArguments(call.Function.Arguments);
        var root = args.RootElement;
        var prompt = ToolHelpers.GetString(root, "prompt")?.Trim();
        var relative = ToolHelpers.GetString(root, "path")?.Trim();
        if (string.IsNullOrEmpty(prompt) || prompt.Length > 4_000) return Fail("prompt debe tener entre 1 y 4.000 caracteres.");
        if (string.IsNullOrEmpty(relative) || Path.GetExtension(relative).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".webp")) return Fail("path debe terminar en .png, .jpg o .webp.");
        string target;
        try { target = ToolHelpers.Resolve(state.WorkspacePath, relative); }
        catch (InvalidOperationException error) { return Fail(error.Message); }
        if (ToolHelpers.IsSecretPath(state.WorkspacePath, target)) return Fail("la ruta está protegida.");
        var replace = ToolHelpers.GetBool(root, "replace");
        if (File.Exists(target) && !replace) return Fail("ya existe una imagen en esa ruta; usa otro nombre o replace.");
        if (await Detect(state).Result is not { } backend) return Fail("ningún servidor de este equipo genera imágenes ahora. En LlamaDesk se activa en Configuración → Imágenes.");
        if (state.PermissionMode == "assisted" && !await confirm("Generar imagen", $"{relative}\n{prompt}")) return "El usuario rechazó generar la imagen.";

        // Múltiplos de 64: lo que aceptan los modelos de difusión.
        int Side(string name) => Math.Clamp((ToolHelpers.GetInt(root, name) ?? 1024) / 64 * 64, 256, 2048);
        var (width, height) = (Side("width"), Side("height"));
        var negative = ToolHelpers.GetString(root, "negative");
        object body = backend.Kind switch
        {
            Kind.LlamaDesk => new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = "crear_imagen", arguments = Arguments(prompt, width, height, negative) } },
            Kind.OpenAi => new { prompt, n = 1, size = $"{width}x{height}", response_format = "b64_json" },
            _ => new { prompt, negative_prompt = negative ?? string.Empty, width, height }
        };
        var sameServer = Uri.TryCreate(state.BaseUrl, UriKind.Absolute, out var provider) && provider.IsLoopback && provider.Port == new Uri(backend.Url).Port;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(30));
        try
        {
            using var response = await Http.SendAsync(Request(backend.Url, sameServer ? state.ApiKey : null, JsonSerializer.Serialize(body)), limit.Token);
            var text = await response.Content.ReadAsStringAsync(limit.Token);
            if (!response.IsSuccessStatusCode) return Fail($"el generador respondió HTTP {(int)response.StatusCode}: {ToolHelpers.Limit(text, 500)}");
            var (data, problem) = Extract(backend.Kind, text);
            if (data is null) return Fail(problem ?? "el generador no devolvió ninguna imagen.");
            var bytes = Convert.FromBase64String(data);
            if (Format(bytes) is not { } extension) return Fail("el generador devolvió un formato de imagen desconocido.");
            // La extensión debe corresponder al contenido real.
            if (!extension.Equals(Path.GetExtension(target).Replace(".jpeg", ".jpg", StringComparison.OrdinalIgnoreCase), StringComparison.OrdinalIgnoreCase))
            {
                target = Path.ChangeExtension(target, extension);
                relative = Path.ChangeExtension(relative, extension);
                if (File.Exists(target) && !replace) return Fail($"el generador devolvió {extension} y {relative} ya existe; usa otro nombre.");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllBytesAsync(target, bytes, cancellationToken);
            return new($"Imagen guardada en {relative.Replace('\\', '/')} ({bytes.Length / 1024:N0} KB, {width}×{height} pedidos). Compruébala antes de usarla.", Summary: $"Imagen creada: {relative}", Images: [target]);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return Fail("la generación superó 30 minutos."); }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or FormatException or UnauthorizedAccessException) { return Fail(error.Message); }
    }

    private static Dictionary<string, object> Arguments(string prompt, int width, int height, string? negative)
    {
        var arguments = new Dictionary<string, object> { ["prompt"] = prompt, ["ancho"] = width, ["alto"] = height };
        if (!string.IsNullOrWhiteSpace(negative)) arguments["negativo"] = negative;
        return arguments;
    }

    /// <summary>Imagen en base64 de la respuesta, o el motivo por el que no hay.</summary>
    internal static (string? Data, string? Problem) Extract(Kind kind, string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (kind == Kind.Automatic1111)
            return (root.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array && images.GetArrayLength() > 0 ? images[0].GetString()?.Split(',')[^1] : null, null);
        if (kind == Kind.OpenAi)
            return (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0 && data[0].TryGetProperty("b64_json", out var encoded) ? encoded.GetString() : null, null);
        if (root.TryGetProperty("error", out var error)) return (null, error.TryGetProperty("message", out var message) ? message.GetString() : error.GetRawText());
        string? image = null, note = null;
        if (root.TryGetProperty("result", out var result) && result.TryGetProperty("content", out var content))
            foreach (var part in content.EnumerateArray())
            {
                if (part.TryGetProperty("data", out var bytes)) image = bytes.GetString();
                else if (part.TryGetProperty("text", out var words)) note = words.GetString();
            }
        return (image, note);
    }

    private static string? Format(byte[] bytes) =>
        bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47]) ? ".png"
        : bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? ".jpg"
        : bytes.Length > 12 && bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8) ? ".webp" : null;
}
