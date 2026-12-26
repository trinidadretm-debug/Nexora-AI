using System.Threading.Channels;
using NexoraAI.Services;

namespace NexoraAI.Views;

/// <summary>
/// Dictado por micrófono: graba, separa por frases y las transcribe en el propio equipo. Antes usaba el dictado de Windows, que en algunos
/// PC se queda en «escuchando» sin llegar a abrir el micrófono. Los avisos llegan desde otros hilos.
/// </summary>
internal sealed class Dictation
{
    private static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(45), KeepLoaded = TimeSpan.FromMinutes(3);
    private readonly SemaphoreSlim _engineGate = new(1, 1);
    private readonly Lock _sync = new();
    private SpeechToText? _engine;
    private Microphone? _microphone;
    private Channel<float[]>? _phrases;
    private PhraseSplitter _splitter = new();
    private int _session;
    private long _lastVoice;
    private float _loudest;
    private string? _reason;

    public bool IsListening { get; private set; }

    /// <summary>Volumen (0 a 1) y si se está oyendo voz, unas diez veces por segundo.</summary>
    public event Action<double, bool>? Level;
    /// <summary>Frase transcrita.</summary>
    public event Action<string>? Final;
    /// <summary>Terminó y ya está todo escrito; el texto es el motivo si hubo un problema.</summary>
    public event Action<string?>? Stopped;

    public static bool IsInstalled => LocalSpeech.IsInstalled(LocalSpeech.Dictation);

    /// <summary>Empieza a escuchar. Devuelve null si va bien o un mensaje explicando por qué no se puede.</summary>
    public async Task<string?> StartAsync()
    {
        if (IsListening) return null;
        IsListening = true;
        var session = ++_session;
        var phrases = Channel.CreateUnbounded<float[]>();
        lock (_sync) { _phrases = phrases; _splitter = new PhraseSplitter(); _lastVoice = Environment.TickCount64; _loudest = 0; }
        try
        {
            var microphone = await Task.Run(() => new Microphone(samples => Hear(session, samples), reason => End(session, reason)));
            bool stopped;
            lock (_sync) { stopped = !IsListening; if (!stopped) _microphone = microphone; }
            if (stopped) await Task.Run(microphone.Dispose);   // se pulsó parar mientras se abría
        }
        catch (Exception error) { IsListening = false; return error.Message; }
        // El modelo se carga mientras el usuario empieza a hablar.
        _ = Task.Run(() => TranscribeAsync(session, phrases.Reader));
        return null;
    }

    /// <summary>Deja de escuchar; lo último que se dijo se transcribe antes de avisar con <see cref="Stopped"/>.</summary>
    public void Stop() => End(_session, null);

    private void Hear(int session, float[] samples)
    {
        if (session != _session || !IsListening) return;
        bool speaking;
        float level;
        long silence;
        lock (_sync)
        {
            foreach (var phrase in _splitter.Add(samples)) _phrases?.Writer.TryWrite(phrase);
            (speaking, level) = (_splitter.Speaking, _splitter.Level);
            _loudest = Math.Max(_loudest, level);
            if (speaking) _lastVoice = Environment.TickCount64;
            silence = Environment.TickCount64 - _lastVoice;
        }
        Level?.Invoke(Math.Clamp(Math.Sqrt(level) * 1.6, 0, 1), speaking);
        if (_loudest < 0.0005f && silence > 6_000)
            End(session, "El micrófono está abierto, pero no llega ningún sonido. Mira si está silenciado o si Windows usa otro (Configuración → Sistema → Sonido → Entrada), y que las aplicaciones de escritorio tengan permiso (Privacidad y seguridad → Micrófono).");
        else if (silence > SilenceLimit.TotalMilliseconds) End(session, null);
    }

    private void End(int session, string? reason)
    {
        Microphone? microphone;
        lock (_sync)
        {
            if (session != _session || !IsListening) return;
            IsListening = false;
            _reason = reason;
            if (_splitter.Finish() is { } last) _phrases?.Writer.TryWrite(last);
            _phrases?.Writer.TryComplete();
            (microphone, _microphone) = (_microphone, null);
        }
        // Puede llamarse desde el hilo del micrófono, que no debe esperarse a sí mismo.
        if (microphone is not null) _ = Task.Run(microphone.Dispose);
    }

    private async Task TranscribeAsync(int session, ChannelReader<float[]> phrases)
    {
        string? problem = null;
        await _engineGate.WaitAsync();
        try
        {
            _engine ??= new SpeechToText(LocalSpeech.FolderOf(LocalSpeech.Dictation));
            await foreach (var phrase in phrases.ReadAllAsync())
                if (_engine.Transcribe(phrase) is { Length: > 0 } text) Final?.Invoke(text);
        }
        catch (Exception error)
        {
            problem = "No se pudo transcribir: " + error.Message;
            End(session, problem);
        }
        finally { _engineGate.Release(); }
        Stopped?.Invoke(problem ?? _reason);
        // El modelo ocupa memoria: se suelta si no se vuelve a dictar pronto.
        await Task.Delay(KeepLoaded);
        if (session != _session) return;
        await _engineGate.WaitAsync();
        try { if (session == _session) { _engine?.Dispose(); _engine = null; } }
        finally { _engineGate.Release(); }
    }
}
