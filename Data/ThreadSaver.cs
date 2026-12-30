using NexoraAI.Services;

namespace NexoraAI.Data;

/// <summary>
/// Guarda la conversación mientras el agente trabaja. Cada guardado la escribe entera: en un hilo largo eran más de 20 MB por
/// mensaje. A partir de cierto tamaño se agrupan los cambios de unos segundos; al terminar (Dispose) no queda nada sin guardar.
/// </summary>
public sealed class ThreadSaver(Func<TaskConversation, long> save, long largeBytes = 2_000_000, int waitMilliseconds = 10_000) : IDisposable
{
    private readonly object _gate = new();
    private Timer? _timer;
    private TaskConversation? _waiting;
    private long _size, _lastSave = long.MinValue / 2;
    private bool _closed;

    public void Save(TaskConversation thread)
    {
        lock (_gate)
        {
            if (_closed) return;
            var elapsed = Environment.TickCount64 - _lastSave;
            if (_size >= largeBytes && elapsed < waitMilliseconds)
            {
                _waiting = thread;
                _timer ??= new Timer(_ => Flush(), null, waitMilliseconds - elapsed, Timeout.Infinite);
                return;
            }
            Write(thread);
        }
    }

    private void Flush()
    {
        lock (_gate)
        {
            if (_closed || _waiting is null) return;
            // Un fallo de disco en este hilo cerraría la aplicación: se deja pendiente para el siguiente guardado, que sí avisa.
            try { Write(_waiting); }
            catch (Exception) { _timer?.Dispose(); _timer = null; }
        }
    }

    private void Write(TaskConversation thread)
    {
        _size = save(thread);
        _lastSave = Environment.TickCount64;
        _waiting = null;
        _timer?.Dispose();
        _timer = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _timer?.Dispose();
            _closed = true;
            if (_waiting is not null) save(_waiting);
        }
    }
}
