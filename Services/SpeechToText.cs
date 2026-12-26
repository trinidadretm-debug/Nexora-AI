using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace NexoraAI.Services;

/// <summary>
/// Pasa voz a texto en el propio equipo con el modelo Parakeet (NVIDIA) y la biblioteca de sherpa-onnx, usando solo el procesador.
/// Antes de transcribir, un detector (Silero) comprueba que haya voz: ante un ruido, estos modelos se inventan palabras.
/// Cargar el modelo tarda unos segundos, así que se conserva entre frases; no admite llamadas simultáneas.
/// </summary>
internal sealed unsafe partial class SpeechToText : IDisposable
{
    public const int SampleRate = 16_000;

    // Posición de los campos que se usan en SherpaOnnxOfflineRecognizerConfig (c-api.h de la versión 2.0.4, la que fija LocalSpeech.Dictation).
    // El resto queda a cero, que es el valor por defecto.
    private const int ConfigSize = 640, Encoder = 8, Decoder = 16, Joiner = 24, Tokens = 104, Threads = 112, ModelType = 128;
    // Lo mismo para SherpaOnnxVadModelConfig.
    private const int VadSize = 256, VadThreshold = 8, VadSilence = 12, VadSpeech = 16, VadWindow = 20, VadLongest = 24, VadRate = 64, VadThreads = 68;

    private readonly delegate* unmanaged[Cdecl]<nint, nint> _createStream;
    private readonly delegate* unmanaged[Cdecl]<nint, int, float*, int, void> _accept;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, void> _decode;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> _result;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _destroyResult, _destroyStream, _destroyRecognizer, _resetVoice, _flushVoice, _clearVoice, _destroyVoice;
    private readonly delegate* unmanaged[Cdecl]<nint, float*, int, void> _acceptVoice;
    private readonly delegate* unmanaged[Cdecl]<nint, int> _noVoice;
    private nint _recognizer, _voice;

    /// <param name="folder">Carpeta con «motor» (bibliotecas), «modelo» y el detector de voz.</param>
    public SpeechToText(string folder)
    {
        // Primero onnxruntime con su ruta completa: Windows trae otra versión que no sirve.
        NativeLibrary.Load(Path.Combine(folder, "motor", "onnxruntime.dll"));
        var library = NativeLibrary.Load(Path.Combine(folder, "motor", "sherpa-onnx-c-api.dll"));
        nint Export(string name) => NativeLibrary.GetExport(library, "SherpaOnnx" + name);
        var create = (delegate* unmanaged[Cdecl]<byte*, nint>)Export("CreateOfflineRecognizer");
        _createStream = (delegate* unmanaged[Cdecl]<nint, nint>)Export("CreateOfflineStream");
        _accept = (delegate* unmanaged[Cdecl]<nint, int, float*, int, void>)Export("AcceptWaveformOffline");
        _decode = (delegate* unmanaged[Cdecl]<nint, nint, void>)Export("DecodeOfflineStream");
        _result = (delegate* unmanaged[Cdecl]<nint, nint>)Export("GetOfflineStreamResult");
        _destroyResult = (delegate* unmanaged[Cdecl]<nint, void>)Export("DestroyOfflineRecognizerResult");
        _destroyStream = (delegate* unmanaged[Cdecl]<nint, void>)Export("DestroyOfflineStream");
        _destroyRecognizer = (delegate* unmanaged[Cdecl]<nint, void>)Export("DestroyOfflineRecognizer");
        var createVoice = (delegate* unmanaged[Cdecl]<byte*, float, nint>)Export("CreateVoiceActivityDetector");
        _resetVoice = (delegate* unmanaged[Cdecl]<nint, void>)Export("VoiceActivityDetectorReset");
        _acceptVoice = (delegate* unmanaged[Cdecl]<nint, float*, int, void>)Export("VoiceActivityDetectorAcceptWaveform");
        _flushVoice = (delegate* unmanaged[Cdecl]<nint, void>)Export("VoiceActivityDetectorFlush");
        _noVoice = (delegate* unmanaged[Cdecl]<nint, int>)Export("VoiceActivityDetectorEmpty");
        _clearVoice = (delegate* unmanaged[Cdecl]<nint, void>)Export("VoiceActivityDetectorClear");
        _destroyVoice = (delegate* unmanaged[Cdecl]<nint, void>)Export("DestroyVoiceActivityDetector");

        var config = stackalloc byte[ConfigSize];
        new Span<byte>(config, ConfigSize).Clear();
        var voice = stackalloc byte[VadSize];
        new Span<byte>(voice, VadSize).Clear();
        var texts = new List<nint>();
        void Put(int offset, string value, byte* target)
        {
            var text = Marshal.StringToCoTaskMemUTF8(value);
            texts.Add(text);
            *(nint*)(target + offset) = text;
        }
        try
        {
            string Model(string file) => Path.Combine(folder, "modelo", file);
            Put(Tokens, Model("tokens.txt"), config);
            Put(Encoder, Model("encoder.int8.onnx"), config);
            Put(Decoder, Model("decoder.int8.onnx"), config);
            Put(Joiner, Model("joiner.int8.onnx"), config);
            Put(ModelType, "nemo_transducer", config);
            *(int*)(config + Threads) = Math.Clamp(Environment.ProcessorCount / 4, 1, 4);
            Put(0, Path.Combine(folder, "silero_vad.onnx"), voice);
            *(float*)(voice + VadThreshold) = 0.5f;
            *(float*)(voice + VadSilence) = 0.25f;
            *(float*)(voice + VadSpeech) = 0.1f;
            *(int*)(voice + VadWindow) = 512;
            *(float*)(voice + VadLongest) = 30;
            *(int*)(voice + VadRate) = SampleRate;
            *(int*)(voice + VadThreads) = 1;
            _voice = createVoice(voice, 40);
            if (_voice != 0) _recognizer = create(config);
        }
        finally { foreach (var text in texts) Marshal.FreeCoTaskMem(text); }
        if (_recognizer == 0) { Dispose(); throw new InvalidOperationException("no se pudo cargar el modelo de dictado"); }
    }

