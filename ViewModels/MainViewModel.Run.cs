using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using NexoraAI.Agent;
using NexoraAI.Data;
using NexoraAI.Services;

namespace NexoraAI.ViewModels;

public sealed partial class MainViewModel
{
    private readonly DispatcherTimer _elapsedTimer;
    private readonly Stopwatch _runWatch = new();
    private readonly Stopwatch _turnWatch = new();
    private readonly Dictionary<string, ToolStep> _liveTools = [];
    private readonly List<ApprovalStep> _pendingApprovals = [];
    private readonly List<QuestionStep> _pendingQuestions = [];
    private CancellationTokenSource? _cts;
    private RunBlockItem? _block;
    private AssistantTextStep? _text;
    private ThinkStep? _think;
    private int _turnChars;
    private bool _usageSeen;
    private ThreadSaver? _saver;

    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private string _elapsedText = "00:00";
    [ObservableProperty] private string _activityText = string.Empty;

    /// <summary>Mensajes con «Enviar ahora» que el motor recoge entre rondas (se accede desde su hilo).</summary>
    private readonly System.Collections.Concurrent.ConcurrentQueue<(QueuedPrompt Item, ConversationMessage Message)> _steer = new();
    private bool _stoppedByUser;

    partial void OnIsRunningChanged(bool value)
    {
        StopCommand.NotifyCanExecuteChanged();
    }

    private bool CanStop() => IsRunning;

    /// <summary>Enviar: si el agente está trabajando, el prompt queda en cola.</summary>
    // AllowConcurrentExecutions: el primer envío sigue "en ejecución" durante toda la tarea; sin esto el botón
    // quedaría desactivado y no se podría encolar nada mientras el agente trabaja.
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SendAsync()
    {
        // El cuadro de texto separa las líneas con \r: sin normalizar, listas y árboles de carpetas llegan en una sola línea.
        var prompt = PromptText.ReplaceLineEndings("\n").Trim();
        var files = Attachments.Where(a => a.IsFile).Select(a => a.Path).ToList();
        var images = Attachments.Where(a => a.IsImage).Select(a => a.Path).ToList();
        if (prompt.Length == 0 && images.Count == 0) return;
        if (prompt.Length == 0) prompt = "Analiza la imagen adjunta.";
        if (IsRunning)
        {
            Queue.Add(new QueuedPrompt { Text = prompt, Files = files, Images = images });
            PromptText = string.Empty;
            Attachments.Clear();
            return;
        }
        await RunPromptAsync(prompt, files, images);
    }

    /// <summary>«Enviar ahora»: entrega el prompt al agente en curso (entre rondas) o lo ejecuta si está libre.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task DeliverNowAsync(QueuedPrompt? item)
    {
        if (item is null || item.IsDelivering) return;
        if (!IsRunning)
        {
            var position = Queue.IndexOf(item);
            Queue.Remove(item);
            // Si no se pudo iniciar (p. ej. sin modelo seleccionado), el mensaje vuelve a la cola en lugar de perderse.
            if (!await RunPromptAsync(item.Text, item.Files, item.Images, fromComposer: false))
                Queue.Insert(Math.Clamp(position, 0, Queue.Count), item);
            return;
        }
        item.IsDelivering = true;
        var content = item.Text + await BuildAttachmentContextAsync(item.Files);
        var message = new ConversationMessage
        {
            Role = "user", Content = content, CreatedAt = DateTimeOffset.Now,
            Images = item.Images.Count > 0 ? item.Images.ToList() : null
        };
        if (!IsRunning)
        {
            item.IsDelivering = false;
            await DeliverNowAsync(item);
            return;
        }
        _steer.Enqueue((item, message));
        ActivityText = "Mensaje entregado; el agente lo leerá al terminar el paso actual…";
    }

    [RelayCommand]
    private void RemoveQueued(QueuedPrompt? item)
    {
        if (item is not null && !item.IsDelivering) Queue.Remove(item);
    }

    /// <summary>Llamado desde el hilo del motor entre rondas.</summary>
    private IReadOnlyList<ConversationMessage> TakeSteering()
    {
        var taken = new List<(QueuedPrompt Item, ConversationMessage Message)>();
        while (_steer.TryDequeue(out var entry)) taken.Add(entry);
        if (taken.Count == 0) return [];
        // Por la cola de eventos del motor: el mensaje aparece tras los resultados ya emitidos.
        Enqueue(() =>
        {
            foreach (var (item, _) in taken)
            {
                Queue.Remove(item);
                _block?.Steps.Add(new SteerStep(item.Text, item.Images));
                _block?.Tasks?.Append(TaskBrief.RequestStep(item.Text));
                _block?.Recount();
            }
            CloseThink();
            if (_text is not null) _text.IsStreaming = false;
            _text = null;
        });
        return taken.Select(entry => entry.Message).ToList();
    }

