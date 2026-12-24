using System.Net.Http.Json;
using System.Text.Json;

namespace NexoraAI.Services;

/// <summary>
/// Google Cloud Text-to-Speech (voces Chirp 3 HD, Neural2, WaveNet…). Necesita una clave de API de Google Cloud con la
/// «Cloud Text-to-Speech API» activada (las claves de Google AI Studio/Gemini no sirven para este servicio).
/// La clave se guarda en el Administrador de credenciales de Windows.
/// </summary>
public static class GoogleCloudSpeech
{
    public const string DefaultVoice = "es-US-Chirp3-HD-Aoede";
    private const string Endpoint = "https://texttospeech.googleapis.com/v1";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(45) };

    public static string CredentialTarget => CredentialStore.TargetFor("google-cloud-tts", Endpoint);
    public static string ReadKey() => CredentialStore.Read(CredentialTarget);
    public static void SaveKey(string key) => CredentialStore.Save(CredentialTarget, key.Trim());

    /// <summary>Voces en español conocidas, para elegir antes de cargar la lista completa con la clave.</summary>
    public static IReadOnlyList<Voice> KnownSpanishVoices { get; } =
    [
        .. new[] { ("Aoede", "FEMALE"), ("Kore", "FEMALE"), ("Leda", "FEMALE"), ("Zephyr", "FEMALE"), ("Puck", "MALE"), ("Charon", "MALE"), ("Fenrir", "MALE"), ("Orus", "MALE") }
            .Select(v => new Voice($"es-US-Chirp3-HD-{v.Item1}", "es-US", v.Item2)),
        .. new[] { ("Aoede", "FEMALE"), ("Kore", "FEMALE"), ("Puck", "MALE"), ("Charon", "MALE") }
            .Select(v => new Voice($"es-ES-Chirp3-HD-{v.Item1}", "es-ES", v.Item2)),
        new Voice("es-US-Neural2-A", "es-US", "FEMALE"), new Voice("es-US-Neural2-B", "es-US", "MALE"), new Voice("es-US-Neural2-C", "es-US", "MALE"),
        new Voice("es-ES-Neural2-A", "es-ES", "FEMALE"), new Voice("es-ES-Neural2-F", "es-ES", "MALE"),
        new Voice("es-US-Wavenet-A", "es-US", "FEMALE"), new Voice("es-US-Wavenet-B", "es-US", "MALE")
    ];

    public sealed record Voice(string Name, string Language, string Gender)
    {
        /// <summary>Tipo legible: Chirp 3 HD (la más natural), Neural2, WaveNet, Studio, Standard…</summary>
        public string Kind => Name.Contains("Chirp3", StringComparison.OrdinalIgnoreCase) ? "Chirp 3 HD"
            : Name.Contains("Chirp", StringComparison.OrdinalIgnoreCase) ? "Chirp HD"
            : Name.Contains("Neural2") ? "Neural2" : Name.Contains("Wavenet") ? "WaveNet" : Name.Contains("Studio") ? "Studio"
            : Name.Contains("Polyglot") ? "Polyglot" : "Estándar";
        public override string ToString() => $"{Name} · {Kind} · {(Gender == "FEMALE" ? "femenina" : Gender == "MALE" ? "masculina" : "neutra")}";
    }

    /// <summary>Voces en español disponibles, de la más natural (Chirp 3 HD) a la más básica.</summary>
    public static async Task<IReadOnlyList<Voice>> ListSpanishVoicesAsync(string key, CancellationToken token = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint + "/voices?languageCode=es");
        request.Headers.Add("x-goog-api-key", key.Trim());
        using var response = await Http.SendAsync(request, token);
        var json = await response.Content.ReadAsStringAsync(token);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException(Explain((int)response.StatusCode, json), null, response.StatusCode);
        using var document = JsonDocument.Parse(json);
        var rank = new[] { "Chirp 3 HD", "Chirp HD", "Studio", "Neural2", "WaveNet", "Polyglot", "Estándar" };
        return document.RootElement.GetProperty("voices").EnumerateArray()
            .Select(v => new Voice(v.GetProperty("name").GetString() ?? string.Empty,
                v.GetProperty("languageCodes")[0].GetString() ?? "es-US",
                v.TryGetProperty("ssmlGender", out var g) ? g.GetString() ?? string.Empty : string.Empty))
            .Where(v => v.Language.StartsWith("es", StringComparison.OrdinalIgnoreCase))
            .OrderBy(v => Array.IndexOf(rank, v.Kind)).ThenBy(v => v.Language).ThenBy(v => v.Name)
            .ToList();
    }

    /// <summary>WAV (LINEAR16, 24 kHz) con la voz indicada.</summary>
    public static async Task<byte[]> SynthesizeAsync(string text, string key, string voice, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("Falta la clave de Google Cloud Text-to-Speech (⚙ Configuración → Apariencia → Narrador).");
        var language = string.Join('-', voice.Split('-').Take(2));
        var body = new
        {
            input = new { text },
            voice = new { languageCode = language, name = voice },
            audioConfig = new { audioEncoding = "LINEAR16", sampleRateHertz = 24000 }
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint + "/text:synthesize") { Content = JsonContent.Create(body) };
        request.Headers.Add("x-goog-api-key", key.Trim());
        using var response = await Http.SendAsync(request, token);
        var json = await response.Content.ReadAsStringAsync(token);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException(Explain((int)response.StatusCode, json), null, response.StatusCode);
        using var document = JsonDocument.Parse(json);
        // LINEAR16 llega ya con cabecera WAV.
        return Convert.FromBase64String(document.RootElement.GetProperty("audioContent").GetString() ?? string.Empty);
    }

    private static string Explain(int status, string json)
    {
        var message = json;
        try
        {
            using var document = JsonDocument.Parse(json);
            message = document.RootElement.GetProperty("error").GetProperty("message").GetString() ?? json;
        }
        catch (Exception) { }
        if (message.Contains("API keys are not supported", StringComparison.OrdinalIgnoreCase))
            return "Esa clave no sirve para Google Cloud Text-to-Speech (las claves de Gemini/AI Studio no valen). Crea una clave de API en console.cloud.google.com con la «Cloud Text-to-Speech API» activada.";
        if (status == 403 && message.Contains("has not been used", StringComparison.OrdinalIgnoreCase) || message.Contains("disabled", StringComparison.OrdinalIgnoreCase))
            return "La «Cloud Text-to-Speech API» no está activada en tu proyecto de Google Cloud. Actívala en console.cloud.google.com (requiere facturación; tiene cuota gratuita mensual).";
        if (status == 403 && message.Contains("billing", StringComparison.OrdinalIgnoreCase))
            return "Google Cloud pide activar la facturación del proyecto para usar Text-to-Speech (incluye una cuota gratuita mensual).";
        return $"Google Cloud TTS respondió HTTP {status}: {(message.Length > 220 ? message[..220] + "…" : message)}";
    }
}
