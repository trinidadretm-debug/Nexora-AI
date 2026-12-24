using System.Collections.Concurrent;
using System.Text;
using Microsoft.UI.Dispatching;
using NexoraAI.Services;

namespace NexoraAI.ViewModels;

/// <summary>
/// Bomba de actualizaciones de la UI: el motor, la terminal y el cliente HTTP encolan eventos desde otros hilos
/// y la UI los aplica en lotes cada 40 ms, uniendo los fragmentos de streaming consecutivos.
/// Evita una tarea de dispatcher por token y un re-renderizado completo del Markdown por cada fragmento.
/// </summary>
public sealed partial class MainViewModel
{
    private readonly ConcurrentQueue<object> _pump = new();
    private DispatcherQueueTimer? _pumpTimer;

    private void StartPump()
    {
        if (_pumpTimer is null)
        {
            _pumpTimer = _dispatcher.CreateTimer();
            _pumpTimer.Interval = TimeSpan.FromMilliseconds(40);
            _pumpTimer.Tick += (_, _) => DrainPump();
        }
        _pumpTimer.Start();
    }

    private void StopPump()
    {
        DrainPump();
        _pumpTimer?.Stop();
    }

    private void Enqueue(RunUpdate update) => _pump.Enqueue(update);
    private void Enqueue(Action action) => _pump.Enqueue(action);

    private void DrainPump()
    {
        RunUpdate? pending = null;
        StringBuilder? text = null;
        void Flush()
        {
            if (pending is null) return;
            OnUpdate(pending with { Text = text!.ToString() });
            pending = null;
            text = null;
        }
        while (_pump.TryDequeue(out var item))
        {
            if (item is RunUpdate { Phase: "delta" or "reasoning" or "terminal" } fragment)
            {
                if (pending is not null && pending.Phase == fragment.Phase && pending.ToolCallId == fragment.ToolCallId)
                {
                    text!.Append(fragment.Text);
                    continue;
                }
                Flush();
                pending = fragment;
                text = new StringBuilder(fragment.Text);
                continue;
            }
            Flush();
            if (item is RunUpdate update) OnUpdate(update);
            else if (item is Action action) action();
        }
        Flush();
    }
}
