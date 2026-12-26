using System.Text;
using System.Text.RegularExpressions;
using NexoraAI.Services;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.SpeechSynthesis;
using Windows.Storage.Streams;

namespace NexoraAI.Views;

/// <summary>
/// Lee en voz alta los mensajes del agente con la voz local gratuita, una en línea (Gemini, Azure o Google Cloud) o las de Windows, que no
/// necesitan Internet y sirven de respaldo. Una voz en línea que falla descansa un rato: no se reintenta en cada frase. Los textos largos se trocean por frases y la parte siguiente se
/// prepara mientras suena la actual, para que no haya pausas. Solo suena una lectura a la vez; las demás esperan en cola.
/// </summary>
internal static partial class SpeechReader
{
    private const int ChunkChars = 700;
    private static readonly MediaPlayer Player = new();
    private static readonly LinkedList<(object Owner, string Text)> Pending = new();
    private static readonly Dictionary<string, Task<byte[]>> Prepared = new();
    private static object? _owner;
    private static int _generation;
    private static readonly OnlineVoiceRest Rest = new();

    /// <summary>Configuración del narrador: motor ("auto", "local", "gemini", "azure", "google" o "windows"), claves y voces.</summary>
    public sealed record VoiceSettings(string Engine, string GeminiKey, string GeminiVoice, string GoogleKey, string GoogleVoice,
        string AzureKey = "", string AzureRegion = "", string AzureVoice = AzureSpeech.DefaultVoice, string WindowsVoice = "", string LocalVoice = "mujer");

    public static Func<VoiceSettings>? Settings { get; set; }

    /// <summary>Mientras se dicta no se lee nada solo: el micrófono recogería la voz del narrador.</summary>
    public static bool Muted { get; set; }

    /// <summary>Elemento que está sonando (o null); notifica cada cambio para actualizar los botones.</summary>
    public static event Action<object?>? Changed;
    /// <summary>Aviso para el usuario (p. ej. Gemini sin cuota → se usa la voz de Windows).</summary>
    public static event Action<string>? Warning;

    static SpeechReader()
    {
        Player.MediaEnded += (_, _) => _ = PlayNextAsync();
        Player.MediaFailed += (_, _) => _ = PlayNextAsync();
    }

    /// <summary>Voces en español instaladas en Windows: primero las latinas (Raúl, Sabina…) y luego las de España.</summary>
    public static IReadOnlyList<(string Name, string Description)> WindowsVoices()
    {
        try
        {
            return SpeechSynthesizer.AllVoices.Where(v => v.Language.StartsWith("es", StringComparison.OrdinalIgnoreCase))
                .OrderBy(v => v.Language.Equals("es-ES", StringComparison.OrdinalIgnoreCase)).ThenBy(v => v.Gender == VoiceGender.Female)
                .Select(v => (v.DisplayName, $"{v.DisplayName.Replace("Microsoft ", string.Empty)} · {Country(v.Language)} · {(v.Gender == VoiceGender.Female ? "femenina" : "masculina")}")).ToList();
        }
        catch { return []; }
    }

    private static string Country(string language)
    {
        try { return new System.Globalization.RegionInfo(language).DisplayName; } catch (ArgumentException) { return language; }
    }

    /// <summary>Vuelve a probar las voces en línea (al guardar otra clave o voz).</summary>
    public static void RetryOnlineVoices() => Rest.Clear();

    public static bool IsSpeaking(object owner) => ReferenceEquals(_owner, owner);

    /// <summary>Lee el texto (o lo detiene si ese mismo elemento ya estaba sonando). Vacía la cola.</summary>
    public static async Task ToggleAsync(object owner, string markdown)
    {
        if (IsSpeaking(owner)) { Stop(); return; }
        Stop();
        Schedule(owner, markdown, atFront: true);
        await PlayNextAsync();
    }

    /// <summary>Lectura automática: si no suena nada empieza ya; si no, queda en cola y suena a continuación.</summary>
    public static void Enqueue(object owner, string markdown)
    {
        if (Muted) return;
        bool idle;
        lock (Pending)
        {
            Schedule(owner, markdown, atFront: false);
            idle = _owner is null;
            if (idle) _owner = owner;   // reserva: un segundo mensaje inmediato espera en la cola
        }
        if (idle) _ = PlayNextAsync();
    }

