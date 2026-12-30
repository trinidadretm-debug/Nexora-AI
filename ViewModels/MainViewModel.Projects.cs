using CommunityToolkit.Mvvm.Input;
using NexoraAI.Data;
using NexoraAI.Services;

namespace NexoraAI.ViewModels;

public sealed partial class MainViewModel
{
    internal const string AttachmentMarker = "⁣<<adjuntos>>";
    private TaskConversation? _thread;
    private string? _threadProjectId;

    private void LoadProjects()
    {
        Projects.Clear();
        foreach (var record in _db.GetProjects())
        {
            var node = new ProjectNode(record);
            foreach (var thread in _db.GetThreads(record.Id)) node.Threads.Add(new ThreadNode(thread));
            if (record.Id == AppDatabase.GeneralProjectId && node.Threads.Count == 0) continue;
            Projects.Add(node);
        }
    }

    private ProjectNode EnsureGeneralProject()
    {
        var existing = Projects.FirstOrDefault(p => p.Id == AppDatabase.GeneralProjectId);
        if (existing is not null) return existing;
        var node = new ProjectNode(_db.AddProject(string.Empty));
        Projects.Add(node);
        return node;
    }

    private void ActivateProject(ProjectNode project, bool startNewThread)
    {
        foreach (var p in Projects) p.IsActive = p == project;
        ActiveProject = project;
        WorkspaceName = project.Path.Length == 0 ? "Sin proyecto" : project.Name;
        _state.WorkspacePath = project.Path;
        _state.SelectedProjectId = project.Id;
        SaveState();
        WatchWorkspace(project.Path);
        if (startNewThread) NewThread();
        _ = RefreshGitAsync();
        RefreshPlan();
        RefreshToolInventory();
        _ = Mcp.RestartForWorkspaceAsync(project.Path);
    }

    [RelayCommand]
    private async Task AddProjectAsync()
    {
        if (Ui is null) return;
        var folder = await Ui.PickFolderAsync();
        if (folder is null) return;
        var record = _db.AddProject(folder);
        var node = Projects.FirstOrDefault(p => p.Id == record.Id);
        if (node is null)
        {
            node = new ProjectNode(record);
            Projects.Insert(Projects.Count(p => p.Id != AppDatabase.GeneralProjectId), node);
        }
        if (IsRunning) { Ui.Notify("El proyecto se añadió. Podrás abrirlo cuando termine la ejecución actual."); return; }
        ActivateProject(node, startNewThread: true);
    }

    [RelayCommand]
    private void SelectProject(ProjectNode? project)
    {
        if (project is null || IsRunning || project == ActiveProject) return;
        ActivateProject(project, startNewThread: true);
    }

    [RelayCommand]
    private async Task RemoveProjectAsync(ProjectNode? project)
    {
        if (project is null || Ui is null || IsRunning) return;
        if (!await Ui.ConfirmAsync("Quitar proyecto", $"Se quitará «{project.Name}» y sus {project.Threads.Count} hilos del historial de Nexora. Los archivos de la carpeta no se modifican.", "Quitar"))
            return;
        foreach (var thread in project.Threads.Where(t => !t.IsDraft))
            try { _journal.DeleteTask(thread.Id); } catch { }
        _db.RemoveProject(project.Id);
        Projects.Remove(project);
        if (ActiveProject == project)
        {
            ActiveProject = null;
            _thread = null;
            WorkspaceName = "Sin proyecto";
            Branch = null;
            var next = Projects.FirstOrDefault();
            if (next is not null) ActivateProject(next, startNewThread: true);
            else
            {
                WatchWorkspace(null);
                _ = RefreshGitAsync();
                ShowWelcome();
            }
        }
    }

    [RelayCommand]
    private void NewThread()
    {
        if (IsRunning)
        {
            Ui?.Notify("Detén la ejecución actual (o espera a que termine) antes de abrir un hilo nuevo.");
            return;
        }
        _thread = null;
        _threadProjectId = null;
        RemoveDraftThreads();
        foreach (var node in Projects.SelectMany(p => p.Threads)) node.IsActive = false;
        // El hilo aparece en la barra lateral desde ya; se guarda al enviar el primer mensaje.
        if (ActiveProject is { } project)
        {
            project.Threads.Insert(0, new ThreadNode(new ThreadRecord(Guid.NewGuid().ToString("N"), project.Id, "Nuevo hilo", DateTimeOffset.Now))
            {
                IsActive = true,
                IsDraft = true
            });
            project.IsExpanded = true;
        }
        _state.SelectedTaskId = null;
        SaveState();
        ShowWelcome();
        ResetRunCounters();
    }