    private async Task<bool> RunPromptAsync(string prompt, IReadOnlyList<string> files, IReadOnlyList<string> images, bool fromComposer = true, int resumeAttempt = 0)
    {
        if (IsRunning) return false;
        if (string.IsNullOrWhiteSpace(SelectedModel))
        {
            Ui?.Notify(string.IsNullOrWhiteSpace(ModelStatus) ? "Selecciona un modelo antes de enviar." : ModelStatus, true);
            return false;
        }

        var project = ActiveProject ?? EnsureGeneralProject();
        if (ActiveProject is null) ActivateProject(project, startNewThread: false);
        if (_thread is null)
        {
            _thread = new TaskConversation { WorkspacePath = project.Path, Title = MakeTitle(prompt) };
            if (DraftThreadFor(project.Id) is { } draft) _thread.Id = draft.Id;
            _threadProjectId = project.Id;
        }
        var thread = _thread;
        var projectId = _threadProjectId ?? project.Id;
        var workspace = project.Path;

        var attachments = files.ToList();
        if (fromComposer)
        {
            PromptText = string.Empty;
            Attachments.Clear();
        }
        var content = prompt + await BuildAttachmentContextAsync(attachments);
        var now = DateTimeOffset.Now;
        var userMessage = new ConversationMessage
        {
            Role = "user", Content = content, CreatedAt = now,
            Images = images.Count > 0 ? images.ToList() : null
        };
        lock (thread.Messages) thread.Messages.Add(userMessage);
        thread.UpdatedAt = now;
        PersistThread(projectId, thread);
        _state.SelectedTaskId = thread.Id;
        SaveState();

        if (Timeline.Count == 1 && Timeline[0] is WelcomeItem) Timeline.Clear();
        foreach (var previous in Timeline.OfType<RunBlockItem>()) previous.IsExpanded = false;
        Timeline.Add(new UserMessageItem(prompt, attachments.Select(p => "@" + Path.GetFileName(p)).ToList(), now, images.ToList()));

        var block = _block = new RunBlockItem { IsRunning = true, Header = "Iniciando ejecución autónoma…" };
        ConversationMessage? lastTodo;
        lock (thread.Messages) lastTodo = TaskBrief.LastTodo(thread.Messages);
        InheritTasks(block, lastTodo, content);
        Timeline.Add(block);
        _text = null;
        _think = null;
        _liveTools.Clear();

        var settings = Snapshot(workspace);
        var run = new AgentRun(thread.Id, prompt, RunProfile.From(settings));
        if (resumeAttempt > 0)
        {
            block.Steps.Add(new InfoStep("Nexora se cerró a mitad del trabajo; lo retoma donde quedó.", true));
            // Lo que estaba a medias al cortarse: el motor avisa al modelo de que su efecto es incierto.
            try { if (_journal.Latest(thread.Id) is { } cut) { run.PendingTool = cut.PendingTool; run.NeedsVerification = cut.NeedsVerification; } }
            catch { }
        }
        MarkRunning(thread, resumeAttempt);
        var cts = _cts = new CancellationTokenSource();
        IsRunning = true;
        Phase = AgentPhase.Reasoning;
        ActivityText = "Preparando contexto…";
        _runWatch.Restart();
        ElapsedText = "00:00";
        _elapsedTimer.Start();
        SetThreadRunning(thread.Id, true);

        // Punto de control antes de que el agente toque nada: permite "↺ Deshacer" la ejecución completa.
        ActivityText = "Creando punto de control…";
        try { userMessage.Checkpoint = await Task.Run(() => Checkpoints.CreateAsync(workspace, thread.Id[..8])); }
        catch { userMessage.Checkpoint = null; }
        block.StartMessage = userMessage;
        block.Workspace = workspace;
        block.UndoAction = UndoRunAsync;
        PersistThread(projectId, thread);
        ActivityText = "Preparando contexto…";
        StartPump();
        var saver = _saver = new ThreadSaver(value => PersistThread(projectId, value));

        try
        {
            await Task.Run(() => _engine.ExecuteAsync(run, thread, settings, resumeAttempt > 0, ConfirmAsync,
                () => { saver.Save(thread); return Task.CompletedTask; },
                update => Enqueue(update), cts.Token, TakeSteering));
            DrainPump();
            Phase = AgentPhase.Idle;
        }
        // Solo cuenta como detenida si se pulsó Detener: un tiempo agotado interno se muestra como error.
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            _stoppedByUser = true;
            DrainPump();
            if (!_closing) block.Steps.Add(new InfoStep("Ejecución detenida por el usuario.", false));
            Phase = AgentPhase.Idle;
        }
        catch (Exception error)
        {
            DrainPump();
            block.Steps.Add(new ErrorStep(ContextBudget.Friendly(ProviderName, error.Message)));
            Phase = AgentPhase.Error;
        }
        finally
        {
            StopPump();
            if (userMessage.Checkpoint?.StartsWith("git:", StringComparison.Ordinal) == true)
            {
                try { userMessage.CheckpointAfter = await Task.Run(() => Checkpoints.CreateAsync(workspace, thread.Id[..8] + "-end")); }
                catch { userMessage.CheckpointAfter = null; }
            }
            foreach (var approval in _pendingApprovals.ToList()) approval.Resolve(false);
            _pendingApprovals.Clear();
            foreach (var question in _pendingQuestions.ToList()) question.Resolve(null);
            _pendingQuestions.Clear();
            CloseThink();
            if (_text is not null) _text.IsStreaming = false;
            _text = null;
            foreach (var tool in _liveTools.Values.Where(t => t.IsRunning)) { tool.IsRunning = false; tool.Failed = true; }
            block.IsRunning = false;
            PromoteFinalAnswer(block, DateTimeOffset.Now);
            block.Recount();
            block.UpdateUndo();
            _elapsedTimer.Stop();
            UpdateElapsed();
            IsRunning = false;
            ClearRunning();
            ActivityText = string.Empty;
            saver.Dispose();
            if (_saver == saver) _saver = null;
            SetThreadRunning(thread.Id, false);
            PersistThread(projectId, thread);
            // El motor termina sin excepción al cancelarlo: hay que mirar la cancelación, o Detener lanzaría el siguiente mensaje en cola.
            var cancelled = cts.IsCancellationRequested;
            cts.Dispose();
            if (_cts == cts) _cts = null;
            _ = RefreshGitAsync();
            if (Phase == AgentPhase.Error) _ = ResetErrorPhaseAsync();
            // Los «Enviar ahora» que el motor no llegó a recoger vuelven a la cola.
            while (_steer.TryDequeue(out var leftover)) leftover.Item.IsDelivering = false;
            var stopped = _stoppedByUser || cancelled || _closing || Phase == AgentPhase.Error;
            // Con mensajes en cola el trabajo sigue: se avisa al acabar el último.
            if (!_stoppedByUser && !cancelled && !_closing && (Phase == AgentPhase.Error || Queue.Count == 0))
                NotifyAway(Phase == AgentPhase.Error ? "El trabajo se interrumpió" : run.Status is "paused" or "repeated" or "failed" ? "El trabajo está en pausa" : "Trabajo terminado", thread.Title);
            _stoppedByUser = false;
            // Siguiente prompt en cola: se envía solo si la ejecución terminó sin que el usuario la detuviera.
            if (!stopped && Queue.FirstOrDefault() is { } next) _dispatcher.TryEnqueue(() => _ = DeliverNowAsync(next));
        }
        return true;
    }

    /// <summary>Deshace todos los cambios en archivos desde el punto de control de la ejecución.</summary>
    private async Task UndoRunAsync(RunBlockItem block)
    {
        if (Ui is null || block.StartMessage?.Checkpoint is not { } checkpoint || _thread is not { } thread) return;
        if (IsRunning) { Ui.Notify("Espera a que termine la ejecución actual para deshacer.", true); return; }
        List<ConversationMessage> runMessages;
        bool laterRuns;
        lock (thread.Messages)
        {
            var start = thread.Messages.IndexOf(block.StartMessage);
            var following = thread.Messages.Skip(start + 1).ToList();
            var end = following.FindIndex(m => m.Role == "user" && !m.IsInternal && !m.IsSteer);
            runMessages = end < 0 ? following : following.Take(end).ToList();
            laterRuns = end >= 0;
        }
        IReadOnlyList<CheckpointChange> changes;
        try { changes = await Checkpoints.PreviewAsync(block.Workspace, checkpoint, block.StartMessage.CheckpointAfter, runMessages); }
        catch (Exception error) { Ui.Notify("No se pudo calcular qué deshacer: " + error.Message, true); return; }
        if (changes.Count == 0) { Ui.Notify("No hay cambios en archivos que deshacer desde esta ejecución."); return; }
        var reversibleCount = changes.Count(change => change.Kind != '!');
        if (reversibleCount == 0)
        {
            Ui.Notify(changes[0].Detail, true);
            return;
        }

        var list = string.Join('\n', changes.Take(15).Select(c => $"{c.Kind}  {c.Path} — {c.Detail}"));
        if (changes.Count > 15) list += $"\n… y {changes.Count - 15} más";
        var warning = checkpoint.StartsWith("git:", StringComparison.Ordinal)
            ? "\n\nLos archivos que cambiaron después de la ejecución aparecen como ! y se conservarán. El staging y las ramas no se tocan."
            : "\n\nSin Git solo se deshacen las ediciones hechas con las herramientas de archivos del agente (no los comandos de terminal).";
        if (laterRuns && !checkpoint.StartsWith("git:", StringComparison.Ordinal))
            warning += "\n\nHubo ejecuciones posteriores; solo se restauran archivos cuya huella aún coincide con el resultado de esta ejecución.";
        if (!await Ui.ConfirmAsync("↺ Deshacer ejecución", $"Se restaurarán {reversibleCount} archivos y se conservarán {changes.Count - reversibleCount} con cambios posteriores:\n\n{list}{warning}", "Deshacer"))
            return;
        try
        {
            var result = await Checkpoints.RestoreAsync(block.Workspace, checkpoint, block.StartMessage.CheckpointAfter, runMessages);
            block.StartMessage.CheckpointUndone = true;
            block.UpdateUndo();
            block.Steps.Add(new InfoStep($"↺ Ejecución deshecha: {result.Restored} archivos restaurados; {result.Preserved} cambios posteriores conservados.", true));
            if (_threadProjectId is { } projectId) PersistThread(projectId, thread);
            Ui.Notify($"Ejecución deshecha: {result.Restored} restaurados; {result.Preserved} cambios posteriores conservados.");
        }
        catch (Exception error) { Ui.Notify("No se pudo deshacer: " + error.Message, true); }
        await RefreshGitAsync();
    }

    private void NotifyAway(string title, string text)
    {
        if (_state.NotifyWhenAway) Ui?.NotifyAway(title, text);
    }

    private async Task ResetErrorPhaseAsync()
    {
        await Task.Delay(6000);
        if (!IsRunning && Phase == AgentPhase.Error) Phase = AgentPhase.Idle;
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        _cts?.Cancel();
        foreach (var approval in _pendingApprovals.ToList()) approval.Resolve(false);
        foreach (var question in _pendingQuestions.ToList()) question.Resolve(null);
    }

    private void SetThreadRunning(string id, bool running)
    {
        foreach (var node in Projects.SelectMany(p => p.Threads).Where(t => t.Id == id)) node.IsRunning = running;
    }

    private void UpdateElapsed()
    {
        var elapsed = _runWatch.Elapsed;
        ElapsedText = elapsed.TotalHours >= 1 ? elapsed.ToString(@"h\:mm\:ss") : elapsed.ToString(@"mm\:ss");
    }

    private void ResetRunCounters()
    {
        TokensPerSecondText = "— tok/s";
        ElapsedText = "00:00";
    }

    /// <summary>Confirmación en línea: pausa el hilo del motor hasta que el usuario decide.</summary>
    private Task<bool> ConfirmAsync(string title, string details)
    {
        var bridge = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Por la misma cola que el resto de eventos: la tarjeta aparece después de la píldora de la herramienta.
        Enqueue(() =>
        {
            var guardrail = title.StartsWith("guardrail:", StringComparison.Ordinal);
            var step = new ApprovalStep
            {
                Title = guardrail ? "Guardrail · " + title["guardrail:".Length..] : title,
                Details = details.Length > 6000 ? details[..6000] + "\n…" : details,
                IsGuardrail = guardrail
            };
            if (_block is null || _cts is null || _cts.IsCancellationRequested) { bridge.TrySetResult(false); return; }
            _block.Steps.Add(step);
            _pendingApprovals.Add(step);
            NotifyAway("Nexora necesita tu permiso", step.Title);
            Phase = AgentPhase.Waiting;
            ActivityText = guardrail ? "Guardrail: comando crítico pausado, esperando tu autorización" : "Esperando tu autorización";
            step.Completion.Task.ContinueWith(task =>
            {
                Post(() => _pendingApprovals.Remove(step));
                bridge.TrySetResult(task.Result);
            }, TaskScheduler.Default);
        });
        return bridge.Task;
    }

    /// <summary>Pregunta del agente (ask_user): pausa el hilo del motor hasta que el usuario responde u omite.</summary>
    private Task<string?> AskAsync(string question, IReadOnlyList<string> options, CancellationToken token)
    {
        var bridge = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() =>
        {
            if (_block is null || _cts is null || _cts.IsCancellationRequested) { bridge.TrySetResult(null); return; }
            var step = new QuestionStep(question, options);
            _block.Steps.Add(step);
            _pendingQuestions.Add(step);
            NotifyAway("Nexora tiene una pregunta", question);
            Phase = AgentPhase.Waiting;
            ActivityText = "El agente espera tu respuesta";
            // El límite de tiempo de la ejecución también cierra la pregunta.
            var limit = token.Register(() => Post(() => step.Resolve(null)));
            step.Completion.Task.ContinueWith(task =>
            {
                limit.Dispose();
                Post(() => _pendingQuestions.Remove(step));
                bridge.TrySetResult(task.Result);
            }, TaskScheduler.Default);
        });
        return bridge.Task;
    }

    private void OnUpdate(RunUpdate update)
    {
        var block = _block;
        if (block is null) return;
        switch (update.Phase)
        {
            case "terminal":
                if (update.ToolCallId is { } terminalCall) OnTerminalOutput(terminalCall, update.Text);
                break;
            case "waiting":
                Phase = AgentPhase.Reasoning;
                ActivityText = update.Text;
                CloseThink();
                _text = null;
                _turnChars = 0;
                _usageSeen = false;
                _turnWatch.Reset();
                break;
            case "reasoning":
                Phase = AgentPhase.Reasoning;
                ActivityText = "Razonando…";
                if (_think is null)
                {
                    _think = new ThinkStep();
                    block.Steps.Add(_think);
                }
                _think.Text += update.Text;
                CountTokens(update.Text);
                break;
            case "delta":
                CloseThink();
                if (_text is null)
                {
                    _text = new AssistantTextStep { IsStreaming = true };
                    block.Steps.Add(_text);
                    block.Recount();
                }
                _text.Text += update.Text;
                CountTokens(update.Text);
                ActivityText = "Redactando respuesta…";
                break;
            case "tool":
            {
                CloseThink();
                if (_text is not null) _text.IsStreaming = false;
                _text = null;
                var step = CreateToolStep(update.ToolCallId ?? Guid.NewGuid().ToString("N"), update.ToolName ?? "herramienta", update.Arguments);
                // La lista de tareas tiene su propia tarjeta: no se añade una fila por cada actualización.
                if (step.ToolName != "todo_write") block.Steps.Add(step);
                _liveTools[step.CallId] = step;
                Phase = PhaseFor(step);
                ActivityText = update.Text;
                block.Recount();
                break;
            }
            case "resume":
                if (update.ToolCallId is { } id && _liveTools.TryGetValue(id, out var resumed)) Phase = PhaseFor(resumed);
                ActivityText = update.Text;
                break;
            case "approval":
                Phase = AgentPhase.Waiting;
                break;
            case "retry":
                ActivityText = update.Text;
                break;
            case "compact-start":
                ActivityText = update.Text;
                break;
            case "compact":
                CloseThink();
                block.Steps.Add(new ThinkStep { Header = "🗜 " + update.Text, Text = update.Arguments ?? string.Empty, IsLive = false, IsExpanded = false });
                break;
            case "budget":
                // Límite de tokens detectado en un proveedor en la nube: se recuerda para las siguientes peticiones.
                if (update.Arguments?.Split(':') is [var providerId, var value] && int.TryParse(value, out var tokens))
                {
                    _state.TokenBudgetByProvider[providerId] = tokens;
                    SaveState();
                }
                ActivityText = update.Text;
                block.Steps.Add(new InfoStep(update.Text, false));
                break;
            case "message" when update.Message is { } message:
                if (message.Role == "assistant")
                {
                    CloseThink();
                    if (_text is not null)
                    {
                        _text.Text = message.Content.Trim();
                        _text.IsStreaming = false;
                        if (_text.Text.Length == 0) block.Steps.Remove(_text);
                    }
                    else if (!string.IsNullOrWhiteSpace(message.Content))
                        block.Steps.Add(new AssistantTextStep { Text = message.Content.Trim() });
                    _text = null;
                    if (!_usageSeen) SessionTokens += _turnChars / 4;
                    SpeakIfAuto(message.Content.Trim());
                    block.Recount();
                }
                else if (message.Role == "tool" && message.ToolCallId is { } callId && _liveTools.TryGetValue(callId, out var tool))
                {
                    CompleteToolStep(tool, message, block);
                    block.Recount();
                    Phase = AgentPhase.Reasoning;
                }
                break;
            case "status":
                if (update.Text is not ("Respuesta recibida" or "En ejecución"))
                    block.Steps.Add(new InfoStep(update.Text, update.Text == "Comprobación satisfactoria"));
                break;
        }
    }

    private void CloseThink()
    {
        if (_think is null) return;
        _think.IsLive = false;
        _think.IsExpanded = false;
        var words = _think.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        _think.Header = $"Pensamiento · {words} palabras";
        _think = null;
    }

    private void CountTokens(string fragment)
    {
        if (!_turnWatch.IsRunning) _turnWatch.Start();
        _turnChars += fragment.Length;
        var seconds = _turnWatch.Elapsed.TotalSeconds;
        if (seconds > 0.4) TokensPerSecondText = $"{_turnChars / 4.0 / seconds:0} tok/s";
    }

    private void OnUsage(int prompt, int completion)
    {
        _usageSeen = true;
        SessionTokens += prompt + completion;
        var seconds = _turnWatch.Elapsed.TotalSeconds;
        if (completion > 0 && seconds > 0.4) TokensPerSecondText = $"{completion / seconds:0} tok/s";
    }

    private void OnTerminalOutput(string callId, string text)
    {
        if (!_liveTools.TryGetValue(callId, out var step)) return;
        var output = step.Output + text;
        step.Output = output.Length > 20_000 ? output[^20_000..] : output;
        step.IsExpanded = true;
    }

    private static AgentPhase PhaseFor(ToolStep step) => step.Category switch
    {
        ToolCategory.Read => AgentPhase.Analyzing,
        ToolCategory.Edit => AgentPhase.Editing,
        ToolCategory.Mcp when IsReadLike(step.ToolName) => AgentPhase.Analyzing,
        _ => AgentPhase.Executing
    };

    private static bool IsReadLike(string name)
    {
        var tool = name.Split("__").Last();
        return tool.StartsWith("read", StringComparison.OrdinalIgnoreCase) || tool.StartsWith("list", StringComparison.OrdinalIgnoreCase)
            || tool.StartsWith("search", StringComparison.OrdinalIgnoreCase) || tool.StartsWith("get", StringComparison.OrdinalIgnoreCase)
            || tool.Contains("tree", StringComparison.OrdinalIgnoreCase);
    }

    private ToolStep CreateToolStep(string callId, string name, string? arguments)
    {
        var (display, category) = DescribeTool(name, arguments);
        return new ToolStep { CallId = callId, ToolName = name, Display = display, Category = category };
    }

    internal static (string Display, ToolCategory Category) DescribeTool(string name, string? arguments)
    {
        string Compact()
        {
            if (string.IsNullOrWhiteSpace(arguments)) return string.Empty;
            try
            {
                using var doc = JsonDocument.Parse(arguments);
                var text = JsonSerializer.Serialize(doc.RootElement);
                return text.Length <= 160 ? text : text[..160] + "…";
            }
            catch (JsonException) { return arguments.Length <= 160 ? arguments : arguments[..160] + "…"; }
        }
        string? Arg(string key)
        {
            try
            {
                using var doc = JsonDocument.Parse(arguments ?? "{}");
                return doc.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            }
            catch (JsonException) { return null; }
        }

        if (name.StartsWith("mcp__", StringComparison.Ordinal))
        {
            var parts = name.Split("__", 3);
            return ($"mcp:{(parts.Length > 1 ? parts[1] : "?")}/{(parts.Length > 2 ? parts[2] : "?")} {Compact()}", ToolCategory.Mcp);
        }
        return name switch
        {
            "terminal_run" => ($"{Arg("shell") ?? "pwsh"}> {Arg("command")}", ToolCategory.Execute),
            "workspace_run_check" => ($"check> {Arg("check")}", ToolCategory.Execute),
            "server_start" => ($"server> {Arg("command")}", ToolCategory.Execute),
            "project_detect" => ("project:detect", ToolCategory.Read),
            "subagent_run" => ($"subagentes> {DescribeSubagents(arguments)}", ToolCategory.Execute),
            "server_stop" or "server_logs" or "server_list" => ($"server:{name["server_".Length..]} {Compact()}", ToolCategory.Execute),
            "workspace_read_file" or "workspace_list_files" or "workspace_search" or "fs_regex_search" or "fs_tree"
                => ($"fs:{name.Replace("workspace_", string.Empty).Replace("fs_", string.Empty)} {Compact()}", ToolCategory.Read),
            "fs_glob" or "fs_read_many" => ($"fs:{name["fs_".Length..]} {Compact()}", ToolCategory.Read),
            "code_outline" or "code_find_symbol" => ($"code:{name["code_".Length..]} {Arg("path") ?? Arg("symbol")}", ToolCategory.Read),
            "git_inspect" => ($"git> {Arg("action")} {Arg("ref")} {Arg("path")}".TrimEnd(), ToolCategory.Read),
            "view_image" => ($"image> {Arg("path")}", ToolCategory.Read),
            "fs_manage" => ($"fs:{Arg("action")} {Arg("path")}{(Arg("destination") is { } to ? " → " + to : string.Empty)}", ToolCategory.Edit),
            "web_search" => ($"web> {Arg("query")}", ToolCategory.Read),
            "web_fetch" => ($"web> {Arg("url")}", ToolCategory.Read),
            "http_request" => ($"http> {Arg("method") ?? "GET"} {Arg("url")}", ToolCategory.Execute),
            "lab_start" => ($"laboratorio> MySQL {Arg("database")} {Arg("import")}".TrimEnd(), ToolCategory.Execute),
            "lab_sql" => ($"sql> {Arg("sql")}", ToolCategory.Execute),
            "panel_browser" => ($"navegador> {Arg("action")} {Arg("url")}".TrimEnd(), ToolCategory.Execute),
            "app_install" => ($"winget> {Arg("action")} {Arg("id") ?? Arg("query")}", ToolCategory.Execute),
            "android_app" => ($"android> {Arg("action")} {Arg("apk") ?? Arg("text") ?? Arg("key") ?? Arg("direction")}".TrimEnd(), ToolCategory.Execute),
            "app_list" => ($"aplicaciones> {Arg("action")} {Arg("query")}".TrimEnd(), ToolCategory.Read),
            "system_info" => ("sistema> estado del PC", ToolCategory.Read),
            "file_download" => ($"descarga> {Arg("url")} → {Arg("path")}", ToolCategory.Edit),
            "image_generate" => ($"imagen> {Arg("path")}", ToolCategory.Edit),
            "todo_write" => ("tareas", ToolCategory.Other),
            "ask_user" => ($"pregunta> {Arg("question")}", ToolCategory.Other),
            "skill_load" => ($"skill> {Arg("name")}", ToolCategory.Read),
            "workspace_write_file" or "workspace_edit_file" or "workspace_multi_edit" => ($"fs:{name.Replace("workspace_", string.Empty)} {{\"path\":\"{Arg("path")}\"}}", ToolCategory.Edit),
            "computer_screenshot" => ("escritorio> captura", ToolCategory.Read),
            "computer_open" => ($"escritorio> abrir {Arg("target")}", ToolCategory.Other),
            _ when name.StartsWith("computer_", StringComparison.Ordinal) => ($"desktop:{name["computer_".Length..]} {Compact()}", ToolCategory.Execute),
            _ when name.StartsWith("plan_", StringComparison.Ordinal) => ($"plan:{name["plan_".Length..]} {Compact()}", ToolCategory.Other),
            _ => ($"{name} {Compact()}", ToolCategory.Other)
        };
    }

    /// <summary>"2 · lmstudio/qwen3, openrouter" para la píldora de subagent_run.</summary>
    private static string DescribeSubagents(string? arguments)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments);
            if (!doc.RootElement.TryGetProperty("tasks", out var tasks) || tasks.ValueKind != JsonValueKind.Array) return "1 tarea";
            var who = tasks.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.Object).Select(t =>
                (t.TryGetProperty("provider", out var p) ? p.ToString() : "?")
                + (t.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String ? "/" + m.GetString() : string.Empty)).ToList();
            return $"{who.Count} · {string.Join(", ", who)}";
        }
        catch (JsonException) { return string.Empty; }
    }

    /// <summary>La ejecución empieza con la lista que quedó a medias más la petición nueva, sin esperar a que el modelo la envíe.</summary>
    private static void InheritTasks(RunBlockItem block, ConversationMessage? lastTodo, string request)
    {
        if (TaskBrief.Inherited(lastTodo, request) is not { } todo) return;
        var tasks = new TaskListCard();
        tasks.Update(todo, block.IsRunning);
        if (tasks.Lines.Count > 0) block.Tasks = tasks;
    }

    private void CompleteToolStep(ToolStep step, ConversationMessage message, RunBlockItem block)
    {
        step.IsRunning = false;
        step.Output = message.Content.Length > 20_000 ? message.Content[..20_000] + "\n… recortado …" : message.Content;
        step.Summary = message.ToolSummary ?? string.Empty;
        if (step.ToolName == "todo_write")
        {
            if (message.Content.StartsWith("Error", StringComparison.Ordinal)) return;
            var tasks = block.Tasks ?? new TaskListCard();
            tasks.Update(message.Content, block.IsRunning);
            if (tasks.Lines.Count > 0) block.Tasks = tasks;
            return;
        }
        step.Failed = message.Content.StartsWith("Error", StringComparison.Ordinal)
            || message.Content.StartsWith("Bloqueado", StringComparison.Ordinal)
            || message.Content.StartsWith("El usuario rechazó", StringComparison.Ordinal)
            || message.Content.StartsWith("Acción bloqueada", StringComparison.Ordinal)
            || message.ToolExitCode is not (null or 0)
            || (step.ToolName == "terminal_run" && message.Content.Contains("[código de salida ", StringComparison.Ordinal)
                && !message.Content.Contains("[código de salida 0 ", StringComparison.Ordinal));

        var edited = message.ToolChanged && message.ToolName is "workspace_write_file" or "workspace_edit_file" or "workspace_multi_edit";
        if (!edited || string.IsNullOrWhiteSpace(message.ToolTarget)) return;
        var lines = message.Content.Replace("\r\n", "\n").Split('\n');
        var diff = new StringBuilder();
        int added = 0, removed = 0;
        foreach (var line in lines)
        {
            if (line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal)) { diff.AppendLine(line); continue; }
            if (line.StartsWith('+')) { added++; diff.AppendLine(StripLineNumber(line)); }
            else if (line.StartsWith('-')) { removed++; diff.AppendLine(StripLineNumber(line)); }
        }
        var index = block.Steps.IndexOf(step);
        block.Steps.Insert(index + 1, new FileEditStep
        {
            Path = message.ToolTarget!, Diff = diff.ToString(), Added = added, Removed = removed,
            OpenAction = OpenFileEdit
        });
    }

    private static string StripLineNumber(string line)
    {
        // Formato del motor: "+12 texto" → "+ texto" con número conservado como prefijo visual.
        var space = line.IndexOf(' ');
        return space > 1 && int.TryParse(line[1..space], out var number) ? $"{line[0]}{number,5} {line[(space + 1)..]}" : line;
    }

    private static async Task<string> BuildAttachmentContextAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return string.Empty;
        var builder = new StringBuilder("\n\n").Append(AttachmentMarker).AppendLine();
        foreach (var path in paths)
        {
            var name = Path.GetFileName(path);
            builder.Append("### @").Append(name).Append(" (").Append(path).AppendLine(")");
            try
            {
                var info = new FileInfo(path);
                if (info.Length > 200_000) { builder.AppendLine("[archivo demasiado grande para adjuntarlo completo]"); continue; }
                var text = await File.ReadAllTextAsync(path);
                if (text.AsSpan(0, Math.Min(text.Length, 4096)).Contains('\0')) { builder.AppendLine("[archivo binario omitido]"); continue; }
                builder.AppendLine("```").AppendLine(text).AppendLine("```");
            }
            catch (Exception error) { builder.AppendLine($"[no se pudo leer: {error.Message}]"); }
        }
        return builder.ToString();
    }

    [RelayCommand]
    private async Task AttachFilesAsync()
    {
        if (Ui is null) return;
        foreach (var path in await Ui.PickFilesAsync())
        {
            if (AttachmentChip.IsImagePath(path)) { await AddImageFileAsync(path); continue; }
            if (!Attachments.Any(a => a.Path.Equals(path, StringComparison.OrdinalIgnoreCase))) Attachments.Add(new AttachmentChip(path));
        }
    }

    /// <summary>Imagen pegada desde el portapapeles (ya guardada como PNG en la carpeta de datos).</summary>
    internal void AddImage(string savedPath) => Attachments.Add(new AttachmentChip(savedPath));

    internal async Task AddImageFileAsync(string path)
    {
        try { AddImage(await Views.ImageImport.SaveFileAsync(path)); }
        catch (Exception error) { Ui?.Notify($"No se pudo adjuntar la imagen {Path.GetFileName(path)}: {error.Message}", true); }
    }

    [RelayCommand]
    private void RemoveAttachment(AttachmentChip? chip)
    {
        if (chip is not null) Attachments.Remove(chip);
    }
}