    /// <summary>Lee una frase de prueba con el motor y la voz indicados (botón «Probar voz»).</summary>
    public static async Task PreviewAsync(VoiceSettings settings)
    {
        Stop();
        var owner = new object();
        var text = "Hola, soy Nexora. Así sonará el narrador cuando lea las respuestas del agente.";
        SetOwner(owner);
        try
        {
            Rest.Clear();
            var audio = settings.Engine is "windows" or "auto" ? await AudioForAsync(text, settings) : await OnlineAsync(settings.Engine, settings, text);
            if (!ReferenceEquals(_owner, owner)) return;
            await PlayBytesAsync(audio);
        }
        catch
        {
            // Sin liberar el turno, la lectura automática creería que algo sigue sonando y no volvería a hablar.
            if (ReferenceEquals(_owner, owner)) SetOwner(null);
            throw;
        }
    }

    /// <summary>Detiene la lectura y vacía la cola.</summary>
    public static void Stop()
    {
        lock (Pending) { Pending.Clear(); Prepared.Clear(); }
        _generation++;
        try { Player.Pause(); Player.Source = null; } catch { }
        SetOwner(null);
    }

    private static void Schedule(object owner, string markdown, bool atFront)
    {
        // La voz local de hombre tarda más: con partes cortas empieza antes y la siguiente llega a tiempo.
        var shortParts = Settings?.Invoke() is { Engine: "auto" or "local", LocalVoice: "hombre" } settings && LocalSpeech.IsInstalled(LocalSpeech.Find(settings.LocalVoice));
        var chunks = shortParts ? Chunk(ToSpeech(markdown), 110, 180) : Chunk(ToSpeech(markdown));
        if (chunks.Count == 0) return;
        lock (Pending)
        {
            if (atFront) for (var i = chunks.Count - 1; i >= 0; i--) Pending.AddFirst((owner, chunks[i]));
            else foreach (var chunk in chunks) Pending.AddLast((owner, chunk));
        }
    }

    private static async Task PlayNextAsync()
    {
        (object Owner, string Text) next;
        lock (Pending)
        {
            if (Pending.Count == 0) { SetOwner(null); return; }
            next = Pending.First!.Value;
            Pending.RemoveFirst();
        }
        var generation = _generation;
        SetOwner(next.Owner);
        try
        {
            var audio = await AudioForAsync(next.Text);
            PrepareAhead();
            if (generation != _generation) return;   // se pulsó detener mientras se generaba
            await PlayBytesAsync(audio);
        }
        catch { if (generation == _generation) await PlayNextAsync(); }
    }

    /// <summary>Mientras suena una parte se genera la siguiente, para que no haya pausas.</summary>
    private static void PrepareAhead()
    {
        if (Settings?.Invoke() is not { } settings) return;
        lock (Pending)
        {
            if (Pending.First is not { } node) return;
            var text = node.Value.Text;
            if (!Prepared.ContainsKey(text)) Prepared[text] = AudioForAsync(text, settings);
        }
    }

    private static Task<byte[]> AudioForAsync(string text)
    {
        lock (Pending)
            if (Prepared.Remove(text, out var ready)) return ready;
        return AudioForAsync(text, Settings?.Invoke() ?? new VoiceSettings("windows", string.Empty, "Kore", string.Empty, GoogleCloudSpeech.DefaultVoice));
    }

    /// <summary>Voz elegida o, si falla, la de Windows. Automático: local → Gemini → Azure → Google Cloud → Windows, saltando las que no están descargadas o no tienen clave.</summary>
    private static async Task<byte[]> AudioForAsync(string text, VoiceSettings settings)
    {
        string[] engines = settings.Engine switch
        {
            "auto" => [.. LocalSpeech.IsInstalled(LocalSpeech.Find(settings.LocalVoice)) ? new[] { "local" } : [], .. settings.GeminiKey.Length > 0 ? new[] { "gemini" } : [],
                .. settings.AzureKey.Length > 0 ? new[] { "azure" } : [], .. settings.GoogleKey.Length > 0 ? new[] { "google" } : []],
            "local" or "azure" or "google" or "gemini" => [settings.Engine],
            _ => []
        };
        foreach (var engine in engines)
        {
            if (Rest.IsResting(engine)) continue;
            try { return await OnlineAsync(engine, settings, text); }
            catch (Exception error)
            {
                Rest.Failed(engine, error);
                Warning?.Invoke($"La voz de {EngineName(engine)} no está disponible ahora ({Short(error.Message)}). Sigo leyendo con {(engine != engines[^1] ? "otra voz" : "la voz de Windows")}.");
            }
        }
        return await WindowsAudioAsync(text, settings.WindowsVoice);
    }

    private static string EngineName(string engine) => engine switch { "local" => "tu PC", "azure" => "Microsoft Azure", "google" => "Google Cloud", _ => "Gemini" };