    private void RemoveDraftThreads()
    {
        foreach (var project in Projects)
            foreach (var draft in project.Threads.Where(t => t.IsDraft).ToList())
                project.Threads.Remove(draft);
    }

    /// <summary>Hilo borrador del proyecto (creado con «Nuevo hilo»), cuyo id se usa al guardar el primer mensaje.</summary>
    private ThreadNode? DraftThreadFor(string projectId) =>
        Projects.FirstOrDefault(p => p.Id == projectId)?.Threads.FirstOrDefault(t => t.IsDraft);

    [RelayCommand]
    private void OpenThread(ThreadNode? node)
    {
        if (node is null) return;
        if (node.IsDraft)
        {
            if (_thread is not null && !IsRunning) NewThread();
            return;
        }
        // Recargar el hilo en curso sustituiría la línea de tiempo y la ejecución dejaría de verse.
        if (IsRunning && node.Id == _thread?.Id) return;
        if (IsRunning)
        {
            Ui?.Notify("Detén la ejecución actual antes de cambiar de hilo.");
            return;
        }
        var conversation = _db.LoadThread(node.Id);
        if (conversation is null) return;
        var project = Projects.FirstOrDefault(p => p.Id == node.ProjectId);
        if (project is not null && project != ActiveProject) ActivateProject(project, startNewThread: false);
        RemoveDraftThreads();
        _thread = conversation;
        _threadProjectId = node.ProjectId;
        foreach (var other in Projects.SelectMany(p => p.Threads)) other.IsActive = other.Id == node.Id;
        _state.SelectedTaskId = node.Id;
        SaveState();
        RebuildTimeline(conversation);
        ResetRunCounters();
    }

    [RelayCommand]
    private async Task DeleteThreadAsync(ThreadNode? node)
    {
        if (node is null || Ui is null) return;
        if (node.IsDraft)
        {
            Projects.FirstOrDefault(p => p.Id == node.ProjectId)?.Threads.Remove(node);
            return;
        }
        if (IsRunning && node.Id == _thread?.Id) return;
        if (!await Ui.ConfirmAsync("Eliminar hilo", $"Se eliminará «{node.Title}» y su historial. Esta acción no se puede deshacer.", "Eliminar"))
            return;
        _db.DeleteThread(node.Id);
        try { _journal.DeleteTask(node.Id); } catch { }
        Projects.FirstOrDefault(p => p.Id == node.ProjectId)?.Threads.Remove(node);
        if (_thread?.Id == node.Id) NewThread();
    }

    private void ShowWelcome()
    {
        Timeline.Clear();
        var workspace = ActiveProject is { Path.Length: > 0 } project ? project.Path : "Abre una carpeta de proyecto con el botón de la barra lateral";
        Timeline.Add(new WelcomeItem(workspace, ProviderName));
    }

    /// <summary>Guarda el hilo (llamado también desde el hilo del motor) y actualiza su nodo en el árbol.</summary>
    private long PersistThread(string projectId, TaskConversation thread)
    {
        var size = _db.SaveThread(projectId, thread);
        Post(() =>
        {
            var project = Projects.FirstOrDefault(p => p.Id == projectId);
            if (project is null) return;
            var node = project.Threads.FirstOrDefault(t => t.Id == thread.Id);
            if (node is { IsDraft: true })
            {
                node.IsDraft = false;
                node.Title = thread.Title;
                node.UpdatedAt = thread.UpdatedAt;
                foreach (var other in Projects.SelectMany(p => p.Threads)) other.IsActive = other == node;
            }
            else if (node is null)
            {
                node = new ThreadNode(new ThreadRecord(thread.Id, projectId, thread.Title, thread.UpdatedAt)) { IsActive = true };
                foreach (var other in Projects.SelectMany(p => p.Threads)) other.IsActive = false;
                project.Threads.Insert(0, node);
                project.IsExpanded = true;
            }
            else
            {
                node.Title = thread.Title;
                node.UpdatedAt = thread.UpdatedAt;
                var index = project.Threads.IndexOf(node);
                if (index > 0) project.Threads.Move(index, 0);
            }
        });
        return size;
    }

