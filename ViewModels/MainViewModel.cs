using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using NexoraAI.Agent;
using NexoraAI.ComputerUse;
using NexoraAI.Data;
using NexoraAI.Services;
using NexoraAI.Telemetry;

namespace NexoraAI.ViewModels;

/// <summary>Servicios de interfaz que el ViewModel solicita a la vista (diálogos, selectores, tema).</summary>
public interface IUiServices
{
    Task<string?> PickFolderAsync();
    Task<IReadOnlyList<string>> PickFilesAsync();
    Task<bool> ConfirmAsync(string title, string message, string primaryText);
    Task ShowCapabilitiesAsync(int tab = 0);
    Task ShowAddMcpServerAsync();
    void ApplyTheme(string theme);
    void ShowInspectorTab(int index);
    void Notify(string message, bool isError = false);
    /// <summary>Aviso de Windows, solo si la ventana no está delante.</summary>
    void NotifyAway(string title, string message);
}

public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly DispatcherQueue _dispatcher;
    private readonly AppDatabase _db = new(AppStateStore.DataDirectory);
    private readonly ChatCompletionClient _chat = new(new HttpClient { Timeout = Timeout.InfiniteTimeSpan });
    private readonly DesktopAutomationService _desktop = new();
    private readonly AgentToolService _tools;
    private readonly AgentEngine _engine;
    private readonly RunJournal _journal = new(AppStateStore.DataDirectory);
    private readonly TerminalTool _terminal = new();
    private readonly ServerTool _servers = new();
    private readonly AndroidTool _android = new();
    private readonly PlanTools _planTools;
    private readonly ModelCatalogClient _catalog = new();
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _modelLoad;
    private HardwareMonitor? _hardware;
    private AppState _state = new();
    private bool _initialized;

    /// <summary>Herramienta del navegador integrado; la página le entrega su WebView2 al cargarse.</summary>
    public BrowserTools BrowserTools { get; } = new();

    public MainViewModel()
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        Mcp = new McpManager(Post);
        _planTools = new PlanTools(_db, () => ActiveProject?.Id);
        _tools = new AgentToolService(_desktop);
        _tools.Extensions.Add(new FileSearchTools());
        _tools.Extensions.Add(new CodeTools());
        _tools.Extensions.Add(new DesktopTools(_desktop));
        _tools.Extensions.Add(new SessionTools(AskAsync));
        _tools.Extensions.Add(new WebTools());
        _tools.Extensions.Add(BrowserTools);
        _tools.Extensions.Add(new InstallTools());
        _tools.Extensions.Add(new SystemTools());
        _tools.Extensions.Add(_android);
        _tools.Extensions.Add(new ImageTools());
        _tools.Extensions.Add(new ProjectInspector());
        _tools.Extensions.Add(_terminal);
        _tools.Extensions.Add(_servers);
        BrowserTools.LocalSite = _servers.LocalSite;
        // Por si Nexora se cierra sin pasar por DisposeAsync: no dejar servidores huérfanos.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { _servers.StopAll(); _android.Dispose(); };
        _tools.Extensions.Add(_planTools);
        _tools.Extensions.Add(Mcp);
        // Subagentes: usan el mismo motor y las mismas herramientas con otro proveedor o modelo.
        var subagents = new SubagentTool(_chat, _tools, _journal);
        _tools.Extensions.Add(subagents);
        _engine = new AgentEngine(_chat, _tools, _journal);

        _chat.UsageReported += (prompt, completion) => Enqueue(() => OnUsage(prompt, completion));
        _terminal.LiveOutput += (id, text) => Enqueue(new RunUpdate("terminal", text, ToolCallId: id));
        subagents.LiveOutput += (id, text) => Enqueue(new RunUpdate("terminal", text, ToolCallId: id));
        _planTools.PlanChanged += () => Post(RefreshPlan);
        Mcp.InventoryChanged += RefreshToolInventory;

        InitializePanels();
        _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _elapsedTimer.Tick += (_, _) => UpdateElapsed();
    }

    public IUiServices? Ui { get; set; }
    public AppState Settings => _state;
    public McpManager Mcp { get; }
    public TelemetryViewModel Telemetry { get; } = new();

    public ObservableCollection<ProjectNode> Projects { get; } = [];
    public ObservableCollection<TimelineItem> Timeline { get; } = [];
    public ObservableCollection<ProviderOption> Providers { get; } = [];
    public ObservableCollection<string> Models { get; } = [];
    public ObservableCollection<AttachmentChip> Attachments { get; } = [];
    public ObservableCollection<QueuedPrompt> Queue { get; } = [];

    public IReadOnlyList<string> ReasoningOptions { get; } = ["bajo", "medio", "alto", "autónomo-profundo"];
    public IReadOnlyList<string> AutonomyOptions { get; } = ["Preguntar antes de editar", "Auto-editar archivos", "Acceso total (Larga duración)"];

    [ObservableProperty] private ProjectNode? _activeProject;
    [ObservableProperty] private string _workspaceName = "Sin proyecto";
    [ObservableProperty] private string? _branch;
    [ObservableProperty] private AgentPhase _phase = AgentPhase.Idle;
    [ObservableProperty] private ProviderOption? _selectedProvider;
    [ObservableProperty] private string? _selectedModel;
    [ObservableProperty] private string _modelStatus = string.Empty;
    [ObservableProperty] private bool _isLoadingModels;
    [ObservableProperty] private int _reasoningIndex = 1;
    [ObservableProperty] private int _autonomyIndex;
    [ObservableProperty] private string _tokensPerSecondText = "— tok/s";
    [ObservableProperty] private long _sessionTokens;
    [ObservableProperty] private string _promptText = string.Empty;
    [ObservableProperty] private bool _isDark = true;
    /// <summary>Tema activo: Solarized, Claro u Oscuro.</summary>
    [ObservableProperty] private string _themeName = NexoraAI.Themes.ThemePalette.Solarized;

    public string PhaseText => Phase switch
    {
        AgentPhase.Reasoning => "Razonando...",
        AgentPhase.Analyzing => "Analizando archivos...",
        AgentPhase.Editing => "Editando código...",
        AgentPhase.Executing => "Ejecutando herramienta...",
        AgentPhase.Waiting => "Esperando autorización",
        AgentPhase.Error => "Error",
        _ => "En espera"
    };

    public string TokensText => $"Tokens: {SessionTokens:N0}";
    public string ProviderBadge => SelectedProvider is null ? string.Empty : SelectedProvider.IsLocal ? "LOCAL" : "CLOUD";
    public string ProviderName => SelectedProvider?.Label.Split(" (")[0] ?? "Sin proveedor";

    public bool HasBranch => !string.IsNullOrEmpty(Branch);
    partial void OnBranchChanged(string? value) => OnPropertyChanged(nameof(HasBranch));

    partial void OnPhaseChanged(AgentPhase value) => OnPropertyChanged(nameof(PhaseText));
    partial void OnSessionTokensChanged(long value) => OnPropertyChanged(nameof(TokensText));

    internal void Post(Action action)
    {
        if (_dispatcher.HasThreadAccess) action();
        else _dispatcher.TryEnqueue(() => action());
    }

    // ------------------------------------------------------------------ Inicio

    public async Task InitializeAsync()
    {
        if (_initialized) return;
        _initialized = true;
        _state = await AppStateStore.LoadAsync();
        _state.ModelByProvider ??= new();
        if (_state.PermissionMode is "safe" or "computer-use" or "ask") _state.PermissionMode = "assisted";
        MigrateLegacyTasks();

        // Preferencias de voz antiguas: "gemini" era el valor por defecto; ahora el automático (Google → Gemini → Windows).
        if (_state.VoicePrefsVersion < 1) { if (_state.VoiceEngine == "gemini") _state.VoiceEngine = "auto"; _state.VoicePrefsVersion = 1; }
        // 1.0.48: el botón mostraba «desactivada» aunque estuviera activa; se apaga para que solo lea quien la active.
        if (_state.VoicePrefsVersion < 2) { _state.AutoSpeak = false; _state.VoicePrefsVersion = 2; SaveState(); }
        ThemeName = NexoraAI.Themes.ThemePalette.Normalize(_state.Theme);
        IsDark = NexoraAI.Themes.ThemePalette.IsDark(ThemeName);
        Ui?.ApplyTheme(ThemeName);
        AutonomyIndex = _state.PermissionMode switch { "autonomous" => 1, "full" => 2, _ => 0 };
        ReasoningIndex = _state.Reasoning switch { "low" => 0, "high" => 2, "deep" => 3, _ => 1 };
        // El botón del altavoz se dibujó con el estado por defecto: refrescarlo con el guardado.
        OnPropertyChanged(nameof(AutoSpeak));
        OnPropertyChanged(nameof(AutoSpeakTip));

        var order = new[] { "ollama", "lmstudio", "openrouter" };
        foreach (var provider in ModelProviders.All.OrderBy(p => Array.IndexOf(order, p.Id) is var i && i < 0 ? 99 : i))
            Providers.Add(new ProviderOption(provider.Id, $"{provider.Name} ({(provider.IsLocal ? "Local" : "Cloud")})", provider.IsLocal));

        LoadProjects();
        var project = Projects.FirstOrDefault(p => p.Id == _state.SelectedProjectId) ?? Projects.FirstOrDefault();
        if (project is not null) ActivateProject(project, startNewThread: false);
        var thread = project?.Threads.FirstOrDefault(t => t.Id == _state.SelectedTaskId);
        if (thread is not null) OpenThread(thread);
        else ShowWelcome();

        SelectedProvider = Providers.FirstOrDefault(p => p.Id == (_state.ProviderId ?? "ollama")) ?? Providers[0];

        Mcp.Load();
        if (Mcp.LoadWarning is { } warning) Ui?.Notify(warning, true);
        _ = Mcp.StartAllAsync(ActiveProject?.Path);
        RefreshToolInventory();
        _ = TelemetryLoopAsync(_lifetime.Token);
        _ = RefreshAgesLoopAsync(_lifetime.Token);
        RestoreQueue();
        _ = ResumeInterruptedAsync();
        _ = UpdateLoopAsync(_lifetime.Token);
    }

    /// <summary>Versión más nueva publicada en GitHub; null si esta es la última.</summary>
    [ObservableProperty] private AppUpdate? _update;
    public bool HasUpdate => Update is not null;
    public string UpdateText => Update is { } update ? $"Descargar la versión {update.Version}" : string.Empty;
    partial void OnUpdateChanged(AppUpdate? value)
    {
        OnPropertyChanged(nameof(HasUpdate));
        OnPropertyChanged(nameof(UpdateText));
    }

    private async Task UpdateLoopAsync(CancellationToken token)
    {
        try
        {
            while (true)
            {
                if (_state.CheckUpdates) Update = await AppUpdate.FindAsync(AppInfo.Version, token) ?? Update;
                await Task.Delay(TimeSpan.FromHours(8), token);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Abre la descarga en el navegador del usuario; instalar lo decide él.</summary>
    [RelayCommand]
    private async Task DownloadUpdateAsync()
    {
        if (Update is not { } update || !Uri.TryCreate(update.Download, UriKind.Absolute, out var address)) return;
        await Windows.System.Launcher.LaunchUriAsync(address);
        Ui?.Notify(IsRunning ? "Se descarga en tu navegador. Instálala cuando el agente termine." : "Se descarga en tu navegador. Cierra Nexora y abre el instalador: conserva tus proyectos y ajustes.");
    }

    private void MigrateLegacyTasks()
    {
        if (_state.Tasks.Count == 0) return;
        foreach (var task in _state.Tasks)
        {
            var project = _db.AddProject(task.WorkspacePath ?? string.Empty);
            _db.SaveThread(project.Id, task);
        }
        _state.Tasks.Clear();
        SaveState();
    }

    internal void SaveState() => _ = AppStateStore.SaveAsync(_state);

    // ------------------------------------------------------------------ Proveedor y modelos

    partial void OnSelectedProviderChanged(ProviderOption? value)
    {
        OnPropertyChanged(nameof(ProviderBadge));
        OnPropertyChanged(nameof(ProviderName));
        if (value is null) return;
        var provider = ModelProviders.All.First(p => p.Id == value.Id);
        // Leer la clave antes de cambiar ProviderId: si no, ReadKey devolvería la clave del proveedor anterior.
        var key = provider.Id == _state.ProviderId ? ModelProviders.ReadKey(provider, _state) : CredentialStore.Read(ModelProviders.CredentialTarget(provider));
        _state.ProviderId = provider.Id;
        _state.ProviderName = provider.Name;
        _state.BaseUrl = provider.BaseUrl;
        _state.ApiKey = key;
        SaveState();
        // Hasta que llegue la lista nueva no hay modelo: así no se envía un modelo del proveedor anterior.
        SelectedModel = null;
        Models.Clear();
        _ = RefreshModelsAsync();
    }

    [RelayCommand]
    private async Task RefreshModelsAsync()
    {
        if (SelectedProvider is null) return;
        _modelLoad?.Cancel();
        var cts = _modelLoad = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var provider = ModelProviders.All.First(p => p.Id == SelectedProvider.Id);
        IsLoadingModels = true;
        _modelsReady = false;
        ModelStatus = "Consultando modelos…";
        var remembered = _state.ModelByProvider.TryGetValue(provider.Id, out var saved) ? saved : null;
        try
        {
            if (provider.RequiresKey && string.IsNullOrWhiteSpace(_state.ApiKey))
                throw new InvalidOperationException($"Configura la clave API de {provider.Name} en ⚙ Configuración → Proveedor y API.");
            var models = await _catalog.ListAsync(provider, _state.ApiKey, cts.Token);
            if (cts.IsCancellationRequested) return;
            Models.Clear();
            foreach (var model in models) Models.Add(model);
            ModelStatus = models.Count == 0 ? "El proveedor no devolvió modelos." : $"{models.Count} modelos";
            SelectedModel = models.Contains(remembered ?? string.Empty) ? remembered : models.FirstOrDefault();
            _modelsReady = models.Count > 0;
        }
        catch (Exception error) when (!_lifetime.IsCancellationRequested)
        {
            if (_modelLoad != cts) return;
            Models.Clear();
            if (!string.IsNullOrWhiteSpace(remembered)) Models.Add(remembered);
            SelectedModel = remembered;
            ModelStatus = error is OperationCanceledException or TaskCanceledException
                ? $"Sin respuesta de {provider.Name}. ¿Está en ejecución?"
                : error is HttpRequestException ? $"No se pudo conectar con {provider.Name} ({provider.BaseUrl})." : error.Message;
        }
        finally
        {
            if (_modelLoad == cts) IsLoadingModels = false;
        }
    }

    partial void OnSelectedModelChanged(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || SelectedProvider is null) return;
        _state.Model = value;
        _state.ModelByProvider[SelectedProvider.Id] = value;
        SaveState();
    }

    partial void OnReasoningIndexChanged(int value)
    {
        _state.Reasoning = value switch { 0 => "low", 2 => "high", 3 => "deep", _ => "medium" };
        SaveState();
    }

    partial void OnAutonomyIndexChanged(int value)
    {
        _state.PermissionMode = value switch { 1 => "autonomous", 2 => "full", _ => "assisted" };
        SaveState();
        RefreshToolInventory();
    }

    public string ReadApiKey(string providerId)
    {
        var provider = ModelProviders.All.First(p => p.Id == providerId);
        return providerId == SelectedProvider?.Id ? _state.ApiKey : CredentialStore.Read(ModelProviders.CredentialTarget(provider));
    }

    public void SaveApiKeyFor(string providerId, string key)
    {
        var provider = ModelProviders.All.First(p => p.Id == providerId);
        CredentialStore.Save(ModelProviders.CredentialTarget(provider), key.Trim());
        if (providerId == SelectedProvider?.Id) _state.ApiKey = key.Trim();
    }

    public string ProviderEndpoint(string providerId) => ModelProviders.All.First(p => p.Id == providerId).BaseUrl;

    /// <summary>Detecta los modelos reales del proveedor (GET /models, con respaldo /api/tags en Ollama) usando la clave indicada.</summary>
    public async Task<(bool Ok, string Message, IReadOnlyList<string> Models)> DetectModelsAsync(string providerId, string key)
    {
        var provider = ModelProviders.All.First(p => p.Id == providerId);
        if (provider.RequiresKey && string.IsNullOrWhiteSpace(key)) return (false, "Pega la clave API de este proveedor.", []);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var models = await _catalog.ListAsync(provider, key.Trim(), cts.Token);
            return models.Count == 0
                ? (false, "Conectado, pero no hay modelos de chat disponibles.", models)
                : (true, $"Conectado · {models.Count} modelos detectados", models);
        }
        catch (OperationCanceledException) { return (false, $"Sin respuesta de {provider.BaseUrl}. ¿Está en ejecución?", []); }
        catch (HttpRequestException)
        {
            return (false, provider.Id == "freellmapi"
                ? $"No se pudo conectar con {provider.BaseUrl}. Abre la app FreeLLMAPI (su pasarela usa http://127.0.0.1:31415/v1) y vuelve a pulsar Detectar."
                : $"No se pudo conectar con {provider.BaseUrl}. ¿Está en ejecución?", []);
        }
        catch (Exception error) { return (false, error.Message, []); }
    }

    /// <summary>Límite de tokens detectado para un proveedor en la nube (null si no hay ninguno).</summary>
    public int? TokenBudget(string providerId) => _state.TokenBudgetByProvider.TryGetValue(providerId, out var tokens) ? tokens : null;

    public void ResetTokenBudget(string providerId)
    {
        _state.TokenBudgetByProvider.Remove(providerId);
        SaveState();
    }

    public bool ProviderRequiresKey(string providerId) => ModelProviders.All.First(p => p.Id == providerId).RequiresKey;
    public bool HasSavedKey(string providerId) => !string.IsNullOrWhiteSpace(ReadApiKey(providerId));
    public string? RememberedModel(string providerId) => _state.ModelByProvider.TryGetValue(providerId, out var model) ? model : null;

    /// <summary>Activa un proveedor con el modelo elegido (o refresca el actual).</summary>
    public async Task UseProviderAsync(string providerId, string? model)
    {
        if (!string.IsNullOrWhiteSpace(model)) _state.ModelByProvider[providerId] = model;
        var option = Providers.First(p => p.Id == providerId);
        if (option != SelectedProvider) SelectedProvider = option; // dispara la recarga de modelos
        else
        {
            _state.ApiKey = ReadApiKey(providerId);
            await RefreshModelsAsync();
        }
        SaveState();
    }
    public async Task ApplyCapabilitiesAsync()
    {
        SaveState();
        await Mcp.SetBrowserAsync(_state.BrowserEnabled);
        RefreshToolInventory();
    }

    // ------------------------------------------------------------------ Tema

    [RelayCommand]
    private void ToggleTheme()
    {
        // Solarized → Claro → Oscuro → Solarized…
        var themes = NexoraAI.Themes.ThemePalette.All;
        SetTheme(themes[(Array.IndexOf(themes, ThemeName) + 1) % themes.Length]);
    }

    public void SetTheme(string theme)
    {
        ThemeName = NexoraAI.Themes.ThemePalette.Normalize(theme);
        IsDark = NexoraAI.Themes.ThemePalette.IsDark(ThemeName);
        _state.Theme = ThemeName;
        SaveState();
        Ui?.ApplyTheme(ThemeName);
    }

    /// <summary>Abre la configuración: "0" Proveedor y API, "1" Capacidades, "2" Apariencia.</summary>
    [RelayCommand]
    private Task OpenCapabilitiesAsync(string? tab) =>
        Ui?.ShowCapabilitiesAsync(int.TryParse(tab, out var index) ? index : 0) ?? Task.CompletedTask;

    [RelayCommand]
    private Task AddMcpServerAsync() => Ui?.ShowAddMcpServerAsync() ?? Task.CompletedTask;

    [RelayCommand]
    private Task ToggleMcpServerAsync(McpServerState? server) => server is null ? Task.CompletedTask : Mcp.ToggleAsync(server);

    [RelayCommand]
    private async Task RemoveMcpServerAsync(McpServerState? server)
    {
        if (server is null || Ui is null) return;
        if (await Ui.ConfirmAsync("Quitar servidor MCP", $"Se detendrá y eliminará «{server.Name}» de mcp.json.", "Quitar"))
            await Mcp.RemoveAsync(server);
    }

    // ------------------------------------------------------------------ Telemetría

    private async Task TelemetryLoopAsync(CancellationToken token)
    {
        try
        {
            _hardware = await Task.Run(() => new HardwareMonitor(), token);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            do
            {
                var sample = await Task.Run(_hardware.Sample, token);
                Post(() =>
                {
                    Telemetry.GpuName = sample.GpuName;
                    Telemetry.VramText = sample.VramTotalGb > 0 ? $"{sample.VramUsedGb:0.0} / {sample.VramTotalGb:0} GB" : "—";
                    Telemetry.VramPercent = sample.VramTotalGb > 0 ? Math.Clamp(sample.VramUsedGb / sample.VramTotalGb * 100, 0, 100) : 0;
                    Telemetry.RamText = $"{sample.RamUsedGb:0.0} / {sample.RamTotalGb:0} GB";
                    Telemetry.RamPercent = sample.RamTotalGb > 0 ? sample.RamUsedGb / sample.RamTotalGb * 100 : 0;
                    Telemetry.CpuText = $"{sample.LogicalProcessors} hilos";
                    Telemetry.CpuPercent = sample.CpuPercent;
                });
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { Post(() => Telemetry.GpuName = "Telemetría no disponible: " + error.Message); }
    }

    private async Task RefreshAgesLoopAsync(CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
            while (await timer.WaitForNextTickAsync(token))
                foreach (var thread in Projects.SelectMany(p => p.Threads)) thread.Tick();
        }
        catch (OperationCanceledException) { }
    }

    internal AppState Snapshot(string workspace)
    {
        var copy = JsonSerializer.Deserialize<AppState>(JsonSerializer.Serialize(_state))!;
        copy.Tasks = [];
        copy.ApiKey = _state.ApiKey;
        copy.WorkspacePath = workspace;
        return copy;
    }

    public async ValueTask DisposeAsync()
    {
        _closing = true;   // el trabajo cortado se queda apuntado para retomarlo al abrir
        _lifetime.Cancel();
        _cts?.Cancel();
        _saver?.Dispose();
        _servers.StopAll();
        StopWorkspaceWatch();
        _android.Dispose();
        await Mcp.DisposeAsync();
        _hardware?.Dispose();
    }
}





