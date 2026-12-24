using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace NexoraAI.Services;

internal sealed record ModelProvider(string Id, string Name, string BaseUrl, bool IsLocal = false, bool RequiresKey = true)
{
    public override string ToString() => Name;
}

internal static class ModelProviders
{
    public static IReadOnlyList<ModelProvider> All { get; } =
    [
        new("lmstudio", "LM Studio", "http://localhost:1234/v1", true, false),
        new("ollama", "Ollama", "http://localhost:11434/v1", true, false),
        // FreeLLMAPI de escritorio escucha en 31415; versiones/servidores anteriores usaban 3001.
        new("freellmapi", "FreeLLMAPI", DiscoverLocal(["http://127.0.0.1:31415/v1", "http://localhost:3001/v1"]), true),
        new("openai", "GPT (OpenAI)", "https://api.openai.com/v1"),
        new("claude", "Claude", "https://api.anthropic.com/v1"),
        new("gemini", "Gemini", "https://generativelanguage.googleapis.com/v1beta/openai"),
        new("groq", "Groq", "https://api.groq.com/openai/v1"),
        new("deepseek", "DeepSeek", "https://api.deepseek.com"),
        new("mistral", "Mistral", "https://api.mistral.ai/v1"),
        new("openrouter", "OpenRouter", "https://openrouter.ai/api/v1"),
        new("opencode", "OpenCode Zen", "https://opencode.ai/zen/v1")
    ];

    public static ModelProvider Current(AppState state) =>
        All.FirstOrDefault(provider => provider.Id == state.ProviderId)
        ?? All.FirstOrDefault(provider => provider.BaseUrl.Equals(state.BaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
        ?? new ModelProvider("previous", state.ProviderName, state.BaseUrl,
            Uri.TryCreate(state.BaseUrl, UriKind.Absolute, out var endpoint) && endpoint.IsLoopback, false);

    /// <summary>
    /// La clave se guarda con un identificador estable: para FreeLLMAPI no depende del puerto detectado, así que la clave
    /// guardada cuando la URL era localhost:3001 sigue sirviendo con 31415.
    /// </summary>
    public static string CredentialTarget(ModelProvider provider) => provider.Id == "freellmapi"
        ? CredentialStore.TargetFor(provider.Id, "http://localhost:3001/v1")
        : CredentialStore.TargetFor(provider.Id, provider.BaseUrl);

    /// <summary>Primera URL local cuyo puerto responde (sondeo TCP rápido); si ninguna, la primera.</summary>
    private static string DiscoverLocal(string[] candidates)
    {
        foreach (var candidate in candidates)
        {
            try
            {
                var uri = new Uri(candidate);
                using var client = new System.Net.Sockets.TcpClient();
                if (client.ConnectAsync(uri.Host, uri.Port).Wait(250) && client.Connected) return candidate;
            }
            catch { }
        }
        return candidates[0];
    }

    public static string ReadKey(ModelProvider provider, AppState state)
    {
        var stored = CredentialStore.Read(CredentialTarget(provider));
        if (stored.Length != 0 || Current(state).Id != provider.Id) return stored;
        if (state.ApiKey.Length != 0) return state.ApiKey;

        // Keep credentials from versions that used the provider label as the account ID.
        var oldUrl = state.BaseUrl.TrimEnd('/');
        if (!oldUrl.Equals(provider.BaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
            && !(provider.Id == "deepseek" && oldUrl == "https://api.deepseek.com/v1")) return string.Empty;
        return CredentialStore.Read(CredentialStore.TargetFor(state.ProviderName, state.BaseUrl));
    }
}

internal sealed class ModelCatalogClient
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(12)
    };

    public async Task<IReadOnlyList<string>> ListAsync(ModelProvider provider, string key, CancellationToken token)
    {
        try { return await ListOpenAiAsync(provider, key, token); }
        catch (Exception) when (provider.Id == "ollama" && !token.IsCancellationRequested)
        {
            // Versiones antiguas de Ollama no exponen /v1/models: usa la API nativa /api/tags.
            var root = new Uri(provider.BaseUrl).GetLeftPart(UriPartial.Authority);
            using var response = await Http.GetAsync(root + "/api/tags", token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            return json.RootElement.GetProperty("models").EnumerateArray()
                .Select(model => model.GetProperty("name").GetString())
                .Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name!)
                .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    private async Task<IReadOnlyList<string>> ListOpenAiAsync(ModelProvider provider, string key, CancellationToken token)
    {
        var endpoint = new Uri(provider.BaseUrl.TrimEnd('/') + "/models");
        if (endpoint.Scheme != "https" && (endpoint.Scheme != "http" || !endpoint.IsLoopback))
            throw new InvalidOperationException("Usa HTTPS o un servidor en localhost.");

        var names = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var page = cursor is null ? endpoint : new Uri(endpoint + "?after_id=" + Uri.EscapeDataString(cursor));
            using var request = new HttpRequestMessage(HttpMethod.Get, page);
            if (provider.Id == "claude")
            {
                request.Headers.Add("x-api-key", key);
                request.Headers.Add("anthropic-version", "2023-06-01");
            }
            else if (key.Length != 0)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            }

            using var response = await Http.SendAsync(request, token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new InvalidOperationException("El servicio rechazó la clave. Revisa que sea válida y tenga acceso a modelos.");
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"El servicio devolvió HTTP {(int)response.StatusCode} al consultar los modelos.");

            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            if (!json.RootElement.TryGetProperty("data", out var models) || models.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("El servicio no devolvió una lista de modelos compatible.");

            foreach (var model in models.EnumerateArray())
            {
                if (model.ValueKind != JsonValueKind.Object || !model.TryGetProperty("id", out var value)
                    || value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString())) continue;
                var id = value.GetString()!;
                if (provider.Id == "gemini" && id.StartsWith("models/", StringComparison.Ordinal)) id = id[7..];
                if (IsChatCandidate(id)) names.Add(id);
            }

            var next = provider.Id == "claude"
                && json.RootElement.TryGetProperty("has_more", out var more) && more.ValueKind == JsonValueKind.True
                && json.RootElement.TryGetProperty("last_id", out var last) && last.ValueKind == JsonValueKind.String
                ? last.GetString() : null;
            if (next == cursor) break;
            cursor = next;
        } while (!string.IsNullOrEmpty(cursor));

        return names.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool IsChatCandidate(string id)
    {
        // Several catalogs also list standalone embedding, speech, image and guard models.
        string[] nonChat = ["embed", "whisper", "transcribe", "moderation", "safeguard",
            "prompt-guard", "llama-guard", "realtime", "-tts", "tts-", "dall-e", "gpt-image",
            "imagen-", "veo-", "sora-", "orpheus", "-native-audio", "stable-diffusion"];
        return !nonChat.Any(fragment => id.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            && id is not ("davinci-002" or "babbage-002");
    }
}