    private void RebuildTimeline(TaskConversation conversation)
    {
        Timeline.Clear();
        RunBlockItem? block = null;
        ConversationMessage? lastUser = null, lastTodo = null;
        var calls = new Dictionary<string, ToolStep>();
        List<ConversationMessage> messages;
        lock (conversation.Messages) messages = conversation.Messages.ToList();
        foreach (var message in messages)
        {
            if (message.IsInternal) continue;
            if (message.Role == "user" && message.IsSteer && block is not null)
            {
                var steer = CreateUserItem(message);
                block.Steps.Add(new SteerStep(steer.Text, message.Images ?? []));
                block.Tasks?.Append(TaskBrief.RequestStep(steer.Text));
                continue;
            }
            if (message.Role == "user")
            {
                Timeline.Add(CreateUserItem(message));
                block = null;
                lastUser = message;
                continue;
            }
            if (block is null)
            {
                block = new RunBlockItem { StartMessage = lastUser, Workspace = ActiveProject?.Path ?? string.Empty, UndoAction = UndoRunAsync };
                InheritTasks(block, lastTodo, lastUser?.Content ?? string.Empty);
                Timeline.Add(block);
            }
            if (message.Role == "assistant")
            {
                if (!string.IsNullOrWhiteSpace(message.Content)) block.Steps.Add(new AssistantTextStep { Text = message.Content.Trim() });
                foreach (var call in message.ToolCalls ?? [])
                {
                    var step = CreateToolStep(call.Id, call.Function.Name, call.Function.Arguments);
                    step.IsRunning = false;
                    if (step.ToolName != "todo_write") block.Steps.Add(step);
                    calls[call.Id] = step;
                }
            }
            else if (message.Role == "tool" && message.ToolCallId is { } id && calls.TryGetValue(id, out var tool))
            {
                CompleteToolStep(tool, message, block);
                lastTodo = TaskBrief.LastTodo([message]) ?? lastTodo;
            }
        }
        var blocks = Timeline.OfType<RunBlockItem>().ToList();
        foreach (var item in blocks)
        {
            PromoteFinalAnswer(item);
            item.Recount();
            item.UpdateUndo();
            item.IsExpanded = item == blocks[^1];
        }
        if (Timeline.Count == 0) ShowWelcome();
    }

    /// <summary>La última respuesta de texto de una ejecución se muestra como tarjeta fuera del bloque.</summary>
    private void PromoteFinalAnswer(RunBlockItem block, DateTimeOffset? time = null)
    {
        // La respuesta final puede ir seguida de líneas de estado ("Comprobación satisfactoria").
        var tail = block.Steps.Reverse().TakeWhile(s => s is InfoStep).Count();
        var position = block.Steps.Count - tail - 1;
        if (position < 0 || block.Steps[position] is not AssistantTextStep { Text.Length: > 0 } last) return;
        block.Steps.RemoveAt(position);
        var index = Timeline.IndexOf(block);
        if (index < 0) return;
        Timeline.Insert(index + 1, new AssistantFinalItem(last.Text, time));
        if (block.Steps.Count == 0 && block.Tasks is null) Timeline.Remove(block);
    }

    private static UserMessageItem CreateUserItem(ConversationMessage message)
    {
        var content = message.Content;
        var names = new List<string>();
        var marker = content.IndexOf(AttachmentMarker, StringComparison.Ordinal);
        if (marker >= 0)
        {
            foreach (var line in content[marker..].Split('\n'))
                if (line.StartsWith("### @", StringComparison.Ordinal)) names.Add(line[4..].Split(" (")[0].Trim());
            content = content[..marker].TrimEnd();
        }
        return new UserMessageItem(content, names, message.CreatedAt, message.Images);
    }

    private static string MakeTitle(string prompt)
    {
        var line = prompt.ReplaceLineEndings(" ").Trim();
        return line.Length <= 48 ? line : line[..47].TrimEnd() + "…";
    }
}


