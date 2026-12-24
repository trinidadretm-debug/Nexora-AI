using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace NexoraAI.ViewModels;

public abstract class TimelineItem : ObservableObject;

/// <summary>Tarjeta inicial minimalista: el agente está listo.</summary>
public sealed class WelcomeItem(string workspace, string provider) : TimelineItem
{
    public string Workspace { get; } = workspace;
    public string Provider { get; } = provider;
}

public sealed class UserMessageItem(string text, IReadOnlyList<string> attachments, DateTimeOffset time, IReadOnlyList<string>? images = null) : TimelineItem
{
    public string Text { get; } = text;
    public IReadOnlyList<string> Attachments { get; } = attachments;
    public bool HasAttachments => Attachments.Count > 0;
    public IReadOnlyList<ImageRef> Images { get; } = ImageRef.From(images ?? []);
    public bool HasImages => Images.Count > 0;
    public bool HasText => Text.Length > 0;
    public string Time { get; } = time.ToLocalTime().ToString("HH:mm");
}

/// <summary>Bloque colapsable que agrupa una ejecución autónoma.</summary>
public sealed partial class RunBlockItem : TimelineItem
{
    public ObservableCollection<StepItem> Steps { get; } = [];
    [ObservableProperty] private bool _isExpanded = true;
    [ObservableProperty] private string _header = "Ejecución autónoma";
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _canUndo;
    /// <summary>Lista de pasos de la ejecución; sigue visible aunque el bloque se pliegue.</summary>
    [ObservableProperty] private TaskListCard? _tasks;

    partial void OnIsRunningChanged(bool value)
    {
        if (!value) Tasks?.Stop();
    }

    /// <summary>Mensaje del usuario que inició la ejecución (guarda el punto de control).</summary>
    public Services.ConversationMessage? StartMessage { get; set; }
    public string Workspace { get; set; } = string.Empty;
    public Func<RunBlockItem, Task>? UndoAction { get; set; }

    public string Chevron => IsExpanded ? "^" : "˅";

    /// <summary>Los pasos solo se materializan cuando el bloque está desplegado (hilos largos abren mucho más rápido).</summary>
    public ObservableCollection<StepItem>? VisibleSteps => IsExpanded ? Steps : null;

    partial void OnIsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(Chevron));
        OnPropertyChanged(nameof(VisibleSteps));
    }

    [RelayCommand]
    private void Toggle() => IsExpanded = !IsExpanded;

    [RelayCommand]
    private Task UndoAsync() => UndoAction?.Invoke(this) ?? Task.CompletedTask;

    /// <summary>Se puede deshacer si hubo punto de control y la ejecución pudo cambiar archivos.</summary>
    public void UpdateUndo() => CanUndo = StartMessage is { Checkpoint: not null, CheckpointUndone: false }
        && Steps.Any(s => s is FileEditStep || s is ToolStep { Category: ToolCategory.Edit or ToolCategory.Execute or ToolCategory.Mcp });

    public void Recount()
    {
        var tools = Steps.Count(s => s is ToolStep or FileEditStep);
        var messages = Steps.Count(s => s is AssistantTextStep);
        Header = tools == 0 && messages == 0 ? (Steps.Any(s => s is ThinkStep) ? "Razonamiento del agente" : "Ejecución autónoma")
            : $"{tools} {(tools == 1 ? "llamada" : "llamadas")} a herramientas, {messages} {(messages == 1 ? "mensaje" : "mensajes")}";
    }
}

/// <summary>Un paso de la tarjeta de tareas.</summary>
public sealed partial class TaskLine : ObservableObject
{
    [ObservableProperty] private string _text = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActive), nameof(IsPending))]
    private bool _isDone;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActive), nameof(IsPending))]
    private bool _isCurrent;
    /// <summary>La ejecución sigue en marcha: solo entonces gira el círculo del paso actual.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActive), nameof(IsPending))]
    private bool _isLive;

    public bool IsActive => IsCurrent && IsLive && !IsDone;
    public bool IsPending => !IsDone && !IsActive;
}