    /// <summary>Texto de una frase grabada a 16 kHz; vacío si nadie habla o no se entiende nada.</summary>
    public string Transcribe(ReadOnlySpan<float> phrase)
    {
        ObjectDisposedException.ThrowIf(_recognizer == 0, this);
        // Un micrófono bajo se entiende igual si se sube el volumen, y un poco de silencio alrededor evita que se coma la primera palabra.
        var peak = 0f;
        foreach (var sample in phrase) peak = Math.Max(peak, Math.Abs(sample));
        var gain = peak > 0 ? Math.Min(0.7f / peak, 20f) : 1f;
        const int padding = SampleRate / 2;
        var samples = new float[phrase.Length + padding * 2];
        for (var i = 0; i < phrase.Length; i++) samples[padding + i] = phrase[i] * gain;

        if (!HasVoice(samples)) return string.Empty;
        var stream = _createStream(_recognizer);
        if (stream == 0) throw new InvalidOperationException("el modelo de dictado no responde");
        try
        {
            fixed (float* data = samples) _accept(stream, SampleRate, data, samples.Length);
            _decode(_recognizer, stream);
            var result = _result(stream);
            if (result == 0) return string.Empty;
            try
            {
                var text = (Marshal.PtrToStringUTF8(*(nint*)result) ?? string.Empty).Trim();   // «text» es el primer campo
                return text.Any(char.IsLetterOrDigit) ? Name().Replace(text, "Nexora") : string.Empty;   // de un ruido suele salir solo un punto
            }
            finally { _destroyResult(result); }
        }
        finally { _destroyStream(stream); }
    }

    private bool HasVoice(float[] samples)
    {
        _resetVoice(_voice);
        fixed (float* data = samples) _acceptVoice(_voice, data, samples.Length);
        _flushVoice(_voice);
        var found = _noVoice(_voice) == 0;
        _clearVoice(_voice);
        return found;
    }

