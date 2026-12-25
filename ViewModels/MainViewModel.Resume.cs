using NexoraAI.Services;

namespace NexoraAI.ViewModels;

// Reanudar solo: si Nexora se cierra a mitad de un trabajo (instalador, reinicio, cierre inesperado), lo retoma al abrirse.
public sealed partial class MainViewModel
{
    private const string ResumePrompt = "Reanudar";
    private bool _closing;
    /// <summary>El proveedor respondió con su lista de modelos (no es el modelo recordado de la última vez).</summary>
    private bool _modelsReady;

    /// <summary>Apunta el trabajo en curso. Solo se borra al terminar, fallar o pulsar Detener: si sigue al abrir, se cortó.</summary>
    private void MarkRunning(TaskConversation thread, int attempts)
    {
        int count;
        lock (thread.Messages) count = thread.Messages.Count;
        _state.Running = new InterruptedRun { ThreadId = thread.Id, ProviderId = _state.ProviderId ?? string.Empty, Model = _state.Model, Messages = count, Attempts = attempts };
        SaveState();
    }

    private void ClearRunning()
    {
        if (_closing || _state.Running is null) return;
        _state.Running = null;
        SaveState();
    }

    /// <summary>Los mensajes en cola se guardan: antes se perdían al cerrar.</summary>
    private void RestoreQueue()
    {
        foreach (var waiting in _state.WaitingPrompts) Queue.Add(new QueuedPrompt { Text = waiting.Text, Files = waiting.Files, Images = waiting.Images });
        Queue.CollectionChanged += (_, _) =>
        {
            if (_closing) return;
            _state.WaitingPrompts = Queue.Select(item => new WaitingPrompt { Text = item.Text, Files = item.Files.ToList(), Images = item.Images.ToList() }).ToList();
            SaveState();
        };
    }

    private async Task ResumeInterruptedAsync()
    {
        if (_state.Running is not { } cut) return;
        var node = Projects.SelectMany(project => project.Threads).FirstOrDefault(thread => thread.Id == cut.ThreadId);
        if (node is null) { ClearRunning(); return; }
        if (_thread?.Id != cut.ThreadId) OpenThread(node);
        if (_thread is not { } thread || thread.Id != cut.ThreadId) { ClearRunning(); return; }

        int count;
        lock (thread.Messages) count = thread.Messages.Count;
        var attempts = cut.NextAttempt(count);
        if (attempts > InterruptedRun.MaxAttempts)
        {
            ClearRunning();
            Ui?.Notify("Nexora se ha cerrado varias veces en el mismo punto del trabajo y no lo retoma sola. Escribe «reanudar» para seguir.", true);
            return;
        }

        Ui?.Notify("Nexora se cerró a mitad del trabajo: lo retomo donde quedó en cuanto responda el modelo.");
        try
        {
            // Tras reiniciar el PC, el servidor del modelo puede tardar minutos en estar listo.
            var limit = DateTimeOffset.Now.AddMinutes(15);
            for (var second = 1; !_modelsReady || IsLoadingModels; second++)
            {
                await Task.Delay(1000, _lifetime.Token);
                if (GaveUp()) return;
                if (DateTimeOffset.Now > limit)
                {
                    Ui?.Notify($"{ProviderName} no responde: no pude retomar el trabajo. Lo intentaré la próxima vez que abras Nexora, o escribe «reanudar».", true);
                    return;
                }
                if (second % 10 == 0 && !IsLoadingModels) await RefreshModelsAsync();
            }
            if (GaveUp()) return;
            if (SelectedModel != cut.Model)
            {
                ClearRunning();
                Ui?.Notify($"El modelo {cut.Model} ya no está disponible. Elige otro y escribe «reanudar» para seguir con el trabajo.", true);
                return;
            }
            await RunPromptAsync(ResumePrompt, [], [], fromComposer: false, resumeAttempt: attempts);
        }
        catch (OperationCanceledException) { }

        // El usuario ya hizo otra cosa mientras se esperaba al modelo: manda él.
        bool GaveUp()
        {
            if (IsRunning || _state.Running != cut) return true;
            if (_thread?.Id == cut.ThreadId && SelectedProvider?.Id == cut.ProviderId) return false;
            ClearRunning();
            return true;
        }
    }
}