/// <summary>Tarjeta con lo que va a hacer el agente y el avance de cada paso (todo_write). Se actualiza en el sitio.</summary>
public sealed partial class TaskListCard : ObservableObject
{
    [ObservableProperty] private string _intro = string.Empty;
    public ObservableCollection<TaskLine> Lines { get; } = [];

    /// <summary>Lee la salida de todo_write: una frase inicial opcional y una línea ☑, ▶ o ☐ por paso.</summary>
    public void Update(string output, bool live)
    {
        var rows = output.Replace("\r\n", "\n").Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
        var steps = rows.Where(row => row.Length > 2 && row[0] is '☑' or '▶' or '☐').ToList();
        if (steps.Count == 0) return;
        if (rows[0] != steps[0]) Intro = rows[0];
        while (Lines.Count > steps.Count) Lines.RemoveAt(Lines.Count - 1);
        while (Lines.Count < steps.Count) Lines.Add(new TaskLine());
        for (var i = 0; i < steps.Count; i++)
        {
            Lines[i].Text = steps[i][1..].Trim();
            Lines[i].IsDone = steps[i][0] == '☑';
            Lines[i].IsCurrent = steps[i][0] == '▶';
            Lines[i].IsLive = live;
        }
    }

    /// <summary>Petición que llega mientras el agente trabaja: aparece al final hasta que el modelo la reparta en pasos.</summary>
    public void Append(string? step)
    {
        if (step is not null && Lines.All(line => line.Text != step)) Lines.Add(new TaskLine { Text = step });
    }

    public void Stop()
    {
        foreach (var line in Lines) line.IsLive = false;
    }
}

public abstract class StepItem : ObservableObject;

/// <summary>Paso de razonamiento / respuesta del modelo (icono de cerebro).</summary>
public sealed partial class AssistantTextStep : StepItem
{
    [ObservableProperty] private string _text = string.Empty;
    [ObservableProperty] private bool _isStreaming;

    /// <summary>Primera línea breve como título del paso (en negrita); el resto es el cuerpo.</summary>
    public string Title { get; private set; } = string.Empty;
    public string Body { get; private set; } = string.Empty;
    public bool HasTitle => Title.Length > 0;

    partial void OnTextChanged(string value)
    {
        var text = value.TrimStart();
        var newline = text.IndexOf('\n');
        var first = (newline < 0 ? text : text[..newline]).Trim().TrimStart('#', ' ').Replace("**", string.Empty);
        if (newline > 0 && first.Length is > 0 and <= 90 && !first.StartsWith('-') && !first.StartsWith("```", StringComparison.Ordinal))
        {
            Title = first.TrimEnd(':', '.');
            Body = text[(newline + 1)..].Trim();
        }
        else
        {
            Title = string.Empty;
            Body = text.Trim();
        }
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Body));
        OnPropertyChanged(nameof(HasTitle));
    }
}

/// <summary>Respuesta final del agente, mostrada como tarjeta fuera del bloque de ejecución.</summary>
public sealed partial class AssistantFinalItem(string text, DateTimeOffset? time = null) : TimelineItem
{
    public string Text { get; } = text;
    /// <summary>Hora de la respuesta (solo en la ejecución en curso; al reabrir un hilo no se conoce).</summary>
    public string Time { get; } = time is { } t ? t.ToLocalTime().ToString("HH:mm") : string.Empty;
    public bool HasTime => Time.Length > 0;

    /// <summary>Se está leyendo en voz alta (cambia el icono del altavoz a detener).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SpeakGlyph), nameof(SpeakTip))]
    private bool _isSpeaking;

    public string SpeakGlyph => IsSpeaking ? "" : "";
    public string SpeakTip => IsSpeaking ? "Detener la lectura" : "Escuchar la respuesta";
}

/// <summary>Cajón de pensamiento en tiempo real (&lt;think&gt; / reasoning_content).</summary>
public sealed partial class ThinkStep : StepItem
{
    [ObservableProperty] private string _text = string.Empty;
    [ObservableProperty] private bool _isLive = true;
    [ObservableProperty] private bool _isExpanded = true;
    [ObservableProperty] private string _header = "Pensando…";