    private static async Task<byte[]> OnlineAsync(string engine, VoiceSettings settings, string text)
    {
        // Una voz en línea muda 20 s equivale a un fallo; la local puede ir lenta si el modelo ocupa el equipo.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(engine == "local" ? 60 : 20));
        try
        {
            return await (engine switch
            {
                "local" => LocalSpeech.SynthesizeAsync(text, settings.LocalVoice, limit.Token),
                "azure" => AzureSpeech.SynthesizeAsync(text, settings.AzureKey, settings.AzureRegion, settings.AzureVoice, token: limit.Token),
                "google" => GoogleCloudSpeech.SynthesizeAsync(text, settings.GoogleKey, settings.GoogleVoice, limit.Token),
                _ => GeminiSpeech.SynthesizeAsync(text, settings.GeminiKey, settings.GeminiVoice, limit.Token)
            });
        }
        catch (OperationCanceledException) { throw new TimeoutException("tardó demasiado en responder"); }
    }

    internal static async Task<byte[]> WindowsAudioAsync(string text, string voiceName)
    {
        // Uno por frase: la siguiente se prepara a la vez y el sintetizador no admite dos lecturas simultáneas.
        using var synthesizer = new SpeechSynthesizer();
        var name = WindowsVoices() is { Count: > 0 } voices ? voices.FirstOrDefault(v => v.Name == voiceName).Name ?? voices[0].Name : null;
        if (name is not null) synthesizer.Voice = SpeechSynthesizer.AllVoices.First(v => v.DisplayName == name);
        using var stream = await synthesizer.SynthesizeTextToStreamAsync(text);
        var bytes = new byte[stream.Size];
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)stream.Size);
        reader.ReadBytes(bytes);
        return bytes;
    }

    private static async Task PlayBytesAsync(byte[] audio)
    {
        var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(audio);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        Player.Source = MediaSource.CreateFromStream(stream, "audio/wav");
        Player.Play();
    }

    private static void SetOwner(object? owner)
    {
        _owner = owner;
        Changed?.Invoke(owner);
    }

    private static string Short(string message) => message.Length > 90 ? message[..90] + "…" : message;

    /// <summary>Trozos de hasta ~700 caracteres cortando en finales de frase (la primera parte suena antes).</summary>
    internal static List<string> Chunk(string text, int first = 260, int next = ChunkChars)
    {
        var chunks = new List<string>();
        if (text.Length == 0) return chunks;
        var current = new StringBuilder();
        foreach (Match sentence in Sentence().Matches(text))
        {
            var part = sentence.Value.Trim();
            if (part.Length == 0) continue;
            // La primera parte se mantiene corta para que empiece a sonar enseguida.
            var limit = chunks.Count == 0 ? first : next;
            if (current.Length > 0 && current.Length + part.Length + 1 > limit) { chunks.Add(current.ToString()); current.Clear(); }
            if (current.Length > 0) current.Append(' ');
            current.Append(part);
        }
        if (current.Length > 0) chunks.Add(current.ToString());
        return chunks;
    }

    /// <summary>Quita el formato Markdown para que no se pronuncien asteriscos, almohadillas ni código.</summary>
    internal static string ToSpeech(string markdown)
    {
        var text = CodeBlock().Replace(markdown, " (bloque de código) ");
        text = InlineCode().Replace(text, "$1");
        text = Link().Replace(text, "$1");
        text = Heading().Replace(text, string.Empty);
        text = Bullet().Replace(text, string.Empty);
        text = text.Replace("**", string.Empty).Replace("__", string.Empty).Replace("*", string.Empty).Replace("#", string.Empty)
            .Replace("|", " ").Replace("---", " ").Replace(">", " ");
        text = Spaces().Replace(text, " ");
        return text.Trim();
    }

    [GeneratedRegex(@"[^.!?…\n]+(?:[.!?…]+|\n|$)")] private static partial Regex Sentence();
    [GeneratedRegex(@"```[\s\S]*?(```|$)")] private static partial Regex CodeBlock();
    [GeneratedRegex(@"`([^`]*)`")] private static partial Regex InlineCode();
    [GeneratedRegex(@"\[([^\]]+)\]\([^)]+\)")] private static partial Regex Link();
    [GeneratedRegex(@"(?m)^\s{0,3}#{1,6}\s*")] private static partial Regex Heading();
    [GeneratedRegex(@"(?m)^\s*(?:[-*+]|\d+\.)\s+")] private static partial Regex Bullet();
    [GeneratedRegex(@"[ \t]{2,}")] private static partial Regex Spaces();
}
