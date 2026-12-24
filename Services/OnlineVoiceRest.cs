using System.Net;

namespace NexoraAI.Services;

/// <summary>
/// Descanso de las voces en línea que fallan. Sin él, cada frase espera otra vez el mismo error y la lectura se corta y cambia de voz.
/// </summary>
internal sealed class OnlineVoiceRest(Func<DateTimeOffset>? clock = null)
{
    private readonly Dictionary<string, DateTimeOffset> _until = new(StringComparer.Ordinal);
    private DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.Now;

    public bool IsResting(string engine) { lock (_until) return _until.TryGetValue(engine, out var until) && until > Now; }

    /// <summary>Registra el fallo: sin cuota o clave rechazada, media hora; un corte de red, cinco minutos.</summary>
    public void Failed(string engine, Exception error)
    {
        var minutes = error is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest } or InvalidOperationException ? 30 : 5;
        lock (_until) _until[engine] = Now.AddMinutes(minutes);
    }

    public void Clear() { lock (_until) _until.Clear(); }
}
