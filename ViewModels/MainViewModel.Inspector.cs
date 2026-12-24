using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NexoraAI.Agent;
using NexoraAI.Services;

namespace NexoraAI.ViewModels;

public sealed partial class MainViewModel
{
    public ObservableCollection<GitFileItem> UnstagedFiles { get; } = [];
    public ObservableCollection<GitFileItem> StagedFiles { get; } = [];
    public ObservableCollection<DiffLine> DiffLines { get; } = [];
    public ObservableCollection<PlanItemViewModel> PlanItems { get; } = [];
    public ObservableCollection<ToolInventoryItem> ToolInventory { get; } = [];

    [ObservableProperty] private bool _isGitRepo;
    [ObservableProperty] private string _gitMessage = "Abre un proyecto para ver sus cambios.";
    [ObservableProperty] private int _gitAdded;
    [ObservableProperty] private int _gitRemoved;
    [ObservableProperty] private string _gitWorkspacePath = "Sin carpeta seleccionada";
    [ObservableProperty] private string _gitRefreshText = string.Empty;
    [ObservableProperty] private GitFileItem? _selectedGitFile;
    [ObservableProperty] private string? _diffTitle;
    [ObservableProperty] private bool _diffFromAgent;
    [ObservableProperty] private string _commitMessage = string.Empty;
    [ObservableProperty] private string _newPlanText = string.Empty;
    [ObservableProperty] private string _toolSummary = string.Empty;

    private FileSystemWatcher? _gitWatcher;
    private CancellationTokenSource? _gitRefreshDebounce;
    private readonly object _gitWatcherGate = new();
    private string? _watchedWorkspace;
    private int _gitRefreshGeneration;