    [RelayCommand]
    private void Toggle() => IsExpanded = !IsExpanded;
}

public enum ToolCategory { Read, Edit, Execute, Mcp, Other }

/// <summary>Píldora desplegable de comando/herramienta con su salida real.</summary>
public sealed partial class ToolStep : StepItem
{
    public required string CallId { get; init; }
    public required string ToolName { get; init; }
    public required string Display { get; init; }
    public ToolCategory Category { get; init; }
    [ObservableProperty] private string _output = string.Empty;
    [ObservableProperty] private bool _isRunning = true;
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _failed;
    [ObservableProperty] private string _summary = string.Empty;

    [RelayCommand]
    private void Toggle() => IsExpanded = !IsExpanded;
}

/// <summary>Tarjeta compacta de archivo editado: abre el diff en el panel derecho.</summary>
public sealed partial class FileEditStep : StepItem
{
    public required string Path { get; init; }
    public string Diff { get; init; } = string.Empty;
    public int Added { get; init; }
    public int Removed { get; init; }
    public string Stats => $"+{Added} / -{Removed}";
    public Action<FileEditStep>? OpenAction { get; init; }

    [RelayCommand]
    private void Open() => OpenAction?.Invoke(this);
}

/// <summary>Tarjeta de autorización (Guardrail o confirmación por modo de autonomía). Pausa el hilo.</summary>
public sealed partial class ApprovalStep : StepItem
{
    public required string Title { get; init; }
    public required string Details { get; init; }
    public bool IsGuardrail { get; init; }
    public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    [ObservableProperty] private bool _isPending = true;
    [ObservableProperty] private string _resolution = string.Empty;

    [RelayCommand]
    private void Approve() => Resolve(true);

    [RelayCommand]
    private void Reject() => Resolve(false);

    public void Resolve(bool approved)
    {
        if (!IsPending) return;
        IsPending = false;
        Resolution = approved ? "✓ Ejecución autorizada" : "✕ Ejecución rechazada";
        Completion.TrySetResult(approved);
    }
}

public sealed partial class QuestionOption(string label, Action<string> select)
{
    public string Label { get; } = label;

    [RelayCommand]
    private void Select() => select(Label);
}

/// <summary>Pregunta del agente con respuestas sugeridas y texto libre.</summary>
public sealed partial class QuestionStep : StepItem
{
    public QuestionStep(string question, IReadOnlyList<string> options)
    {
        Question = question;
        Options = options.Select(option => new QuestionOption(option, Resolve)).ToList();
    }

    public string Question { get; }
    public IReadOnlyList<QuestionOption> Options { get; }
    public TaskCompletionSource<string?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    [ObservableProperty] private string _answer = string.Empty;
    [ObservableProperty] private bool _isPending = true;
    [ObservableProperty] private string _resolution = string.Empty;

    [RelayCommand]
    private void Send()
    {
        if (!string.IsNullOrWhiteSpace(Answer)) Resolve(Answer.Trim());
    }

    [RelayCommand]
    private void Skip() => Resolve(null);

    public void Resolve(string? answer)
    {
        if (!IsPending) return;
        IsPending = false;
        Resolution = answer is null ? "Sin respuesta" : "✓ " + answer;
        Completion.TrySetResult(answer);
    }
}

public sealed class InfoStep(string text, bool success) : StepItem
{
    public string Text { get; } = text;
    public bool Success { get; } = success;
}

/// <summary>Mensaje que el usuario entregó al agente en mitad de la ejecución.</summary>
public sealed class SteerStep(string text, IReadOnlyList<string> images) : StepItem
{
    public string Text { get; } = text;
    public IReadOnlyList<ImageRef> Images { get; } = ImageRef.From(images);
    public bool HasImages => Images.Count > 0;
    public bool HasText => Text.Length > 0;
}

public sealed class ErrorStep(string message) : StepItem
{
    public string Message { get; } = message;
}

