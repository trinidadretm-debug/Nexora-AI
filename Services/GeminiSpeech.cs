using System.Net.Http.Json;
using System.Text.Json;

namespace NexoraAI.Services;

/// <summary>
/// Voz neuronal de Gemini (modelos *-tts de la API de Google) con la clave de Gemini del usuario.
/// Devuelve un WAV listo para reproducir. Si el modelo preferido no está disponible, prueba los siguientes.
/// </summary>
public static class GeminiSpeech
{
    /// <summary>Voces predefinidas de Gemini (nombre → carácter), útiles para el selector.</summary>
    public static readonly (string Name, string Description)[] Voices =
    [
        ("Kore", "firme, clara"), ("Aoede", "fresca, natural"), ("Leda", "juvenil"), ("Zephyr", "luminosa"),
        ("Puck", "animada"), ("Charon", "informativa, grave"), ("Fenrir", "enérgica"), ("Orus", "firme, grave"),
        ("Sulafat", "cálida"), ("Achird", "amable"), ("Sadaltager", "experta"), ("Gacrux", "madura")
    ];

    private static readonly string[] Models = ["gemini-3.8-flash-lite-tts", "gemini-3.8-flash-tts", "gemini-2.5-flash-preview-tts"];
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(45) };
    private static string? _workingModel;

    public static async Task<byte[]> SynthesizeAsync(string text, string apiKey, string voice, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) throw new InvalidOperationException("Falta la clave de Gemini (⚙ Configuración → Proveedor y API).");
        Exception? last = null;
        foreach (var model in _workingModel is null ? Models : Models.OrderByDescending(m => m == _workingModel).ToArray())
        {
            try
            {
                var audio = await CallAsync(model, text, apiKey, voice, token);
                _workingModel = model;
                return audio;
            }
            catch (HttpRequestException error) when (error.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.ServiceUnavailable
                                                      or System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.TooManyRequests)
            {
                // Modelo retirado, saturado o sin cuota (cada modelo de voz tiene su propia cuota): probar el siguiente.
                last = error;
                if (_workingModel == model) _workingModel = null;
            }
        }
        throw last ?? new InvalidOperationException("Ningún modelo de voz de Gemini respondió.");
    }

    private static async Task<byte[]> CallAsync(string model, string text, string apiKey, string voice, CancellationToken token)
    {
        var body = new
        {
            contents = new[] { new { parts = new[] { new { text } } } },
            generationConfig = new
            {
                responseModalities = new[] { "AUDIO" },
                speechConfig = new { voiceConfig = new { prebuiltVoiceConfig = new { voiceName = voice } } }
            }
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent")
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Add("x-goog-api-key", apiKey.Trim());
        using var response = await Http.SendAsync(request, token);
        var json = await response.Content.ReadAsStringAsync(token);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Voz de Gemini: HTTP {(int)response.StatusCode} con {model}. {Summarize(json)}", null, response.StatusCode);

        using var document = JsonDocument.Parse(json);
        var data = document.RootElement.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")
            .EnumerateArray().First(part => part.TryGetProperty("inlineData", out _)).GetProperty("inlineData");
        var bytes = Convert.FromBase64String(data.GetProperty("data").GetString() ?? string.Empty);
        var mime = data.TryGetProperty("mimeType", out var m) ? m.GetString() ?? string.Empty : string.Empty;
        if (mime.Contains("wav", StringComparison.OrdinalIgnoreCase) || (bytes.Length > 4 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F'))
            return bytes;
        // PCM de 16 bits ("audio/L16;codec=pcm;rate=24000"): se envuelve en una cabecera WAV.
        var rate = 24000;
        var rateIndex = mime.IndexOf("rate=", StringComparison.OrdinalIgnoreCase);
        if (rateIndex >= 0 && int.TryParse(new string(mime[(rateIndex + 5)..].TakeWhile(char.IsDigit).ToArray()), out var parsed)) rate = parsed;
        return Wav(bytes, rate);
    }

    private static byte[] Wav(byte[] pcm, int rate)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8.ToArray()); writer.Write(36 + pcm.Length); writer.Write("WAVEfmt "u8.ToArray());
        writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(rate); writer.Write(rate * 2);
        writer.Write((short)2); writer.Write((short)16); writer.Write("data"u8.ToArray()); writer.Write(pcm.Length); writer.Write(pcm);
        writer.Flush();
        return stream.ToArray();
    }

    private static string Summarize(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.TryGetProperty("error", out var error) && error.TryGetProperty("message", out var message))
            {
                var text = message.GetString() ?? string.Empty;
                return text.Length > 220 ? text[..220] + "…" : text;
            }
        }
        catch (JsonException) { }
        return json.Length > 220 ? json[..220] + "…" : json;
    }
}