    private static readonly HashSet<string> GitWatchIgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "bin", "obj", ".vs", ".idea", ".cache", "dist", "build", ".turbo", "coverage", ".next", ".nuxt", ".output"
    };

    public bool HasDiff => !string.IsNullOrEmpty(DiffTitle);
    public bool HasSelectedGitFile => SelectedGitFile is not null;
    public string AcceptLabel => SelectedGitFile?.Staged == true ? "− Quitar" : "✓ Aceptar";
    partial void OnDiffTitleChanged(string? value) => OnPropertyChanged(nameof(HasDiff));

    public string UnstagedHeader => $"SIN PREPARAR ({UnstagedFiles.Count})";
    public string StagedHeader => $"PREPARADOS ({StagedFiles.Count})";
    public string PlanSummary => PlanItems.Count == 0 ? "Sin fases" : $"{PlanItems.Count(p => p.IsDone)} de {PlanItems.Count} fases completadas";

    // ------------------------------------------------------------------ Git

    [RelayCommand]
    private async Task RefreshGitAsync()
    {
        var workspace = ActiveProject?.Path;
        var selected = SelectedGitFile?.Path;
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace))
        {
            Branch = null;
            IsGitRepo = false;
            GitMessage = string.IsNullOrWhiteSpace(workspace) ? "Abre un proyecto para ver sus cambios." : "La carpeta del proyecto ya no existe.";
            GitWorkspacePath = string.IsNullOrWhiteSpace(workspace) ? "Sin carpeta seleccionada" : Path.GetFullPath(workspace);
            GitRefreshText = string.IsNullOrWhiteSpace(workspace) ? string.Empty : "Carpeta no disponible";
            ClearGit();
            return;
        }
        var generation = Interlocked.Increment(ref _gitRefreshGeneration);
        GitWorkspacePath = Path.GetFullPath(workspace);
        GitRefreshText = "Actualizando…";
        bool IsCurrent() => generation == Volatile.Read(ref _gitRefreshGeneration)
            && string.Equals(ActiveProject?.Path, workspace, StringComparison.OrdinalIgnoreCase);
        try
        {
            var branch = await GitService.BranchAsync(workspace, _lifetime.Token);
            if (!IsCurrent()) return;
            Branch = branch;
            IsGitRepo = branch is not null;
            if (!IsGitRepo)
            {
                GitMessage = "Esta carpeta no contiene un repositorio Git.";
                GitRefreshText = "Sin Git";
                ClearGit();
                return;
            }

            var snapshot = await GitInspector.ReadAsync(workspace, _lifetime.Token);
            if (!IsCurrent()) return;
            Branch = snapshot.Branch;
            UnstagedFiles.Clear();
            StagedFiles.Clear();
            foreach (var file in snapshot.Files)
                (file.Staged ? StagedFiles : UnstagedFiles).Add(new GitFileItem(file.Path, file.Code, file.Staged, file.Added, file.Removed, file.PreviousPath));
            GitAdded = snapshot.Files.Sum(f => f.Added ?? 0);
            GitRemoved = snapshot.Files.Sum(f => f.Removed ?? 0);
            GitMessage = snapshot.Files.Count == 0 ? "Árbol de trabajo limpio." : string.Empty;
            GitRefreshText = "En vivo · " + DateTime.Now.ToString("HH:mm:ss");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!IsCurrent()) return;
            GitMessage = "Git: " + error.Message;
            GitRefreshText = "Error al actualizar";
        }
        OnPropertyChanged(nameof(UnstagedHeader));
        OnPropertyChanged(nameof(StagedHeader));
        if (!DiffFromAgent)
        {
            var again = UnstagedFiles.Concat(StagedFiles).FirstOrDefault(f => f.Path == selected);
            if (again is not null) SelectedGitFile = again;
            else if (selected is not null) { SelectedGitFile = null; DiffLines.Clear(); DiffTitle = null; }
        }
    }

    internal void WatchWorkspace(string? workspace)
    {
        var normalized = string.IsNullOrWhiteSpace(workspace) ? null : Path.GetFullPath(workspace);
        if (string.Equals(_watchedWorkspace, normalized, StringComparison.OrdinalIgnoreCase)) return;
        _watchedWorkspace = normalized;
        _gitWatcher?.Dispose();
        _gitWatcher = null;
        lock (_gitWatcherGate)
        {
            _gitRefreshDebounce?.Cancel();
            _gitRefreshDebounce?.Dispose();
            _gitRefreshDebounce = null;
        }

        UnstagedFiles.Clear();
        StagedFiles.Clear();
        SelectedGitFile = null;
        Branch = null;
        IsGitRepo = false;
        GitAdded = GitRemoved = 0;
        GitWorkspacePath = normalized ?? "Sin carpeta seleccionada";
        GitRefreshText = normalized is null ? string.Empty : "Conectando…";
        GitMessage = normalized is null ? "Abre un proyecto para ver sus cambios." : string.Empty;
        OnPropertyChanged(nameof(UnstagedHeader));
        OnPropertyChanged(nameof(StagedHeader));

        if (normalized is null || !Directory.Exists(normalized)) return;
        try
        {
            var watcher = new FileSystemWatcher(normalized)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            watcher.Changed += (_, e) => OnWorkspaceFileChanged(normalized, e.FullPath);
            watcher.Created += (_, e) => OnWorkspaceFileChanged(normalized, e.FullPath);
            watcher.Deleted += (_, e) => OnWorkspaceFileChanged(normalized, e.FullPath);
            watcher.Renamed += (_, e) => OnWorkspaceFileChanged(normalized, e.FullPath);
            watcher.Error += (_, _) => ScheduleGitRefresh(normalized);
            watcher.EnableRaisingEvents = true;
            _gitWatcher = watcher;
        }
        catch (Exception error)
        {
            GitRefreshText = "Actualización manual";
            GitMessage = "No se pudo vigilar la carpeta: " + error.Message;
        }
    }

    private void OnWorkspaceFileChanged(string workspace, string fullPath)
    {
        string relative;
        try { relative = Path.GetRelativePath(workspace, fullPath); }
        catch (ArgumentException) { return; }
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return;
        var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(GitWatchIgnoredDirectories.Contains)) return;
        if (Array.FindIndex(parts, part => part.Equals(".git", StringComparison.OrdinalIgnoreCase)) is var gitIndex and >= 0)
        {
            var gitPath = parts.Skip(gitIndex + 1).ToArray();
            if (gitPath.Length == 0 || !(gitPath[0].Equals("HEAD", StringComparison.OrdinalIgnoreCase)
                || gitPath[0].Equals("index", StringComparison.OrdinalIgnoreCase)
                || gitPath[0].Equals("index.lock", StringComparison.OrdinalIgnoreCase)
                || gitPath[0].Equals("packed-refs", StringComparison.OrdinalIgnoreCase)
                || gitPath[0].Equals("refs", StringComparison.OrdinalIgnoreCase))) return;
        }
        ScheduleGitRefresh(workspace);
    }

    private void ScheduleGitRefresh(string workspace)
    {
        CancellationToken token;
        lock (_gitWatcherGate)
        {
            _gitRefreshDebounce?.Cancel();
            _gitRefreshDebounce?.Dispose();
            _gitRefreshDebounce = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            token = _gitRefreshDebounce.Token;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(500, token);
                Post(() =>
                {
                    if (!_lifetime.IsCancellationRequested && string.Equals(_watchedWorkspace, workspace, StringComparison.OrdinalIgnoreCase))
                        _ = RefreshGitAsync();
                });
            }
            catch (OperationCanceledException) { }
        });
    }

    internal void StopWorkspaceWatch()
    {
        _gitWatcher?.Dispose();
        _gitWatcher = null;
        lock (_gitWatcherGate)
        {
            _gitRefreshDebounce?.Cancel();
            _gitRefreshDebounce?.Dispose();
            _gitRefreshDebounce = null;
        }
    }

    private void ClearGit()
    {
        UnstagedFiles.Clear();
        StagedFiles.Clear();
        DiffLines.Clear();
        DiffTitle = null;
        GitAdded = GitRemoved = 0;
        OnPropertyChanged(nameof(UnstagedHeader));
        OnPropertyChanged(nameof(StagedHeader));
    }

    partial void OnSelectedGitFileChanged(GitFileItem? value)
    {
        OnPropertyChanged(nameof(HasSelectedGitFile));
        OnPropertyChanged(nameof(AcceptLabel));
        if (value is null) return;
        _ = LoadDiffAsync(value);
    }

    private async Task LoadDiffAsync(GitFileItem file)
    {
        var workspace = ActiveProject?.Path;
        if (string.IsNullOrWhiteSpace(workspace)) return;
        DiffFromAgent = false;
        DiffTitle = file.FileName;
        string diff;
        try { diff = await GitService.DiffAsync(workspace, file.Path, file.Staged, file.Code == '?', _lifetime.Token); }
        catch (OperationCanceledException) { return; }
        catch (Exception error) { diff = "No se pudo leer la diferencia: " + error.Message; }
        if (SelectedGitFile != file) return;
        DiffLines.Clear();
        foreach (var line in DiffLine.Parse(diff)) DiffLines.Add(line);
    }

    private void OpenFileEdit(FileEditStep step)
    {
        Ui?.ShowInspectorTab(0);
        var normalized = step.Path.Replace('\\', '/');
        var match = UnstagedFiles.Concat(StagedFiles).FirstOrDefault(f => f.Path.Equals(normalized, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            SelectedGitFile = null;
            SelectedGitFile = match;
            return;
        }
        SelectedGitFile = null;
        DiffFromAgent = true;
        DiffTitle = Path.GetFileName(step.Path) + " · cambio del agente";
        DiffLines.Clear();
        foreach (var line in DiffLine.Parse(step.Diff)) DiffLines.Add(line);
    }

    [RelayCommand]
    private async Task StageAllAsync()
    {
        if (ActiveProject?.Path is not { Length: > 0 } workspace) return;
        var result = await GitService.StageAsync(workspace, null);
        if (!result.Ok) Ui?.Notify(result.Error.Trim(), true);
        await RefreshGitAsync();
    }

    [RelayCommand]
    private async Task AcceptFileAsync()
    {
        if (SelectedGitFile is not { } file || ActiveProject?.Path is not { Length: > 0 } workspace) return;
        var result = file.Staged ? await GitService.UnstageAsync(workspace, file.Path, file.PreviousPath) : await GitService.StageAsync(workspace, file.Path);
        if (!result.Ok) Ui?.Notify(result.Error.Trim(), true);
        await RefreshGitAsync();
    }

    [RelayCommand]
    private async Task RevertFileAsync()
    {
        if (SelectedGitFile is not { } file || ActiveProject?.Path is not { Length: > 0 } workspace || Ui is null) return;
        var detail = file.Code is '?' or 'A'
            ? $"«{file.Path}» es un archivo nuevo: se enviará a la Papelera de reciclaje."
            : file.Code == 'R' && file.PreviousPath is { } previous
            ? $"«{previous}» volverá a su versión de HEAD y «{file.Path}» se enviará a la Papelera de reciclaje."
            : $"Se descartarán todos los cambios de «{file.Path}» y volverá a la versión de HEAD. Esta acción no se puede deshacer desde Nexora.";
        if (!await Ui.ConfirmAsync("Revertir archivo", detail, "Revertir")) return;
        try
        {
            var result = await GitService.RevertAsync(workspace, file.Path, file.Code, file.PreviousPath);
            if (!result.Ok) Ui.Notify(result.Error.Trim(), true);
        }
        catch (Exception error) { Ui.Notify(error.Message, true); }
        SelectedGitFile = null;
        DiffLines.Clear();
        DiffTitle = null;
        await RefreshGitAsync();
    }

    [RelayCommand]
    private async Task CommitAsync()
    {
        if (ActiveProject?.Path is not { Length: > 0 } workspace || Ui is null) return;
        var message = CommitMessage.Trim();
        if (message.Length == 0) { Ui.Notify("Escribe un mensaje para el commit.", true); return; }
        if (StagedFiles.Count == 0)
        {
            if (UnstagedFiles.Count == 0) { Ui.Notify("No hay cambios para confirmar."); return; }
            if (!await Ui.ConfirmAsync("Confirmar commit", $"No hay archivos preparados. ¿Preparar los {UnstagedFiles.Count} cambios y confirmar?", "Preparar y confirmar")) return;
            var staged = await GitService.StageAsync(workspace, null);
            if (!staged.Ok) { Ui.Notify(staged.Error.Trim(), true); return; }
        }
        var result = await GitService.CommitAsync(workspace, message);
        if (result.Ok)
        {
            CommitMessage = string.Empty;
            Ui.Notify(result.Output.Split('\n').FirstOrDefault()?.Trim() ?? "Commit creado.");
        }
        else Ui.Notify((result.Error + result.Output).Trim(), true);
        await RefreshGitAsync();
    }

    // ------------------------------------------------------------------ Plan

    private void RefreshPlan()
    {
        PlanItems.Clear();
        if (ActiveProject is { } project)
            foreach (var item in _db.GetPlan(project.Id))
                PlanItems.Add(new PlanItemViewModel(item, OnPlanToggled));
        OnPropertyChanged(nameof(PlanSummary));
    }

    private void OnPlanToggled(PlanItemViewModel item, bool done)
    {
        _db.SetPlanDone(item.Id, done);
        OnPropertyChanged(nameof(PlanSummary));
    }

    [RelayCommand]
    private void AddPlanItem()
    {
        var text = NewPlanText.Trim();
        if (text.Length == 0) return;
        var project = ActiveProject ?? EnsureGeneralProject();
        if (ActiveProject is null) ActivateProject(project, startNewThread: false);
        _db.AddPlan(project.Id, text);
        NewPlanText = string.Empty;
        RefreshPlan();
    }

    [RelayCommand]
    private void DeletePlanItem(PlanItemViewModel? item)
    {
        if (item is null) return;
        _db.DeletePlan(item.Id);
        RefreshPlan();
    }

    [RelayCommand]
    private void ClearCompletedPlan()
    {
        if (ActiveProject is null) return;
        _db.ClearCompletedPlan(ActiveProject.Id);
        RefreshPlan();
    }

    // ------------------------------------------------------------------ Inventario de herramientas

    public void RefreshToolInventory()
    {
        ToolInventory.Clear();
        var settings = Snapshot(ActiveProject?.Path ?? string.Empty);
        var definitions = _tools.GetToolDefinitions(settings);
        foreach (var definition in definitions)
        {
            var function = definition.GetProperty("function");
            var name = function.GetProperty("name").GetString() ?? string.Empty;
            var description = function.TryGetProperty("description", out var d) ? d.GetString() ?? string.Empty : string.Empty;
            if (name.StartsWith("mcp__", StringComparison.Ordinal))
            {
                var parts = name.Split("__", 3);
                ToolInventory.Add(new ToolInventoryItem($"MCP · {parts[1]}", parts.Length > 2 ? parts[2] : name,
                    description.StartsWith('[') && description.IndexOf(']') is var end and > 0 ? description[(end + 1)..].Trim() : description, true));
            }
            else
            {
                var group = name switch
                {
                    "terminal_run" or "app_install" or "app_list" or "system_info" or "android_app" or "lab_start" or "lab_sql" => "Nativas · Terminal",
                    _ when name.StartsWith("computer_", StringComparison.Ordinal) => "Nativas · Computer Use",
                    _ when name.StartsWith("plan_", StringComparison.Ordinal) => "Nativas · Plan",
                    "web_search" or "web_fetch" or "http_request" or "panel_browser" or "file_download" => "Nativas · Web",
                    "todo_write" or "ask_user" or "skill_load" or "subagent_run" => "Nativas · Trabajo",
                    _ when name.StartsWith("code_", StringComparison.Ordinal) || name is "git_inspect" or "project_detect" => "Nativas · Código",
                    _ when name.StartsWith("server_", StringComparison.Ordinal) => "Nativas · Servidores",
                    _ => "Nativas · Sistema de archivos"
                };
                ToolInventory.Add(new ToolInventoryItem(group, name, description, false));
            }
        }
        var mcp = ToolInventory.Count(t => t.IsMcp);
        ToolSummary = $"{ToolInventory.Count} herramientas activas · {mcp} MCP · {ToolInventory.Count - mcp} nativas";
    }
}

