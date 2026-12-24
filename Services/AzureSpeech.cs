using System.Net;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;

namespace NexoraAI.Services;

/// <summary>
/// Voces neuronales de Microsoft (Jorge, Dalia…) con el servicio oficial Azure AI Speech. Necesita la clave y la región de un
/// recurso «Speech» de Azure, que tiene un plan gratuito mensual. La clave se guarda en el Administrador de credenciales.
/// </summary>
public static partial class AzureSpeech
{
    public const string DefaultVoice = "es-MX-JorgeNeural";
    public const string DefaultRegion = "eastus";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    public static readonly (string Name, string Description)[] Voices =
    [
        ("es-MX-JorgeNeural", "Jorge · México · masculina"), ("es-MX-DaliaNeural", "Dalia · México · femenina"),
        ("es-US-AlonsoNeural", "Alonso · Estados Unidos · masculina"), ("es-US-PalomaNeural", "Paloma · Estados Unidos · femenina"),
        ("es-CO-GonzaloNeural", "Gonzalo · Colombia · masculina"), ("es-CO-SalomeNeural", "Salomé · Colombia · femenina"),
        ("es-DO-EmilioNeural", "Emilio · República Dominicana · masculina"), ("es-DO-RamonaNeural", "Ramona · República Dominicana · femenina"),
        ("es-AR-TomasNeural", "Tomás · Argentina · masculina"), ("es-AR-ElenaNeural", "Elena · Argentina · femenina")
    ];

    public static string CredentialTarget => CredentialStore.TargetFor("azure-speech", "https://tts.speech.microsoft.com");
    public static string ReadKey() => CredentialStore.Read(CredentialTarget);
    public static void SaveKey(string key) => CredentialStore.Save(CredentialTarget, key.Trim());

    /// <summary>«East US» y «eastus» son la misma región; cualquier otra cosa no debe acabar formando parte de la dirección.</summary>
    public static string NormalizeRegion(string region)
    {
        var clean = region.Replace(" ", string.Empty).Trim().ToLowerInvariant();
        return clean.Length == 0 ? DefaultRegion : RegionName().IsMatch(clean) ? clean
            : throw new InvalidOperationException("La región de Azure no es válida. Copia la que aparece junto a la clave, por ejemplo «eastus».");
    }

    internal static string Ssml(string text, string voice)
    {
        var language = string.Join('-', voice.Split('-').Take(2));
        // Los caracteres de control no son válidos en XML y harían fallar la frase entera.
        var clean = new string(text.Where(c => !char.IsControl(c) || c is '\n' or '\t').ToArray());
        return $"<speak version='1.0' xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='{language}'><voice name='{SecurityElement.Escape(voice)}'>{SecurityElement.Escape(clean)}</voice></speak>";
    }

    /// <summary>WAV de 24 kHz con la voz indicada.</summary>
    public static async Task<byte[]> SynthesizeAsync(string text, string key, string region, string voice, HttpClient? http = null, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("Falta la clave de Azure Speech (⚙ Configuración → Apariencia → Narrador).");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{NormalizeRegion(region)}.tts.speech.microsoft.com/cognitiveservices/v1")
        {
            Content = new StringContent(Ssml(text, voice), Encoding.UTF8, "application/ssml+xml")
        };
        request.Headers.Add("Ocp-Apim-Subscription-Key", key.Trim());
        request.Headers.Add("X-Microsoft-OutputFormat", "riff-24khz-16bit-mono-pcm");
        request.Headers.Add("User-Agent", "NexoraAI");
        using var response = await (http ?? Http).SendAsync(request, token);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "Azure Speech rechazó la clave: comprueba que la clave y la región son del mismo recurso",
                HttpStatusCode.TooManyRequests => "Azure Speech: se agotó la cuota por ahora",
                _ => $"Azure Speech respondió HTTP {(int)response.StatusCode}"
            }, null, response.StatusCode);
        var audio = await response.Content.ReadAsByteArrayAsync(token);
        return audio.Length > 44 ? audio : throw new InvalidDataException("Azure Speech no devolvió audio");
    }

    [GeneratedRegex("^[a-z0-9]{3,40}$")] private static partial Regex RegionName();
}
