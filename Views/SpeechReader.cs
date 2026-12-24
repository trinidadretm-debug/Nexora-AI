using System.Text;
using System.Text.RegularExpressions;
using NexoraAI.Services;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.SpeechSynthesis;
using Windows.Storage.Streams;

namespace NexoraAI.Views;

/// <summary>
/// Lee en voz alta los mensajes del agente. Motor elegible: voz neuronal de Gemini (realista, usa la clave de Gemini)
/// o la síntesis de Windows (respaldo, sin Internet). Los textos largos se trocean por frases y la parte siguiente se
/// prepara mientras suena la actual, para que no haya pausas. Solo suena una lectura a la vez; las demás esperan en cola.
/// </summary>
internal static partial class SpeechReader
{
    private const int ChunkChars = 700;
    private static readonly SpeechSynthesizer Windows = CreateWindowsSynthesizer();
    private static readonly MediaPlayer Player = new();
    private static readonly LinkedList<(object Owner, string Text)> Pending = new();
    private static readonly Dictionary<string, Task<byte[]>> Prepared = new();
    private static object? _owner;
    private static int _generation;
    private static bool _warnedFallback;

    /// <summary>Configuración del narrador: motor ("gemini", "google" o "windows"), claves y voces.</summary>
    public sealed record VoiceSettings(string Engine, string GeminiKey, string GeminiVoice, string GoogleKey, string GoogleVoice);

    public static Func<VoiceSettings>? Settings { get; set; }

    /// <summary>Elemento que está sonando (o null); notifica cada cambio para actualizar los botones.</summary>
    public static event Action<object?>? Changed;
    /// <summary>Aviso para el usuario (p. ej. Gemini sin cuota → se usa la voz de Windows).</summary>
    public static event Action<string>? Warning;

    static SpeechReader()
    {
        Player.MediaEnded += (_, _) => _ = PlayNextAsync();
        Player.MediaFailed += (_, _) => _ = PlayNextAsync();
    }

    private static SpeechSynthesizer CreateWindowsSynthesizer()
    {
        var synthesizer = new SpeechSynthesizer();
        try
        {
            var voice = SpeechSynthesizer.AllVoices.FirstOrDefault(v => v.Language.StartsWith("es", StringComparison.OrdinalIgnoreCase));
            if (voice is not null) synthesizer.Voice = voice;
        }
        catch { }
        return synthesizer;
    }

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
            var audio = await SynthesizeWithAsync(settings, text);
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
        var chunks = Chunk(ToSpeech(markdown));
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

    /// <summary>Mientras suena una parte se genera la siguiente (solo con Gemini, que tarda unos segundos).</summary>
    private static void PrepareAhead()
    {
        if (Settings?.Invoke() is not { Engine: "auto" or "gemini" or "google" } settings) return;
        lock (Pending)
        {
            if (Pending.First is not { } node) return;
            var text = node.Value.Text;
            if (!Prepared.ContainsKey(text)) Prepared[text] = SynthesizeWithAsync(settings, text);
        }
    }

    private static async Task<byte[]> AudioForAsync(string text)
    {
        var settings = Settings?.Invoke() ?? new VoiceSettings("windows", string.Empty, "Kore", string.Empty, GoogleCloudSpeech.DefaultVoice);
        if (settings.Engine is "auto" or "gemini" or "google")
        {
            Task<byte[]>? task;
            lock (Pending)
            {
                if (Prepared.Remove(text, out task)) { }
                else task = SynthesizeWithAsync(settings, text);
            }
            try { return await task!; }
            catch (Exception error)
            {
                // Sin cuota, sin Internet o modelo no disponible: se sigue leyendo con la voz de Windows.
                if (!_warnedFallback)
                {
                    _warnedFallback = true;
                    Warning?.Invoke($"La voz {(settings.Engine == "google" ? "de Google Cloud" : settings.Engine == "auto" ? "en línea" : "de Gemini")} no está disponible ahora (" + Short(error.Message) + "). Se usa la voz de Windows.");
                }
            }
        }
        return await WindowsAudioAsync(text);
    }

    /// <summary>Genera el audio con el motor configurado (Gemini, Google Cloud TTS o Windows).</summary>
    private static Task<byte[]> SynthesizeWithAsync(VoiceSettings settings, string text) => settings.Engine switch
    {
        "auto" => AutoSynthesizeAsync(settings, text),
        "gemini" => GeminiSpeech.SynthesizeAsync(text, settings.GeminiKey, settings.GeminiVoice),
        "google" => GoogleCloudSpeech.SynthesizeAsync(text, settings.GoogleKey, settings.GoogleVoice),
        _ => WindowsAudioAsync(text)
    };

    private static bool _warnedGoogle;

    /// <summary>Automático: Google Cloud (principal) → Gemini (secundaria) → Windows (local, sin Internet).</summary>
    private static async Task<byte[]> AutoSynthesizeAsync(VoiceSettings settings, string text)
    {
        if (settings.GoogleKey.Length > 0)
        {
            try { return await GoogleCloudSpeech.SynthesizeAsync(text, settings.GoogleKey, settings.GoogleVoice); }
            catch (Exception error)
            {
                if (!_warnedGoogle)
                {
                    _warnedGoogle = true;
                    Warning?.Invoke("La voz de Google Cloud no está disponible ahora (" + Short(error.Message) + "). Se usa " +
                                    (settings.GeminiKey.Length > 0 ? "la voz de Gemini." : "la voz de Windows."));
                }
            }
        }
        if (settings.GeminiKey.Length > 0) return await GeminiSpeech.SynthesizeAsync(text, settings.GeminiKey, settings.GeminiVoice);
        return await WindowsAudioAsync(text);
    }

    private static async Task<byte[]> WindowsAudioAsync(string text)
    {
        using var stream = await Windows.SynthesizeTextToStreamAsync(text);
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
    internal static List<string> Chunk(string text)
    {
        var chunks = new List<string>();
        if (text.Length == 0) return chunks;
        var current = new StringBuilder();
        foreach (Match sentence in Sentence().Matches(text))
        {
            var part = sentence.Value.Trim();
            if (part.Length == 0) continue;
            // La primera parte se mantiene corta para que empiece a sonar enseguida.
            var limit = chunks.Count == 0 ? 260 : ChunkChars;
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
