using Microsoft.UI.Xaml;
using System.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using NexoraAI.Agent;
using NexoraAI.ViewModels;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace NexoraAI;

public sealed partial class MainPage : Page, IUiServices
{
    private readonly SemaphoreSlim _dialogGate = new(1, 1);
    private Microsoft.UI.Xaml.Media.Animation.Storyboard? _statusPulse;
    private Microsoft.UI.Xaml.Media.Animation.Storyboard? _statusPop;
    private bool _stickToBottom = true;
    private bool _statusPulseRunning;
    private AgentPhase _lastStatusPhase = AgentPhase.Idle;

    public MainViewModel ViewModel { get; } = new();

    public MainPage()
    {
        InitializeComponent();
        ViewModel.PropertyChanged += ViewModel_PropertyChanged;
        ViewModel.Ui = this;
        InitializePanels();
        ViewModel.Timeline.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add
                && e.NewItems?.OfType<UserMessageItem>().Any() == true) _stickToBottom = true;
        };
        Loaded += async (_, _) =>
        {
            await ViewModel.InitializeAsync();
            UpdateStatusBlink();
            PromptBox.Focus(FocusState.Programmatic);
            await ReviewImportedConfigAsync();
        };
        Unloaded += (_, _) => StopStatusBlink();
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewModel.Phase)) UpdateStatusBlink();
    }

    // Native status-pill animation: Storyboards on Opacity/RenderTransform run on the composition
    // thread, so the pill keeps animating smoothly even while the UI thread is busy streaming text.
    private static bool AnimationsEnabled => new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;

    private void UpdateStatusBlink()
    {
        var phase = ViewModel.Phase;
        var changed = phase != _lastStatusPhase;
        _lastStatusPhase = phase;
        if (!AnimationsEnabled) { StopStatusBlink(); return; }

        if (changed) PlayStatusPop();
        if (phase == AgentPhase.Idle) { StopStatusBlink(); return; }
        if (_statusPulseRunning && !changed) return;
        _statusPulse ??= BuildStatusPulse();
        // Restart on each phase change: the element that just became visible (dot or brain) starts pulsing at once.
        _statusPulse.Stop();
        _statusPulse.Begin();
        _statusPulseRunning = true;
    }

    private void StopStatusBlink()
    {
        if (_statusPulseRunning)
        {
            _statusPulse?.Stop();
            _statusPulseRunning = false;
        }
        StatusDot.Opacity = 1;
        StatusDotScale.ScaleX = StatusDotScale.ScaleY = 1;
        StatusBrain.Opacity = 1;
        StatusBrainScale.ScaleX = StatusBrainScale.ScaleY = 1;
    }

    /// <summary>Soft "breathing" of the phase dot while the agent works.</summary>
    private Microsoft.UI.Xaml.Media.Animation.Storyboard BuildStatusPulse()
    {
        var board = new Microsoft.UI.Xaml.Media.Animation.Storyboard
        {
            RepeatBehavior = Microsoft.UI.Xaml.Media.Animation.RepeatBehavior.Forever,
            AutoReverse = true
        };
        var ease = new Microsoft.UI.Xaml.Media.Animation.SineEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseInOut };
        AddStatusAnimation(board, StatusDot, "Opacity", 1, 0.3, 850, ease);
        AddStatusAnimation(board, StatusDotScale, "ScaleX", 1, 1.45, 850, ease);
        AddStatusAnimation(board, StatusDotScale, "ScaleY", 1, 1.45, 850, ease);
        // While reasoning the brain replaces the dot, so it must breathe too (animating a collapsed element is harmless).
        AddStatusAnimation(board, StatusBrain, "Opacity", 1, 0.5, 850, ease);
        AddStatusAnimation(board, StatusBrainScale, "ScaleX", 1, 1.2, 850, ease);
        AddStatusAnimation(board, StatusBrainScale, "ScaleY", 1, 1.2, 850, ease);
        return board;
    }

    /// <summary>Short scale/fade "pop" each time the real phase changes.</summary>
    private void PlayStatusPop()
    {
        if (_statusPop is null)
        {
            _statusPop = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
            var back = new Microsoft.UI.Xaml.Media.Animation.BackEase { Amplitude = 0.4, EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut };
            AddStatusAnimation(_statusPop, StatusPillScale, "ScaleX", 0.92, 1, 260, back);
            AddStatusAnimation(_statusPop, StatusPillScale, "ScaleY", 0.92, 1, 260, back);
            AddStatusAnimation(_statusPop, StatusPill, "Opacity", 0.45, 1, 220,
                new Microsoft.UI.Xaml.Media.Animation.QuadraticEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut });
        }
        _statusPop.Stop();
        _statusPop.Begin();
    }

    private static void AddStatusAnimation(Microsoft.UI.Xaml.Media.Animation.Storyboard board, DependencyObject target,
        string property, double from, double to, int milliseconds, Microsoft.UI.Xaml.Media.Animation.EasingFunctionBase ease)
    {
        var animation = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            From = from, To = to, Duration = new Duration(TimeSpan.FromMilliseconds(milliseconds)), EasingFunction = ease
        };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(animation, target);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(animation, property);
        board.Children.Add(animation);
    }

    // ------------------------------------------------------------ IUiServices

    public async Task<string?> PickFolderAsync()
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainAppWindow!));
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    public async Task<IReadOnlyList<string>> PickFilesAsync()
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary, ViewMode = PickerViewMode.List };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainAppWindow!));
        var files = await picker.PickMultipleFilesAsync();
        return files?.Select(f => f.Path).ToList() ?? [];
    }

    public async Task<bool> ConfirmAsync(string title, string message, string primaryText)
    {
        var dialog = CreateDialog(title, new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 });
        dialog.PrimaryButtonText = primaryText;
        dialog.CloseButtonText = "Cancelar";
        dialog.DefaultButton = ContentDialogButton.Close;
        return await ShowDialogAsync(dialog) == ContentDialogResult.Primary;
    }

    public void ApplyTheme(string theme) => App.MainAppWindow?.ApplyTheme(theme, ViewModel.Settings.MicaEnabled);

    public void Notify(string message, bool isError = false)
    {
        Notice.Severity = isError ? InfoBarSeverity.Error : InfoBarSeverity.Informational;
        Notice.Message = message;
        Notice.IsOpen = true;
        if (!isError)
        {
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(6);
            timer.IsRepeating = false;
            timer.Tick += (_, _) => { if (Notice.Message == message) Notice.IsOpen = false; };
            timer.Start();
        }
    }

    public void NotifyAway(string title, string message)
    {
        if (App.MainAppWindow is { } window) Views.DesktopNotice.Show(WindowNative.GetWindowHandle(window), title, message);
    }

    private ContentDialog CreateDialog(string title, object content) => new()
    {
        Title = title,
        Content = content,
        XamlRoot = XamlRoot,
        RequestedTheme = ViewModel.IsDark ? ElementTheme.Dark : ElementTheme.Light,
        Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"]
    };

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        await _dialogGate.WaitAsync();
        try { return await dialog.ShowAsync(); }
        finally { _dialogGate.Release(); }
    }

    // ------------------------------------------------------------ Capacidades & API

    public async Task ShowCapabilitiesAsync(int tab = 0)
    {
        var s = ViewModel.Settings;
        var mono = (FontFamily)Application.Current.Resources["MonoFont"];

        // ---------- Pestaña 1: Proveedor y API ----------
        // Proveedores precargados: locales y en la nube. Solo hace falta la clave API; los modelos se detectan solos.
        var providerPanel = new StackPanel { Spacing = 10 };
        var keys = new Dictionary<string, string>();
        var chosenModels = new Dictionary<string, string?>();
        var radios = new List<RadioButton>();
        string? shownProvider = null;
        var key = new PasswordBox { PlaceholderText = "Pega aquí la clave API", HorizontalAlignment = HorizontalAlignment.Stretch };
        var keyHeader = new TextBlock { Style = (Style)Application.Current.Resources["SectionLabel"] };
        var keyHint = new TextBlock { FontSize = 11.5, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
        var budgetText = new TextBlock { FontFamily = mono, FontSize = 11, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Foreground = NexoraAI.Themes.ThemePalette.Brush("SolYellow") };
        var budgetReset = new Button { Content = "Restablecer", Style = (Style)Application.Current.Resources["GhostButton"], FontSize = 11, Foreground = NexoraAI.Themes.ThemePalette.Brush("SolCyan") };
        var budgetRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Visibility = Visibility.Collapsed };
        budgetRow.Children.Add(budgetText);
        budgetRow.Children.Add(budgetReset);
        var detect = new Button { Content = "↻ Detectar modelos", Style = (Style)Application.Current.Resources["FlatButton"] };
        var detectResult = new TextBlock { FontFamily = mono, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        var models = new ComboBox { Header = "Modelo predeterminado", HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "Detecta los modelos primero" };
        var detectVersion = 0;

        RadioButton ProviderCard(ProviderOption option)
        {
            var name = new TextBlock { Text = option.Label.Split(" (")[0], FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
            var badge = new TextBlock { FontFamily = mono, FontSize = 10 };
            void UpdateBadge()
            {
                var has = keys.TryGetValue(option.Id, out var k) ? k.Length > 0 : ViewModel.HasSavedKey(option.Id);
                badge.Text = option.IsLocal ? "LOCAL" : has ? "● CLAVE" : "○ SIN CLAVE";
                badge.Foreground = NexoraAI.Themes.ThemePalette.Brush(option.IsLocal ? "SolCyan" : has ? "SolGreen" : "SolBorder");
            }
            UpdateBadge();
            var text = new StackPanel { Spacing = 0 };
            text.Children.Add(name);
            text.Children.Add(badge);
            var radio = new RadioButton
            {
                GroupName = "nexora-provider", Content = text, Tag = (option, (Action)UpdateBadge), IsChecked = option == ViewModel.SelectedProvider,
                MinHeight = 0, MinWidth = 0, Padding = new Thickness(6, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch
            };
            ToolTipService.SetToolTip(radio, ViewModel.ProviderEndpoint(option.Id));
            radio.Checked += (_, _) => ShowProvider(option);
            radios.Add(radio);
            return radio;
        }

        async Task DetectAsync(ProviderOption option)
        {
            var version = ++detectVersion;
            detect.IsEnabled = false;
            detectResult.Foreground = NexoraAI.Themes.ThemePalette.Brush("SolYellow");
            detectResult.Text = "Detectando modelos…";
            var (ok, message, found) = await ViewModel.DetectModelsAsync(option.Id, key.Password);
            if (version != detectVersion) return;
            detect.IsEnabled = true;
            detectResult.Foreground = NexoraAI.Themes.ThemePalette.Brush(ok ? "SolGreen" : "SolRed");
            detectResult.Text = (ok ? "✓ " : "✕ ") + message;
            models.ItemsSource = found.ToList();
            var preferred = chosenModels.TryGetValue(option.Id, out var picked) && picked is not null ? picked : ViewModel.RememberedModel(option.Id);
            models.SelectedItem = found.Contains(preferred ?? string.Empty) ? preferred : found.FirstOrDefault();
        }

        void ShowProvider(ProviderOption option)
        {
            if (shownProvider is not null)
            {
                keys[shownProvider] = key.Password;
                chosenModels[shownProvider] = models.SelectedItem as string;
            }
            shownProvider = option.Id;
            var needsKey = ViewModel.ProviderRequiresKey(option.Id);
            key.Password = keys.TryGetValue(option.Id, out var edited) ? edited : ViewModel.ReadApiKey(option.Id);
            keyHeader.Text = $"CLAVE API · {option.Label.Split(" (")[0].ToUpperInvariant()}";
            key.PlaceholderText = needsKey ? "Pega aquí la clave API" : "Opcional: el servidor local normalmente no la necesita";
            keyHint.Text = option.IsLocal
                ? "Servidor local: asegúrate de que esté en ejecución en tu PC."
                : "Servicio en la nube: el prompt, los adjuntos y los archivos que lea el agente se envían a este proveedor. La clave se guarda en el Administrador de credenciales de Windows.";
            var budget = option.IsLocal ? null : ViewModel.TokenBudget(option.Id);
            budgetRow.Visibility = budget is null ? Visibility.Collapsed : Visibility.Visible;
            budgetText.Text = budget is { } t ? $"⚠ Límite detectado: contexto recortado a ~{t:N0} tokens" : string.Empty;            models.ItemsSource = null;
            detectResult.Text = string.Empty;
            if (!needsKey || key.Password.Length > 0) _ = DetectAsync(option);
            else { detectVersion++; detect.IsEnabled = true; detectResult.Foreground = NexoraAI.Themes.ThemePalette.Brush("SolBorder"); detectResult.Text = "Pega la clave y pulsa Detectar modelos."; }
        }

        detect.Click += (_, _) => { if (radios.FirstOrDefault(r => r.IsChecked == true)?.Tag is ValueTuple<ProviderOption, Action> t) _ = DetectAsync(t.Item1); };
        key.PasswordChanged += (_, _) =>
        {
            if (shownProvider is null) return;
            keys[shownProvider] = key.Password;
            foreach (var r in radios) if (r.Tag is ValueTuple<ProviderOption, Action> t && t.Item1.Id == shownProvider) t.Item2();
        };

        // Mosaicos compactos: dos proveedores por fila.
        Grid Tiles(IEnumerable<ProviderOption> options)
        {
            var grid = new Grid { ColumnSpacing = 6, RowSpacing = 4 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var index = 0;
            foreach (var option in options)
            {
                if (index % 2 == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var tile = new Border
                {
                    Child = ProviderCard(option), Padding = new Thickness(8, 4, 6, 4), CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1),
                    BorderBrush = ThemeBrush(0x40586E75, 0x5593A1A1), Background = ThemeBrush(0xFF002B36, 0xFFFDF6E3)
                };
                Grid.SetRow(tile, index / 2);
                Grid.SetColumn(tile, index % 2);
                grid.Children.Add(tile);
                index++;
            }
            return grid;
        }

        var list = new StackPanel { Spacing = 6 };
        list.Children.Add(Header("LOCALES · EN TU PC"));
        list.Children.Add(Tiles(ViewModel.Providers.Where(p => p.IsLocal)));
        list.Children.Add(Header("EN LA NUBE · SOLO TU CLAVE API"));
        list.Children.Add(Tiles(ViewModel.Providers.Where(p => !p.IsLocal)));

        var keyBox = new StackPanel { Spacing = 10 };
        var detectRow = new StackPanel { Spacing = 6 };
        detectRow.Children.Add(detect);
        detectRow.Children.Add(detectResult);
                budgetReset.Click += (_, _) =>
        {
            if (shownProvider is null) return;
            ViewModel.ResetTokenBudget(shownProvider);
            budgetRow.Visibility = Visibility.Collapsed;
        };
        foreach (var element in new UIElement[] { keyHeader, key, keyHint, budgetRow, detectRow, models }) keyBox.Children.Add(element);
        var keyCard = new Border
        {
            Child = keyBox, Padding = new Thickness(14), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
            BorderBrush = NexoraAI.Themes.ThemePalette.Brush("SolCyan"), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 26, 0, 0)
        };

        var columns = new Grid { ColumnSpacing = 18 };
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        columns.Children.Add(list);
        Grid.SetColumn(keyCard, 1);
        columns.Children.Add(keyCard);
        providerPanel.Children.Add(columns);
        if (ViewModel.SelectedProvider is { } current) ShowProvider(current);

        // ---------- Pestaña 2: Capacidades ----------
        var panel = new StackPanel { Spacing = 14 };
        panel.Children.Add(Header("CAPACIDADES DEL AGENTE"));
        var mcp = Toggle("Estándar MCP (Model Context Protocol)", "Cliente JSON-RPC 2.0 sobre stdin/stdout y HTTP/SSE. Cada llamada MCP requiere confirmación.", s.McpEnabled);
        var fs = Toggle("Sistema de archivos y búsqueda rápida", "Lectura/escritura atómica, diffs, árbol y búsqueda regex paralela.", s.FileSystemEnabled);
        var terminal = Toggle("Terminal PowerShell 7 / CMD", "Procesos con salida en tiempo real, timeout y cancelación.", s.TerminalEnabled);
        var availableShells = TerminalTool.AvailableShells;
        var shell = new ComboBox { ItemsSource = availableShells, SelectedItem = availableShells.Contains(s.TerminalShell) ? s.TerminalShell : TerminalTool.DefaultShell, Header = "Shell predeterminado", MinWidth = 180 };
        var browser = Toggle("Control de navegador (Playwright)", "Automatiza Edge/Chrome mediante el servidor MCP @playwright/mcp (requiere Node.js).", s.BrowserEnabled);
        var computer = Toggle("Control gráfico de Windows (Computer Use)", "El agente puede ver la pantalla, abrir programas, usar el ratón y escribir en otras aplicaciones. Las capturas se envían al modelo que uses. Cada acción pide confirmación.", s.ComputerUseEnabled);
        var subagents = Toggle("Subagentes con otros proveedores", "El agente puede delegar tareas a subagentes eligiendo proveedor y modelo (locales sin coste o en la nube con tu clave). En lectura trabajan en paralelo; en edición, de uno en uno con tus mismos permisos. Los proveedores en la nube consumen tu cuota.", s.SubagentsEnabled);
        var web = Toggle("Internet y APIs locales", "El agente puede buscar documentación (DuckDuckGo), leer páginas públicas y probar APIs en localhost. Fuera de Acceso total pide permiso la primera vez que visita cada sitio.", s.WebEnabled);
        var compact = Toggle("Compactación automática de contexto", "Cuando el historial crece, el modelo resume el trabajo antiguo y el hilo sigue con ese resumen. Ahorra tokens y mantiene el hilo en tareas largas.", s.AutoCompact);
        var guard = Toggle("Barreras de seguridad (Guardrails)", "Detecta comandos destructivos (borrados recursivos, git push --force, formateo, Registro…) y pide autorización antes de ejecutarlos. No sustituye el aislamiento de procesos.", s.GuardrailsEnabled);
        var autoApprove = Toggle("Acceso total sin confirmaciones", "En modo Acceso total autoriza solo los comandos, comprobaciones, servidores, herramientas MCP y ediciones de archivos, para tareas largas sin interrupciones. Siguen pidiéndose los comandos que Guardrails marca como peligrosos y las acciones sobre otras aplicaciones del escritorio.", s.FullAutoApprove);
        var desktopAuto = Toggle("Escritorio sin confirmaciones", "En modo Acceso total, el agente usa el ratón, el teclado y las capturas sin preguntar en cada acción. Actívalo solo mientras lo vigilas: pulsa donde pulsarías tú. No escribe contraseñas ni maneja la ventana de Nexora.", s.DesktopAutoApprove);
        foreach (var element in new UIElement[] { mcp.Panel, fs.Panel, terminal.Panel, shell, browser.Panel, computer.Panel, subagents.Panel, web.Panel, compact.Panel, guard.Panel, autoApprove.Panel, desktopAuto.Panel }) panel.Children.Add(element);

        // ---------- Pestaña 3: Apariencia ----------
        var appearancePanel = new StackPanel { Spacing = 14 };
        appearancePanel.Children.Add(Header("APARIENCIA"));
        var mica = Toggle("Fondo Mica en la barra de título", "Usa el material nativo de Windows 11 en la barra de título.", s.MicaEnabled);
        var themePicker = new ComboBox { Header = "Tema", ItemsSource = NexoraAI.Themes.ThemePalette.All, SelectedItem = ViewModel.ThemeName, MinWidth = 220 };
        appearancePanel.Children.Add(themePicker);
        appearancePanel.Children.Add(mica.Panel);
        appearancePanel.Children.Add(Header("AVISOS"));
        var away = Toggle("Avisarme cuando no esté mirando", "Muestra un aviso de Windows cuando el agente termina o necesita tu permiso y Nexora no está a la vista.", s.NotifyWhenAway);
        var updates = Toggle("Buscar versiones nuevas", "Consulta en GitHub si hay una versión más nueva de Nexora y muestra un botón para descargarla. No instala nada por su cuenta.", s.CheckUpdates);
        appearancePanel.Children.Add(away.Panel);
        appearancePanel.Children.Add(updates.Panel);

        // ---------- Narrador (lectura en voz alta) ----------
        appearancePanel.Children.Add(Header("NARRADOR"));
        var engineIds = new[] { "auto", "local", "gemini", "azure", "google", "windows" };
        var engines = new[]
        {
            "Automático · 1.º voz local, 2.º Gemini, último Windows (recomendado)",
            "Solo voz local · mujer u hombre, gratis en tu PC (sin clave ni Internet)",
            "Solo Gemini · voz neuronal (tu clave de Gemini; cuota muy limitada)",
            "Solo Microsoft Azure · Jorge, Dalia y otras voces latinas (tu clave)",
            "Solo Google Cloud Text-to-Speech · voces Chirp 3 HD / Neural2 (tu clave)",
            "Solo Windows · Raúl, Sabina… (sin Internet)"
        };
        var enginePicker = new ComboBox { Header = "Motor de voz", ItemsSource = engines, SelectedIndex = Math.Max(0, Array.IndexOf(engineIds, s.VoiceEngine)), MinWidth = 480 };
        var geminiVoices = Services.GeminiSpeech.Voices.Select(v => $"{v.Name} · {v.Description}").ToArray();
        var geminiVoicePicker = new ComboBox
        {
            Header = "Voz de Gemini", ItemsSource = geminiVoices, MinWidth = 440,
            SelectedIndex = Math.Max(0, Array.FindIndex(Services.GeminiSpeech.Voices, v => v.Name == s.GeminiVoice))
        };
        var windowsVoices = Views.SpeechReader.WindowsVoices();
        var windowsVoicePicker = new ComboBox
        {
            Header = "Voz de Windows (también es la de respaldo)", ItemsSource = windowsVoices.Select(v => v.Description).ToList(), MinWidth = 440,
            SelectedIndex = windowsVoices.Count == 0 ? -1 : Math.Max(0, windowsVoices.ToList().FindIndex(v => v.Name == s.WindowsVoice))
        };
        string ChosenWindowsVoice() => windowsVoicePicker.SelectedIndex >= 0 ? windowsVoices[windowsVoicePicker.SelectedIndex].Name : string.Empty;
        // Voces locales gratuitas: cada una se descarga una vez.
        var localPanel = new StackPanel { Spacing = 4 };
        var localVoicePicker = new ComboBox
        {
            Header = "Voz local gratis", ItemsSource = Services.LocalSpeech.Voices.Select(v => v.Description).ToList(), MinWidth = 440,
            SelectedIndex = Math.Max(0, Services.LocalSpeech.Voices.ToList().FindIndex(v => v.Name == s.LocalVoice))
        };
        Services.LocalSpeech.Voice ChosenLocalVoice() => Services.LocalSpeech.Voices[Math.Max(0, localVoicePicker.SelectedIndex)];
        var localDownload = new Button { Style = (Style)Application.Current.Resources["FlatButton"] };
        const string localHelp = "Se baja una vez de github.com y huggingface.co, y después habla en tu PC sin Internet.";
        var localStatus = new TextBlock { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Foreground = NexoraAI.Themes.ThemePalette.Brush("SolTextMuted"), Text = localHelp };
        // Azure Speech: clave y región del recurso, y la voz.
        var azureKeyBox = new PasswordBox { Header = "Clave de Azure Speech", Password = Services.AzureSpeech.ReadKey(), MinWidth = 300 };
        var azureRegionBox = new TextBox { Header = "Región", Text = s.AzureRegion, PlaceholderText = "eastus", MinWidth = 130 };
        var azureVoicePicker = new ComboBox
        {
            Header = "Voz de Azure", ItemsSource = Services.AzureSpeech.Voices.Select(v => v.Description).ToList(), MinWidth = 440,
            SelectedIndex = Math.Max(0, Array.FindIndex(Services.AzureSpeech.Voices, v => v.Name == s.AzureVoice))
        };
        string ChosenAzureVoice() => Services.AzureSpeech.Voices[Math.Max(0, azureVoicePicker.SelectedIndex)].Name;
        var azureRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        azureRow.Children.Add(azureKeyBox);
        azureRow.Children.Add(azureRegionBox);
        var azurePanel = new StackPanel { Spacing = 8 };
        azurePanel.Children.Add(azureRow);
        // Google Cloud TTS: clave propia y lista de voces cargada del servicio.
        var googleKeyBox = new PasswordBox { Header = "Clave de API de Google Cloud (Cloud Text-to-Speech API activada)", Password = Services.GoogleCloudSpeech.ReadKey(), MinWidth = 420 };
        var loadVoices = new Button { Content = "↻ Cargar voces", Style = (Style)Application.Current.Resources["FlatButton"], VerticalAlignment = VerticalAlignment.Bottom };
        var googleVoicePicker = new ComboBox { Header = "Voz de Google Cloud", MinWidth = 440 };
        var googleVoiceNames = new List<string>();
        // Lista inicial (voces conocidas en español); «Cargar voces» la sustituye por la de tu cuenta.
        void FillGoogleVoices(IEnumerable<Services.GoogleCloudSpeech.Voice> list)
        {
            var voices = list.ToList();
            if (!voices.Any(v => v.Name == ViewModel.GoogleVoice)) voices.Insert(0, new Services.GoogleCloudSpeech.Voice(ViewModel.GoogleVoice, "es", string.Empty));
            googleVoiceNames.Clear();
            googleVoiceNames.AddRange(voices.Select(v => v.Name));
            googleVoicePicker.ItemsSource = voices.Select(v => v.ToString()).ToList();
            googleVoicePicker.SelectedIndex = Math.Max(0, googleVoiceNames.IndexOf(ViewModel.GoogleVoice));
        }
        FillGoogleVoices(Services.GoogleCloudSpeech.KnownSpanishVoices);
        var googlePanel = new StackPanel { Spacing = 8 };
        var keyRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        keyRow.Children.Add(googleKeyBox);
        keyRow.Children.Add(loadVoices);
        googlePanel.Children.Add(keyRow);

        var geminiRow = new StackPanel();
        var voiceStatus = new TextBlock { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Foreground = NexoraAI.Themes.ThemePalette.Brush("SolTextMuted") };
        string ChosenEngine() => engineIds[Math.Max(0, enginePicker.SelectedIndex)];
        string ChosenGeminiVoice() => Services.GeminiSpeech.Voices[Math.Max(0, geminiVoicePicker.SelectedIndex)].Name;
        string ChosenGoogleVoice() => googleVoicePicker.SelectedIndex >= 0 && googleVoicePicker.SelectedIndex < googleVoiceNames.Count
            ? googleVoiceNames[googleVoicePicker.SelectedIndex] : ViewModel.GoogleVoice;
        void Refresh()
        {
            geminiRow.Visibility = ChosenEngine() is "auto" or "gemini" ? Visibility.Visible : Visibility.Collapsed;
            var localReady = Services.LocalSpeech.IsInstalled(ChosenLocalVoice());
            localPanel.Visibility = ChosenEngine() is "auto" or "local" ? Visibility.Visible : Visibility.Collapsed;
            localDownload.Content = $"⬇ Descargar esta voz ({ChosenLocalVoice().Megabytes} MB)";
            localDownload.Visibility = localStatus.Visibility = localReady ? Visibility.Collapsed : Visibility.Visible;
            azurePanel.Visibility = ChosenEngine() is "auto" or "azure" ? Visibility.Visible : Visibility.Collapsed;
            googlePanel.Visibility = ChosenEngine() is "auto" or "google" ? Visibility.Visible : Visibility.Collapsed;
            voiceStatus.Text = ChosenEngine() switch
            {
                "auto" => $"Orden: voz local {(localReady ? "(lista ✓)" : "(sin descargar)")} → Gemini {(ViewModel.GeminiKey.Length > 0 ? "(clave ✓)" : "(falta su clave)")}{(azureKeyBox.Password.Trim().Length > 0 ? " → Azure (clave ✓)" : string.Empty)}{(googleKeyBox.Password.Trim().Length > 0 ? " → Google Cloud (clave ✓)" : string.Empty)} → Windows. Si una falla, sigue la siguiente y la que falló descansa un rato.",
                "local" => "Habla en tu PC: no necesita clave ni Internet y el texto no sale de tu equipo.",
                "azure" => "Jorge y Dalia son voces neuronales de Microsoft. Necesitan la clave y la región de un recurso «Speech» de portal.azure.com, que tiene un plan gratuito mensual. El texto leído se envía a Microsoft.",
                "gemini" => ViewModel.GeminiKey.Length == 0
                    ? "⚠ No hay clave de Gemini guardada: se usará la voz de Windows hasta que la añadas en Proveedor y API."
                    : "Voz neuronal de Gemini. Consume cuota de tu plan de Gemini y envía el texto a Google; si falla, se lee con la voz de Windows.",
                "google" => "Voces de Google Cloud Text-to-Speech. Necesitan una clave de Google Cloud (no sirve la de Gemini) con la «Cloud Text-to-Speech API» activada y facturación configurada; " +
                            "incluye una cuota gratuita mensual. Pulsa «Cargar voces» para ver las voces en español.",
                _ => "Voz de Windows instalada en tu PC: funciona sin Internet, pero suena menos natural."
            };
        }
        async Task LoadGoogleVoicesAsync()
        {
            if (googleKeyBox.Password.Trim().Length == 0) { voiceStatus.Text = "Pega primero la clave de Google Cloud."; return; }
            loadVoices.IsEnabled = false;
            voiceStatus.Text = "Cargando las voces de Google Cloud…";
            try
            {
                var list = await Services.GoogleCloudSpeech.ListSpanishVoicesAsync(googleKeyBox.Password);
                FillGoogleVoices(list);
                voiceStatus.Text = $"✓ {list.Count} voces en español. Las Chirp 3 HD son las más naturales.";
            }
            catch (Exception error) { voiceStatus.Text = error.Message; }
            finally { loadVoices.IsEnabled = true; }
        }
        enginePicker.SelectionChanged += (_, _) => Refresh();
        localVoicePicker.SelectionChanged += (_, _) => Refresh();
        azureKeyBox.PasswordChanged += (_, _) => Refresh();
        googleKeyBox.PasswordChanged += (_, _) => Refresh();
        loadVoices.Click += async (_, _) => await LoadGoogleVoicesAsync();
        // Cada voz se prueba por separado, sin pasar a otra: si falla, se ve el motivo.
        var tryButtons = new List<Button>();
        StackPanel WithTry(FrameworkElement picker, string engine, string name)
        {
            var button = new Button { Content = "▶ Probar voz", Style = (Style)Application.Current.Resources["FlatButton"], VerticalAlignment = VerticalAlignment.Bottom };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, $"Probar la voz de {name}");
            tryButtons.Add(button);
            var result = new TextBlock { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Foreground = NexoraAI.Themes.ThemePalette.Brush("SolTextMuted") };
            button.Click += async (_, _) =>
            {
                foreach (var other in tryButtons) other.IsEnabled = false;
                result.Visibility = Visibility.Visible;
                result.Text = $"Generando la muestra de {name}…";
                try
                {
                    await Views.SpeechReader.PreviewAsync(new Views.SpeechReader.VoiceSettings(engine, ViewModel.GeminiKey, ChosenGeminiVoice(),
                        googleKeyBox.Password.Trim(), ChosenGoogleVoice(), azureKeyBox.Password.Trim(), azureRegionBox.Text, ChosenAzureVoice(), ChosenWindowsVoice(), ChosenLocalVoice().Name));
                    result.Text = $"✓ Sonando la voz de {name}.";
                }
                catch (Exception error) { result.Text = $"No se pudo probar la voz de {name}: {error.Message}"; }
                finally { foreach (var other in tryButtons) other.IsEnabled = true; }
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            row.Children.Add(picker);
            row.Children.Add(button);
            var block = new StackPanel { Spacing = 4 };
            block.Children.Add(row);
            block.Children.Add(result);
            return block;
        }
        localPanel.Children.Add(WithTry(localVoicePicker, "local", "tu PC"));
        localPanel.Children.Add(localDownload);
        localPanel.Children.Add(localStatus);
        localDownload.Click += async (_, _) =>
        {
            localDownload.IsEnabled = localVoicePicker.IsEnabled = false;
            try
            {
                await Services.LocalSpeech.InstallAsync(ChosenLocalVoice(), new Progress<int>(percent => localStatus.Text = $"Descargando la voz… {percent} %"));
                Views.SpeechReader.RetryOnlineVoices();
                localStatus.Text = localHelp;
                Refresh();
            }
            catch (Exception error) { localStatus.Text = "No se pudo descargar la voz: " + error.Message + ". Pulsa otra vez para reintentarlo."; }
            finally { localDownload.IsEnabled = localVoicePicker.IsEnabled = true; }
        };
        azurePanel.Children.Add(WithTry(azureVoicePicker, "azure", "Azure"));
        geminiRow.Children.Add(WithTry(geminiVoicePicker, "gemini", "Gemini"));
        googlePanel.Children.Add(WithTry(googleVoicePicker, "google", "Google Cloud"));
        Refresh();
        // En el mismo orden en que se usan; la de Windows siempre a la vista porque es el respaldo de todas.
        appearancePanel.Children.Add(enginePicker);
        appearancePanel.Children.Add(voiceStatus);
        appearancePanel.Children.Add(localPanel);
        appearancePanel.Children.Add(geminiRow);
        appearancePanel.Children.Add(azurePanel);
        appearancePanel.Children.Add(googlePanel);
        appearancePanel.Children.Add(WithTry(windowsVoicePicker, "windows", "Windows"));
        // ---------- Llevar la configuración a otro PC ----------
        appearancePanel.Children.Add(Header("LLEVAR A OTRO PC"));
        appearancePanel.Children.Add(new TextBlock
        {
            Text = "Exporta un archivo .zip con tus ajustes y servidores MCP; impórtalo en otro PC con Nexora instalada. Las claves API solo se incluyen si lo marcas, cifradas con la contraseña que elijas.",
            FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = NexoraAI.Themes.ThemePalette.Brush("SolTextMuted")
        });
        var includeHistory = new CheckBox { Content = "Incluir proyectos e hilos (las rutas de las carpetas deben existir en el otro PC)", IsChecked = true };
        var includeKeys = new CheckBox { Content = "Incluir claves API y secretos MCP (cifrados con contraseña)" };
        var transferPassword = new PasswordBox { PlaceholderText = "Contraseña para cifrar / descifrar las claves", MinWidth = 320, IsEnabled = false };
        includeKeys.Checked += (_, _) => transferPassword.IsEnabled = true;
        includeKeys.Unchecked += (_, _) => transferPassword.IsEnabled = false;
        var exportButton = new Button { Content = "⬆ Exportar configuración…", Style = (Style)Application.Current.Resources["FlatButton"] };
        var importButton = new Button { Content = "⬇ Importar configuración…", Style = (Style)Application.Current.Resources["FlatButton"] };
        var restartButton = new Button { Content = "↻ Reiniciar Nexora ahora", Style = (Style)Application.Current.Resources["FlatButton"], Visibility = Visibility.Collapsed };
        var transferStatus = new TextBlock { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        exportButton.Click += async (_, _) =>
        {
            var password = includeKeys.IsChecked == true ? transferPassword.Password : null;
            if (includeKeys.IsChecked == true && (password?.Length ?? 0) < 6) { transferStatus.Text = "Escribe una contraseña de al menos 6 caracteres para cifrar las claves."; return; }
            var picker = new FileSavePicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary, SuggestedFileName = $"Nexora-configuracion-{DateTime.Now:yyyy-MM-dd}" };
            picker.FileTypeChoices.Add("Configuración de Nexora", [".zip"]);
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainAppWindow!));
            if (await picker.PickSaveFileAsync() is not { } file) return;
            try
            {
                var summary = await Services.ConfigTransfer.ExportAsync(file.Path, includeHistory.IsChecked == true, password, AppInfo.DisplayVersion);
                transferStatus.Text = $"✓ Exportado a {file.Path}\nAjustes: {(summary.Settings ? "sí" : "no")} · MCP: {(summary.Mcp ? "sí" : "no")} · Proyectos e hilos: {(summary.History ? "sí" : "no")} · Claves API: {summary.Keys}";
            }
            catch (Exception error) { transferStatus.Text = "No se pudo exportar: " + error.Message; }
        };
        importButton.Click += async (_, _) =>
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".zip");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainAppWindow!));
            if (await picker.PickSingleFileAsync() is not { } file) return;
            try
            {
                var summary = Services.ConfigTransfer.Inspect(file.Path);
                if (summary.NeedsPassword && transferPassword.Password.Length == 0)
                {
                    includeKeys.IsChecked = true;
                    transferStatus.Text = $"Este archivo trae datos cifrados ({summary.Keys} claves API, {summary.McpSecrets} secretos MCP): escribe su contraseña arriba y vuelve a pulsar Importar.";
                    return;
                }
                var keys = Services.ConfigTransfer.Stage(file.Path, transferPassword.Password);
                transferStatus.Text = $"✓ Importación preparada (exportada desde Nexora {summary.Version} el {summary.Created:dd/MM/yyyy}). " +
                                      $"Claves API importadas: {keys}. Reinicia Nexora para aplicar ajustes, MCP{(summary.History ? ", proyectos e hilos" : string.Empty)}; se guarda copia de lo actual en backups. Los servidores MCP llegarán desactivados para que revises sus comandos.";
                restartButton.Visibility = Visibility.Visible;
            }
            catch (Exception error) { transferStatus.Text = "No se pudo importar: " + error.Message; }
        };
        restartButton.Click += (_, _) =>
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true });
            Application.Current.Exit();
        };
        var transferButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        transferButtons.Children.Add(exportButton);
        transferButtons.Children.Add(importButton);
        transferButtons.Children.Add(restartButton);
        foreach (var element in new UIElement[] { includeHistory, includeKeys, transferPassword, transferButtons, transferStatus }) appearancePanel.Children.Add(element);
        appearancePanel.Children.Add(Header("ACERCA DE"));
        appearancePanel.Children.Add(new TextBlock
        {
            Text = $"Nexora AI {AppInfo.DisplayVersion}\nAgente de ingeniería de software autónomo · WinUI 3 / .NET\nDatos: {Services.AppStateStore.DataDirectory}",
            FontFamily = mono, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
        });

        // ---------- Contenedor con pestañas ----------
        var pages = new UIElement[] { providerPanel, panel, appearancePanel };
        var scroller = new ScrollViewer { Height = 440, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 4, 14, 0) };
        var tabs = new SelectorBar();
        foreach (var label in new[] { "PROVEEDOR Y API", "CAPACIDADES", "APARIENCIA" })
            tabs.Items.Add(new SelectorBarItem { Text = label, FontFamily = mono, FontSize = 12 });
        tabs.SelectionChanged += (sender, _) => scroller.Content = pages[Math.Max(0, sender.Items.IndexOf(sender.SelectedItem))];
        tabs.SelectedItem = tabs.Items[Math.Clamp(tab, 0, 2)];
        scroller.Content = pages[Math.Clamp(tab, 0, 2)];
        var root = new Grid { Width = 860, RowSpacing = 8 };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(tabs);
        Grid.SetRow(scroller, 1);
        root.Children.Add(scroller);

        var dialog = CreateDialog("⚙ Configuración · Proveedores, MCP + Guardrails", root);
        dialog.Resources["ContentDialogMaxWidth"] = 960.0;
        dialog.Resources["ContentDialogMaxHeight"] = 860.0;
        dialog.PrimaryButtonText = "Guardar";
        dialog.CloseButtonText = "Cancelar";
        dialog.DefaultButton = ContentDialogButton.Primary;
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;

        if (!guard.Switch.IsOn && s.GuardrailsEnabled &&
            !await ConfirmAsync("Desactivar Guardrails", "Sin Guardrails, el agente podrá ejecutar comandos destructivos (borrados recursivos, git push --force, cambios del Registro) sin pedir autorización en modo Acceso total.", "Desactivar"))
            guard.Switch.IsOn = true;

        if (desktopAuto.Switch.IsOn && !s.DesktopAutoApprove &&
            !await ConfirmAsync("Escritorio sin confirmaciones", "En Acceso total, el agente podrá pulsar y escribir en cualquier aplicación abierta (correo, navegador, documentos) sin pedir permiso. Un error suyo o un texto engañoso en pantalla puede tener efectos reales.", "Activar"))
            desktopAuto.Switch.IsOn = false;

        s.McpEnabled = mcp.Switch.IsOn;
        s.FileSystemEnabled = fs.Switch.IsOn;
        s.TerminalEnabled = terminal.Switch.IsOn;
        s.TerminalShell = shell.SelectedItem as string ?? TerminalTool.DefaultShell;
        s.BrowserEnabled = browser.Switch.IsOn;
        s.ComputerUseEnabled = computer.Switch.IsOn;
        s.GuardrailsEnabled = guard.Switch.IsOn;
        s.FullAutoApprove = autoApprove.Switch.IsOn;
        s.DesktopAutoApprove = desktopAuto.Switch.IsOn;
        s.AutoCompact = compact.Switch.IsOn;
        s.SubagentsEnabled = subagents.Switch.IsOn;
        s.WebEnabled = web.Switch.IsOn;
        s.MicaEnabled = mica.Switch.IsOn;
        s.NotifyWhenAway = away.Switch.IsOn;
        s.CheckUpdates = updates.Switch.IsOn;
        if (!s.CheckUpdates) ViewModel.Update = null;
        if (googleKeyBox.Password.Trim() != Services.GoogleCloudSpeech.ReadKey()) Services.GoogleCloudSpeech.SaveKey(googleKeyBox.Password);
        if (azureKeyBox.Password.Trim() != Services.AzureSpeech.ReadKey()) Services.AzureSpeech.SaveKey(azureKeyBox.Password);
        ViewModel.SetVoice(ChosenEngine(), ChosenGeminiVoice(), ChosenGoogleVoice(), ChosenAzureVoice(), azureRegionBox.Text.Trim(), ChosenWindowsVoice(), ChosenLocalVoice().Name);

        // Claves editadas (por proveedor), proveedor y modelo elegidos.
        if (shownProvider is not null)
        {
            keys[shownProvider] = key.Password;
            chosenModels[shownProvider] = models.SelectedItem as string;
        }
        foreach (var (id, value) in keys)
            if (value != ViewModel.ReadApiKey(id)) ViewModel.SaveApiKeyFor(id, value);
        if (shownProvider is not null)
            await ViewModel.UseProviderAsync(shownProvider, chosenModels.GetValueOrDefault(shownProvider));

        if (themePicker.SelectedItem is string chosenTheme && chosenTheme != ViewModel.ThemeName) ViewModel.SetTheme(chosenTheme);
        else ApplyTheme(ViewModel.ThemeName);
        await ViewModel.ApplyCapabilitiesAsync();
    }

    /// <summary>Pincel según el tema Solarized activo (los recursos de tema leídos desde código siguen el tema del sistema).</summary>
    private SolidColorBrush ThemeBrush(uint dark, uint light)
    {
        var v = ViewModel.IsDark ? dark : light;
        return new SolidColorBrush(NexoraAI.Themes.ThemePalette.Translate(Windows.UI.Color.FromArgb((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v)));
    }

    private static TextBlock Header(string text) => new()
    {
        Text = text, Style = (Style)Application.Current.Resources["SectionLabel"], Margin = new Thickness(0, 6, 0, 0)
    };

    private static (StackPanel Panel, ToggleSwitch Switch) Toggle(string title, string description, bool value)
    {
        var toggle = new ToggleSwitch { IsOn = value, OnContent = "Activado", OffContent = "Desactivado" };
        var panel = new StackPanel { Spacing = 0 };
        panel.Children.Add(new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = description, FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(toggle);
        return (panel, toggle);
    }

    // ------------------------------------------------------------ Servidores MCP

    public async Task ShowAddMcpServerAsync()
    {
        var panel = new StackPanel { Spacing = 10, Width = 470 };
        var presets = new ComboBox { Header = "Plantilla", HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "Personalizado" };
        foreach (var preset in McpManager.Presets) presets.Items.Add($"{preset.Name} — {preset.Hint}");
        var name = new TextBox { Header = "Nombre" , PlaceholderText = "filesystem" };
        var command = new TextBox { Header = "Comando (stdio)", PlaceholderText = "npx, uvx, node, python, ruta a .exe…" };
        var args = new TextBox { Header = "Argumentos", PlaceholderText = "-y @modelcontextprotocol/server-filesystem ${workspace}" };
        var env = new TextBox { Header = "Variables de entorno (CLAVE=valor por línea)", AcceptsReturn = true, MinHeight = 60, TextWrapping = TextWrapping.Wrap };
        var url = new TextBox { Header = "…o URL de servidor HTTP (Streamable HTTP / SSE)", PlaceholderText = "https://…/mcp" };
        presets.SelectionChanged += (_, _) =>
        {
            if (presets.SelectedIndex < 0) return;
            var preset = McpManager.Presets[presets.SelectedIndex];
            name.Text = preset.Name;
            command.Text = preset.Command;
            args.Text = preset.Args;
            env.Text = preset.Name == "github" ? "GITHUB_PERSONAL_ACCESS_TOKEN=" : string.Empty;
            url.Text = string.Empty;
        };
        foreach (var element in new UIElement[] { presets, name, command, args, env, url }) panel.Children.Add(element);
        panel.Children.Add(new TextBlock
        {
            Text = "${workspace} se sustituye por la carpeta del proyecto activo. La configuración se guarda en mcp.json (formato compatible con Claude Desktop/Cursor); las variables de entorno se guardan en texto plano.",
            FontSize = 11.5, Opacity = 0.75, TextWrapping = TextWrapping.Wrap
        });

        var dialog = CreateDialog("Añadir servidor MCP", new ScrollViewer { Content = panel, MaxHeight = 560, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 14, 0) });
        dialog.PrimaryButtonText = "Añadir e iniciar";
        dialog.CloseButtonText = "Cancelar";
        dialog.DefaultButton = ContentDialogButton.Primary;
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
        if (string.IsNullOrWhiteSpace(name.Text) || (string.IsNullOrWhiteSpace(command.Text) && string.IsNullOrWhiteSpace(url.Text)))
        {
            Notify("Indica un nombre y un comando o una URL para el servidor MCP.", true);
            return;
        }
        var config = new McpServerConfig
        {
            Name = name.Text.Trim(),
            Command = string.IsNullOrWhiteSpace(url.Text) ? command.Text.Trim() : null,
            Args = string.IsNullOrWhiteSpace(url.Text) ? SplitArgs(args.Text) : null,
            Url = string.IsNullOrWhiteSpace(url.Text) ? null : url.Text.Trim(),
            // TextBox de WinUI separa las líneas con \r, no con \n.
            Env = env.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => line.Split('=', 2)).Where(p => p.Length == 2 && p[0].Length > 0)
                .GroupBy(p => p[0].Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Last()[1].Trim())
        };
        if (config.Env.Count == 0) config.Env = null;
        var state = await ViewModel.Mcp.AddAsync(config);
        if (state.Error is { } error) Notify($"No se pudo iniciar «{state.Name}»: {error}", true);
        else Notify($"Servidor MCP «{state.Name}» activo con {state.ToolCount} herramientas.");
    }

    private static List<string> SplitArgs(string text)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var c in text)
        {
            if (c == '"') { quoted = !quoted; continue; }
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (current.Length > 0) { result.Add(current.ToString()); current.Clear(); }
                continue;
            }
            current.Append(c);
        }
        if (current.Length > 0) result.Add(current.ToString());
        return result;
    }

    private async void McpServer_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not McpServerState server) return;
        if (server.Error is { } error && !server.IsRunning && !server.IsStarting)
            Notify($"{server.Name}: {error}", true);
        await ViewModel.ToggleMcpServerCommand.ExecuteAsync(server);
    }

    private async void McpLog_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not McpServerState server) return;
        string logs;
        lock (server.Logs) logs = string.Join('\n', server.Logs.TakeLast(120));
        var text = new TextBlock
        {
            Text = $"{server.Detail}\n{server.Error}\n\n{(logs.Length == 0 ? "(sin salida en stderr)" : logs)}",
            FontFamily = (FontFamily)Application.Current.Resources["MonoFont"], FontSize = 11.5, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap
        };
        var dialog = CreateDialog($"Registro · mcp:{server.Name}", new ScrollViewer { Content = text, MaxHeight = 480, Width = 520 });
        dialog.CloseButtonText = "Cerrar";
        await ShowDialogAsync(dialog);
    }

    private async void McpRemove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is McpServerState server) await ViewModel.RemoveMcpServerCommand.ExecuteAsync(server);
    }

    private async void EditMcpJson_Click(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(ViewModel.Mcp.ConfigPath)) ViewModel.Mcp.Save();
        await Launcher.LaunchUriAsync(new Uri(ViewModel.Mcp.ConfigPath));
        Notify("Tras editar mcp.json, reinicia Nexora para recargar los servidores.");
    }

    // ------------------------------------------------------------ Proyectos e hilos

    private void ProjectTree_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        switch (args.InvokedItem)
        {
            case ThreadNode thread: ViewModel.OpenThreadCommand.Execute(thread); break;
            case ProjectNode project:
                if (project == ViewModel.ActiveProject) project.IsExpanded = !project.IsExpanded;
                else ViewModel.SelectProjectCommand.Execute(project);
                break;
        }
    }

    private void ProjectNewThread_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ProjectNode project) return;
        if (project != ViewModel.ActiveProject) ViewModel.SelectProjectCommand.Execute(project);
        else ViewModel.NewThreadCommand.Execute(null);
    }

    private async void ProjectReveal_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is ProjectNode { Path.Length: > 0 } project)
            await Launcher.LaunchFolderPathAsync(project.Path);
    }

    private async void ProjectRemove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is ProjectNode project) await ViewModel.RemoveProjectCommand.ExecuteAsync(project);
    }

    private async void ThreadDelete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is ThreadNode thread) await ViewModel.DeleteThreadCommand.ExecuteAsync(thread);
    }

    // ------------------------------------------------------------ Composer y línea de tiempo

    private void PromptBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (!ctrl && HandleSkillMenuKey(e.Key)) e.Handled = true;
        else if (e.Key == VirtualKey.Enter && ctrl)
        {
            e.Handled = true;
            if (ViewModel.SendCommand.CanExecute(null)) ViewModel.SendCommand.Execute(null);
        }
        else if (e.Key == VirtualKey.Escape && ViewModel.IsRunning)
        {
            e.Handled = true;
            ViewModel.StopCommand.Execute(null);
        }
    }

    /// <summary>Ctrl+V: si el portapapeles trae una imagen (captura o archivo), se adjunta para que el agente la analice.</summary>
    private async void PromptBox_Paste(object sender, TextControlPasteEventArgs e)
    {
        try
        {
            var content = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            var formats = Windows.ApplicationModel.DataTransfer.StandardDataFormats.Bitmap;
            // Excel y Word copian también una imagen del texto: si hay texto, se pega el texto.
            if (content.Contains(formats) && !content.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text))
            {
                e.Handled = true;
                var reference = await content.GetBitmapAsync();
                using var stream = await reference.OpenReadAsync();
                ViewModel.AddImage(await Views.ImageImport.SaveAsync(stream));
                return;
            }
            if (content.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
            {
                var deferral = content.GetStorageItemsAsync();
                e.Handled = true;
                var items = await deferral;
                var pasted = false;
                foreach (var file in items.OfType<Windows.Storage.StorageFile>())
                {
                    if (AttachmentChip.IsImagePath(file.Path)) await ViewModel.AddImageFileAsync(file.Path);
                    else ViewModel.AttachFile(file.Path);
                    pasted = true;
                }
                if (!pasted && content.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text))
                    PromptBox.SelectedText = await content.GetTextAsync();
            }
        }
        catch (Exception error) { Notify("No se pudo pegar la imagen: " + error.Message, true); }
    }

    private async void OpenImage_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string path && File.Exists(path))
            await Launcher.LaunchFileAsync(await Windows.Storage.StorageFile.GetFileFromPathAsync(path));
    }

    private void DeliverQueued_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is QueuedPrompt item) ViewModel.DeliverNowCommand.Execute(item);
    }

    private void RemoveQueued_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is QueuedPrompt item) ViewModel.RemoveQueuedCommand.Execute(item);
    }

    private void RemoveAttachment_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is AttachmentChip chip) ViewModel.RemoveAttachmentCommand.Execute(chip);
    }

    private void TimelineScroller_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Ancho explícito: evita el desajuste medida/arreglo de MaxWidth dentro del ScrollViewer.
        TimelineRepeater.Width = Math.Max(320, Math.Min(920, e.NewSize.Width - 56));
    }

    private void TimelineScroller_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (e.IsIntermediate) return;
        _stickToBottom = TimelineScroller.VerticalOffset >= TimelineScroller.ScrollableHeight - 48;
        JumpToBottom.Visibility = _stickToBottom ? Visibility.Collapsed : Visibility.Visible;
    }

    private void JumpToBottom_Click(object sender, RoutedEventArgs e)
    {
        _stickToBottom = true;
        JumpToBottom.Visibility = Visibility.Collapsed;
        TimelineScroller.ChangeView(null, TimelineScroller.ScrollableHeight, null);
    }

    /// <summary>Auto-scroll: cualquier crecimiento del contenido (nuevos pasos, streaming o salida de terminal expandida)
    /// mantiene la vista anclada al final mientras el usuario no se haya desplazado hacia arriba.</summary>
    private void TimelineRepeater_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_stickToBottom) return;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            TimelineScroller.UpdateLayout();
            TimelineScroller.ChangeView(null, TimelineScroller.ScrollableHeight, null, disableAnimation: true);
        });
    }

    // ------------------------------------------------------------ Paneles

    private void SidebarSplitter_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
    {
        SidebarColumn.Width = new GridLength(Math.Clamp(SidebarColumn.ActualWidth + e.Delta.Translation.X, SidebarColumn.MinWidth, 460));
    }

    private void InspectorSplitter_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
    {
        InspectorColumn.Width = new GridLength(Math.Clamp(InspectorColumn.ActualWidth - e.Delta.Translation.X, InspectorColumn.MinWidth, Math.Max(InspectorColumn.MinWidth, LayoutRoot.ActualWidth - SidebarColumn.ActualWidth - 450)));
    }


    private void GitFile_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not GitFileItem file) return;
        ViewModel.SelectedGitFile = null;
        ViewModel.SelectedGitFile = file;
    }

    private void PlanBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        if (sender is TextBox box) ViewModel.NewPlanText = box.Text;
        ViewModel.AddPlanItemCommand.Execute(null);
    }

    private void PlanDelete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is PlanItemViewModel item) ViewModel.DeletePlanItemCommand.Execute(item);
    }
}