    /// <summary>El modelo no conoce el nombre de la aplicación y lo escribe de oído.</summary>
    [GeneratedRegex(@"\b(?:[MDN]e(?:x|ks|cs)|Mix|Nix)ora\b|\bNext? hora\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    internal static partial Regex Name();

    public void Dispose()
    {
        if (_voice != 0) _destroyVoice(_voice);
        _voice = 0;
        if (_recognizer != 0) _destroyRecognizer(_recognizer);
        _recognizer = 0;
    }
}

/// <summary>Separa lo que entra por el micrófono en frases, por las pausas. Se adapta al ruido de la habitación y al volumen del micrófono.</summary>
internal sealed class PhraseSplitter
{
    private const int Frame = SpeechToText.SampleRate * 30 / 1000;
    private const int PauseFrames = 27, PrerollFrames = 14, StartFrames = 4, MinimumVoiced = 5, NoiseFrames = 130;
    private const int LongFrames = 600, LongestFrames = 900;   // A los 18 s basta una pausa corta; a los 27 s se corta sin más.

    private readonly List<float> _rest = [];
    private readonly Queue<float[]> _preroll = new();
    private readonly Queue<float> _noise = new();
    private readonly List<float> _phrase = [];
    private int _run, _voiced, _silent, _frames;
    private bool _open;
    private float _peak;

    /// <summary>Volumen del último tramo, de 0 a 1.</summary>
    public float Level { get; private set; }
    /// <summary>Se está oyendo voz ahora mismo.</summary>
    public bool Speaking => _open;

    /// <summary>Añade audio y devuelve las frases que han terminado.</summary>
    public List<float[]> Add(ReadOnlySpan<float> samples)
    {
        var done = new List<float[]>();
        _rest.AddRange(samples);
        var position = 0;
        for (; _rest.Count - position >= Frame; position += Frame)
            if (Take(_rest.GetRange(position, Frame).ToArray()) is { } phrase) done.Add(phrase);
        _rest.RemoveRange(0, position);
        return done;
    }

    /// <summary>Lo que quede a medias al dejar de dictar.</summary>
    public float[]? Finish()
    {
        if (!_open) return null;
        _phrase.AddRange(_rest);
        _rest.Clear();
        return Close();
    }

    private float[]? Take(float[] frame)
    {
        double energy = 0;
        foreach (var sample in frame) energy += sample * sample;
        Level = (float)Math.Sqrt(energy / frame.Length);
        // El ruido de fondo es el nivel de los tramos más bajos de los últimos segundos: hasta hablando seguido hay huecos.
        _noise.Enqueue(Level);
        if (_noise.Count > NoiseFrames) _noise.Dequeue();
        // Dentro de una frase cuenta también su propia voz: un ruido que sube y baja (un ventilador, la calle) no debe tapar la pausa.
        _peak = Math.Max(Level, _peak * 0.995f);
        var voice = Level > Math.Max(Math.Clamp(_noise.Order().ElementAt(_noise.Count / 10) * 3f, 0.003f, 0.05f), _open ? _peak * 0.3f : 0);

        if (!_open)
        {
            _preroll.Enqueue(frame);
            if (_preroll.Count > PrerollFrames) _preroll.Dequeue();
            _run = voice ? _run + 1 : 0;
            if (_run == 0) _peak = 0;
            if (_run < StartFrames) return null;
            foreach (var earlier in _preroll) _phrase.AddRange(earlier);
            _preroll.Clear();
            (_open, _voiced, _silent, _frames) = (true, _run, 0, 0);
            return null;
        }
        _phrase.AddRange(frame);
        _frames++;
        if (voice) { _voiced++; _silent = 0; } else _silent++;
        return _silent >= PauseFrames || _frames >= LongFrames && _silent >= 5 || _frames >= LongestFrames ? Close() : null;
    }

    private float[]? Close()
    {
        // Un golpe o una tecla no es una frase.
        var phrase = _voiced >= MinimumVoiced ? _phrase.ToArray() : null;
        _phrase.Clear();
        _open = false;
        _run = 0;
        return phrase;
    }
}
