using Windows.Media.SpeechRecognition;

namespace NexoraAI.Views;

/// <summary>
/// Dictado por micrófono con el reconocimiento de voz de Windows (modo dictado continuo, idioma del sistema).
/// Las frases reconocidas se entregan con <see cref="Final"/>; lo que se va oyendo, con <see cref="Partial"/>.
/// </summary>
internal sealed class Dictation : IDisposable
{
    private SpeechRecognizer? _recognizer;
    private bool _stopping, _heard;

    public bool IsListening { get; private set; }

    /// <summary>Texto provisional mientras se habla.</summary>
    public event Action<string>? Partial;
    /// <summary>Frase reconocida y confirmada.</summary>
    public event Action<string>? Final;
    /// <summary>La escucha terminó (por silencio, error o porque se detuvo); el texto es el motivo si hubo error.</summary>
    public event Action<string?>? Stopped;

    /// <summary>Empieza a escuchar. Devuelve null si va bien o un mensaje explicando por qué no se puede.</summary>
    public async Task<string?> StartAsync()
    {
        if (IsListening) return null;
        try
        {
            _recognizer?.Dispose();
            _recognizer = new SpeechRecognizer(SpeechRecognizer.SystemSpeechLanguage);
            _recognizer.Constraints.Add(new SpeechRecognitionTopicConstraint(SpeechRecognitionScenario.Dictation, "dictado"));
            var compiled = await _recognizer.CompileConstraintsAsync();
            if (compiled.Status != SpeechRecognitionResultStatus.Success)
                return compiled.Status == SpeechRecognitionResultStatus.TopicLanguageNotSupported
                    ? "El idioma de voz de Windows no admite dictado. Instala el paquete de voz en Configuración → Hora e idioma → Voz."
                    : $"No se pudo preparar el dictado ({compiled.Status}).";

            // Pausas largas permitidas: se para solo tras 45 s de silencio o al pulsar el micrófono.
            _recognizer.ContinuousRecognitionSession.AutoStopSilenceTimeout = TimeSpan.FromSeconds(45);
            _recognizer.Timeouts.EndSilenceTimeout = TimeSpan.FromSeconds(1.2);
            _recognizer.HypothesisGenerated += (_, args) => { _heard = true; Partial?.Invoke(args.Hypothesis.Text); };
            _recognizer.ContinuousRecognitionSession.ResultGenerated += (_, args) =>
            {
                if (args.Result.Status == SpeechRecognitionResultStatus.Success && !string.IsNullOrWhiteSpace(args.Result.Text))
                    Final?.Invoke(args.Result.Text);
            };
            _recognizer.ContinuousRecognitionSession.Completed += (_, args) =>
            {
                IsListening = false;
                // Antes se cerraba en silencio aunque no se hubiera oído nada: parecía que el botón no hacía nada.
                Stopped?.Invoke(_stopping || args.Status == SpeechRecognitionResultStatus.Success || _heard && args.Status == SpeechRecognitionResultStatus.TimeoutExceeded
                    ? null : Explain(args.Status));
            };
            // Antes de empezar: si Windows corta la escucha al instante, «Completed» llega primero y no debe quedar como activa.
            _stopping = _heard = false;
            IsListening = true;
            try { await _recognizer.ContinuousRecognitionSession.StartAsync(); }
            catch { IsListening = false; throw; }
            return null;
        }
        catch (Exception error) when ((uint)error.HResult == 0x80045509)
        {
            return "Windows tiene desactivado el «Reconocimiento de voz en línea», necesario para dictar. Actívalo en Configuración → Privacidad y seguridad → Voz.";
        }
        catch (UnauthorizedAccessException)
        {
            return "Windows no permite que Nexora use el micrófono. Actívalo en Configuración → Privacidad y seguridad → Micrófono (permitir a las aplicaciones de escritorio).";
        }
        catch (Exception error)
        {
            return "No se pudo iniciar el dictado: " + error.Message;
        }
    }

    public async Task StopAsync()
    {
        if (!IsListening || _recognizer is null) return;
        _stopping = true;
        try { await _recognizer.ContinuousRecognitionSession.StopAsync(); }
        catch { }
        IsListening = false;
    }

    private static string Explain(SpeechRecognitionResultStatus status) => status switch
    {
        SpeechRecognitionResultStatus.AudioQualityFailure => "El audio del micrófono no se entiende bien (ruido o volumen bajo).",
        SpeechRecognitionResultStatus.MicrophoneUnavailable => "No hay micrófono disponible o lo está usando otra aplicación.",
        SpeechRecognitionResultStatus.TimeoutExceeded => "No he oído nada. Revisa en Windows que el micrófono elegido sea el correcto (Configuración → Sistema → Sonido → Entrada).",
        SpeechRecognitionResultStatus.UserCanceled => "Windows canceló la escucha. Puede que otra aplicación esté usando el micrófono o el dictado.",
        SpeechRecognitionResultStatus.NetworkFailure => "El dictado necesita conexión a Internet (reconocimiento en línea de Windows).",
        _ => $"El dictado se detuvo ({status})."
    };

    public void Dispose() => _recognizer?.Dispose();
}
