using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NexoraAI.Services;

/// <summary>
/// Ajusta el tamaño de cada petición a proveedores en la nube con límites de tokens por minuto (TPM),
/// como los planes gratuitos de Groq. Nunca se aplica a proveedores locales.
/// </summary>
internal static partial class ContextBudget
{
    // Estimación conservadora: ~3,2 caracteres por token en texto mixto español/código/JSON.
    private const double CharsPerToken = 3.2;
    private const int FixedOverhead = 700; // prompt del sistema + formato de mensajes
    private static readonly HttpClient LocalContextClient = new() { Timeout = TimeSpan.FromSeconds(3) };

    /// <summary>LM Studio reports the active context size, which can be much lower than the model's theoretical maximum.</summary>
    public static async Task<int?> ReadLocalContextLimitAsync(ModelProvider provider, string model,
        HttpClient? httpClient = null, CancellationToken cancellationToken = default)
    {
        if (provider.Id != "lmstudio" || !Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out var baseUri)
            || !baseUri.IsLoopback) return null;

        // En Windows, «localhost» prueba antes ::1 y tarda unos 2 s en pasar a 127.0.0.1, donde escucha LM Studio: la
        // primera consulta agotaba el tiempo y el agente empezaba con el contexto mínimo.
        var endpoint = new UriBuilder(baseUri) { Host = baseUri.Host == "localhost" ? "127.0.0.1" : baseUri.Host, Path = "/api/v0/models", Query = string.Empty, Fragment = string.Empty }.Uri;
        try
        {
            using var response = await (httpClient ?? LocalContextClient).GetAsync(endpoint,
                HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (!document.RootElement.TryGetProperty("data", out var models) || models.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var item in models.EnumerateArray())
            {
                // LM Studio appends ":N" to the id when the same model is loaded more than once.
                var itemId = item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() ?? "" : "";
                if (!string.Equals(itemId, model, StringComparison.OrdinalIgnoreCase)
                    && !itemId.StartsWith(model + ":", StringComparison.OrdinalIgnoreCase)) continue;
                if (item.TryGetProperty("loaded_context_length", out var loaded)
                    && loaded.ValueKind == JsonValueKind.Number && loaded.TryGetInt32(out var context) && context >= 1024)
                    return context;
                // A non-loaded entry (e.g. the base id while ":2" is loaded) has no context: keep looking.
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        catch (HttpRequestException) { }
        catch (JsonException) { }
        return null;
    }

    public static int Tokens(string? text) => string.IsNullOrEmpty(text) ? 0 : (int)(text.Length / CharsPerToken) + 1;

    public static int MaxOutputFor(int budget) => Math.Clamp(budget / 4, 512, 4096);

    /// <summary>Devuelve historial y herramientas recortados para caber en <paramref name="budget"/> tokens.</summary>
    public static (IReadOnlyList<ConversationMessage> History, IReadOnlyList<JsonElement> Tools) Fit(
        TaskConversation task, IReadOnlyList<JsonElement> definitions, int budget, string taskContext, string state = "")
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        lock (task.Messages)
            foreach (var call in task.Messages.Where(m => m.ToolCalls is not null).SelectMany(m => m.ToolCalls!))
                used.Add(call.Function.Name.Replace('.', '_'));

        // Las herramientas MCP que aún no se han usado en el hilo son las primeras en salir: sus esquemas pesan mucho.
        var tools = definitions.Where(d => !IsMcp(d) || used.Contains(NameOf(d))).Select(Compact).ToList();
        var maxOut = MaxOutputFor(budget);
        // La nota de estado cambia en cada ronda: se le reserva un hueco fijo para que el historial no se recorte distinto
        // cada vez, lo que obligaría al servidor a releerlo entero.
        var note = budget < 12_000 ? Tokens(state) : (Tokens(state) / 300 + 1) * 300;
        int Available() => budget - maxOut - FixedOverhead - Tokens(taskContext) - note - tools.Sum(t => Tokens(t.GetRawText()));
        // Con poco contexto (modelos locales), las herramientas de apoyo que el hilo no ha usado dejan sitio al historial.
        if (Available() < 3_500) tools = tools.Where(t => !Optional.Contains(NameOf(t)) || used.Contains(NameOf(t))).ToList();
        if (Available() < 900) tools = tools.Where(t => !IsMcp(t)).ToList();
        var historyTokens = Math.Max(400, Available());
        var maxMessageChars = Math.Clamp((int)(historyTokens * CharsPerToken * 0.6), 1_500, 16_000);
        var history = AgentEngine.RecentHistory(task, (int)(historyTokens * CharsPerToken), perMessage: maxMessageChars);
        return (history, tools);
    }

    private static readonly HashSet<string> Optional = new(StringComparer.Ordinal)
    {
        "fs_read_many", "code_outline", "code_find_symbol", "git_inspect", "view_image", "fs_manage", "web_search", "web_fetch",
        "http_request", "ask_user", "skill_load", "workspace_multi_edit", "app_install", "app_list", "system_info", "android_app", "file_download", "panel_browser", "image_generate", "lab_start", "lab_sql"
    };

    private static bool IsMcp(JsonElement definition) => NameOf(definition).StartsWith("mcp__", StringComparison.Ordinal);

    private static string NameOf(JsonElement definition) =>
        definition.GetProperty("function").GetProperty("name").GetString() ?? string.Empty;

    /// <summary>Acorta descripciones largas de la herramienta y de sus parámetros.</summary>
    private static JsonElement Compact(JsonElement definition)
    {
        var node = JsonNode.Parse(definition.GetRawText())!;
        void Shorten(JsonNode? current, int limit)
        {
            switch (current)
            {
                case JsonObject obj:
                    foreach (var (key, value) in obj.ToList())
                    {
                        if (key == "description" && value is JsonValue v && v.TryGetValue<string>(out var text) && text.Length > limit)
                            obj[key] = text[..limit] + "…";
                        else Shorten(value, 90);
                    }
                    break;
                case JsonArray array:
                    foreach (var item in array) Shorten(item, 90);
                    break;
            }
        }
        if (node["function"] is JsonObject function)
        {
            if (function["description"] is JsonValue d && d.TryGetValue<string>(out var text) && text.Length > 220)
                function["description"] = text[..220] + "…";
            Shorten(function["parameters"], 90);
        }
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }

    [GeneratedRegex(@"Limit (\d+),(?: Used (\d+),)? Requested (\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex LimitPattern();

    [GeneratedRegex(@"try again in (?:(\d+)m)?([\d.]+)s", RegexOptions.IgnoreCase)]
    private static partial Regex WaitPattern();

    /// <summary>Reconoce errores de límite de tokens por minuto (Groq, OpenAI y compatibles).</summary>
    public static bool TryParseLimit(string message, out int limit, out int requested, out int used, out TimeSpan? wait)
    {
        limit = requested = used = 0;
        wait = null;
        // Google (Gemini/Gemma): "Quota exceeded for metric: …/generate_content_free_tier_input_token_count, limit: 16000, …
        // Please retry in 34.5s". No dice cuántos tokens se pidieron: se trata como "no cabe" para que se recorte el contexto.
        var google = GoogleQuota().Match(message);
        if (google.Success && !IsDailyQuota(message))
        {
            limit = int.Parse(google.Groups["limit"].Value, CultureInfo.InvariantCulture);
            var tokens = google.Groups["metric"].Value.Contains("token", StringComparison.OrdinalIgnoreCase);
            requested = tokens ? limit + 1 : 0;   // cuota de peticiones: no se recorta, solo se espera
            used = limit;
            var retry = GoogleRetry().Match(message);
            if (retry.Success) wait = TimeSpan.FromSeconds(double.Parse(retry.Groups["s"].Value, CultureInfo.InvariantCulture));
            return limit > 0;
        }
        if (!(message.Contains("tokens per minute", StringComparison.OrdinalIgnoreCase)
              || message.Contains("TPM", StringComparison.Ordinal)
              || message.Contains("Request too large", StringComparison.OrdinalIgnoreCase))) return false;
        var match = LimitPattern().Match(message);
        if (!match.Success) return false;
        limit = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        used = match.Groups[2].Success ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
        requested = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
        var w = WaitPattern().Match(message);
        if (w.Success)
        {
            var minutes = w.Groups[1].Success ? int.Parse(w.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            var seconds = double.Parse(w.Groups[2].Value, CultureInfo.InvariantCulture);
            wait = TimeSpan.FromSeconds(minutes * 60 + seconds);
        }
        return limit > 0;
    }

    private static bool IsDailyQuota(string message) =>
        message.Contains("PerDay", StringComparison.OrdinalIgnoreCase) || message.Contains("per day", StringComparison.OrdinalIgnoreCase)
        || message.Contains("_per_day", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"metric:\s*(?<metric>[\w./\-]+),\s*limit:\s*(?<limit>\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex GoogleQuota();

    [GeneratedRegex(@"(?:retry in\s*|""retryDelay"":\s*"")(?<s>\d+(?:\.\d+)?)s", RegexOptions.IgnoreCase)]
    private static partial Regex GoogleRetry();

    public static string Friendly(string providerName, string message)
    {
        if (message.Contains(" 429 ", StringComparison.Ordinal) && IsDailyQuota(message))
            return $"Se agotó la cuota DIARIA de tu plan en {providerName} para este modelo; esperar unos minutos no lo resolverá. " +
                   "Elige otro modelo (cada modelo tiene su propia cuota), usa un proveedor local (Ollama, LM Studio) o amplía tu plan.\n\nDetalle: " + message;
        if (TryParseLimit(message, out var limit, out var requested, out _, out _))
            return requested == 0
                ? $"{providerName} limita este modelo a {limit:N0} peticiones por minuto en tu plan y siguió rechazando tras esperar. Espera un minuto y continúa o elige otro modelo.\n\nDetalle: " + message
                : requested > limit + 1
                ?$"{providerName} limita tu plan a {limit:N0} tokens por minuto y la petición necesitaba {requested:N0}, incluso con el contexto recortado. " +
                  "Prueba con un hilo nuevo, desactiva los servidores MCP que no uses o elige un modelo con un límite mayor."
                : $"{providerName} limita este modelo a {limit:N0} por minuto en tu plan y la petición no cupo ni recortando el contexto. " +
                  "Espera un minuto y continúa, abre un hilo nuevo (menos historial) o elige un modelo con más cuota.\n\nDetalle: " + message;
        // Saturación temporal del modelo en la nube (Gemini: "high demand", Anthropic: "overloaded").
        if (message.Contains(" 503 ", StringComparison.Ordinal) || message.Contains(" 529 ", StringComparison.Ordinal)
            || message.Contains("high demand", StringComparison.OrdinalIgnoreCase) || message.Contains("overloaded", StringComparison.OrdinalIgnoreCase))
            return $"El modelo de {providerName} está saturado ahora mismo (el servidor del proveedor rechaza peticiones por exceso de demanda; no es un fallo de tu configuración). " +
                   "Nexora reintentó varias veces. Elige otro modelo del mismo proveedor en la lista de modelos (por ejemplo una variante «lite» o una versión anterior) o vuelve a intentarlo en unos minutos.\n\nDetalle: " + message;
        if (message.Contains(" 404 ", StringComparison.Ordinal) && (message.Contains("no longer available", StringComparison.OrdinalIgnoreCase)
            || message.Contains("not found", StringComparison.OrdinalIgnoreCase) || message.Contains("does not exist", StringComparison.OrdinalIgnoreCase)))
            return $"{providerName} ya no ofrece el modelo elegido (está retirado o no existe para tu cuenta). Elige otro en la lista de modelos.\n\nDetalle: " + message;
        if (message.Contains(" 401 ", StringComparison.Ordinal) || message.Contains(" 403 ", StringComparison.Ordinal))
            return $"{providerName} rechazó la clave API (401/403). Revísala en ⚙ Configuración → Proveedor y API.\n\nDetalle: " + message;
        return message;
    }
}
