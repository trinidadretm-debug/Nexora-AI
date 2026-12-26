using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using NexoraAI.ViewModels;
using Windows.System;

namespace NexoraAI;

/// <summary>Panel derecho: barra de iconos, navegador integrado, explorador de archivos y servidores.</summary>
public sealed partial class MainPage
{
    private static readonly HashSet<string> HiddenEntries = new(StringComparer.OrdinalIgnoreCase) { ".git", ".nexora" };
    private int _inspectorIndex;
    private bool _browserReady;
    private string? _pendingUrl;
    private string? _filesRoot;
    private FileEntry? _previewFile;
    private CancellationTokenSource? _fileSearch;

    private void InitializePanels()
    {
        ViewModel.BrowseRequested += url => _ = NavigateBrowserAsync(url, show: false);
        Views.SpeechReader.Changed += OnSpeechChanged;
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ViewModel.ActiveProject) && _inspectorIndex == 4) LoadFileTree(force: true);
            if (e.PropertyName == nameof(ViewModel.GitRefreshText)) RefreshGitBadges(_fileRoots);
            // Al cambiar de tema se recrean las filas (iconos y colores calculados para el tema nuevo) y la vista previa.
            if (e.PropertyName == nameof(ViewModel.ThemeName)) { SelectInspector(_inspectorIndex); if (_fileRoots.Count > 0) LoadFileTree(force: true); if (_previewFile is { } shown) ShowFilePreview(shown); }
        };
        SelectInspector(4);
        ViewModel.BrowserTools.Page = new PanelBrowser(this);
    }

    // ------------------------------------------------------------ Barra de iconos

    private void InspectorTab_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string tag && int.TryParse(tag, out var index)) SelectInspector(index);
    }

    public void ShowInspectorTab(int index) => SelectInspector(index);

    private void SelectInspector(int index)
    {
        _inspectorIndex = index;
        ChangesPanel.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        ToolsPanel.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        PlanPanel.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        BrowserPanel.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;
        FilesPanel.Visibility = index == 4 ? Visibility.Visible : Visibility.Collapsed;
        ServersPanel.Visibility = index == 5 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var button in InspectorTabs.Children.OfType<Button>())
        {
            var active = button.Tag is string tag && tag == index.ToString();
            // El estilo del botón fija el color en su plantilla: se aplica directamente al icono.
            var brush = NexoraAI.Themes.ThemePalette.Brush(active ? "SolTextBright" : "SolTextMuted");
            if (button.Content is FontIcon icon) icon.Foreground = brush;
            else if (button.Content is TextBlock text) text.Foreground = brush;
            button.Background = active
                ? new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0x55, 0x26, 0x8B, 0xD2))
                : new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
            button.BorderBrush = active ? (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SolBlue"] : null;
            button.BorderThickness = new Thickness(active ? 1 : 0);
        }
        switch (index)
        {
            case 1: ViewModel.RefreshToolInventory(); break;
            case 3: _ = EnsureBrowserAsync(); break;
            case 4: LoadFileTree(force: false); break;
            case 5: ViewModel.RefreshDevServers(); break;
        }
    }

    private async void InspectorRefresh_Click(object sender, RoutedEventArgs e)
    {
        switch (_inspectorIndex)
        {
            case 3: if (_browserReady && Browser.Source is not null) Browser.Reload(); break;
            case 5: ViewModel.RefreshDevServers(); break;
            case 4: LoadFileTree(force: true); await ViewModel.RefreshGitCommand.ExecuteAsync(null); break;
            default:
                ViewModel.RefreshToolInventory();
                await ViewModel.RefreshGitCommand.ExecuteAsync(null);
                break;
        }
    }

    // ------------------------------------------------------------ Ampliar / plegar el panel

    private double _inspectorNormalWidth = 320;
    private bool _inspectorExpanded;

    private void InspectorExpand_Click(object sender, RoutedEventArgs e)
    {
        if (!_inspectorExpanded)
        {
            _inspectorNormalWidth = InspectorColumn.ActualWidth > 0 ? InspectorColumn.ActualWidth : 320;
            // Ocupa la mayor parte de la ventana, dejando sitio mínimo al chat (su MinWidth es 440).
            var available = LayoutRoot.ActualWidth - SidebarColumn.ActualWidth - 450;
            InspectorColumn.Width = new GridLength(Math.Max(_inspectorNormalWidth, available));
        }
        else InspectorColumn.Width = new GridLength(_inspectorNormalWidth);
        _inspectorExpanded = !_inspectorExpanded;
        InspectorExpandIcon.Glyph = _inspectorExpanded ? "" : "";
        ToolTipService.SetToolTip(InspectorExpand, _inspectorExpanded ? "Restaurar tamaño" : "Ampliar panel");
    }

    private void InspectorCollapse_Click(object sender, RoutedEventArgs e)
    {
        if (!_inspectorExpanded && InspectorColumn.ActualWidth > 0) _inspectorNormalWidth = InspectorColumn.ActualWidth;
        _inspectorExpanded = false;
        InspectorExpandIcon.Glyph = "";
        InspectorColumn.MinWidth = 0;
        InspectorColumn.Width = new GridLength(0);
        InspectorSplitter.Visibility = Visibility.Collapsed;
        InspectorReopen.Visibility = Visibility.Visible;
    }

    private void InspectorReopen_Click(object sender, RoutedEventArgs e)
    {
        InspectorColumn.MinWidth = 250;
        InspectorColumn.Width = new GridLength(Math.Max(250, _inspectorNormalWidth));
        InspectorSplitter.Visibility = Visibility.Visible;
        InspectorReopen.Visibility = Visibility.Collapsed;
    }

    // ------------------------------------------------------------ Navegador

    private Task? _browserStart;

    /// <summary>Una sola inicialización aunque se pida varias veces a la vez (duplicaría los eventos).</summary>
    private Task EnsureBrowserAsync() =>
        _browserReady ? Task.CompletedTask
        : _browserStart is { IsCompleted: false } running ? running
        : _browserStart = StartBrowserAsync();

    private async Task StartBrowserAsync()
    {
        try
        {
            // Perfil propio en la carpeta de datos (la carpeta de instalación puede no ser escribible).
            Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(Services.AppStateStore.DataDirectory, "webview"));
            await Browser.EnsureCoreWebView2Async();
            await Browser.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(NexoraAI.Agent.BrowserTools.ErrorCollector);
            _browserReady = true;
            Browser.CoreWebView2.HistoryChanged += (_, _) => UpdateBrowserButtons();
            Browser.CoreWebView2.SourceChanged += (_, _) => BrowserAddress.Text = Browser.CoreWebView2.Source;
            Browser.CoreWebView2.NewWindowRequested += (_, args) =>
            {
                // Las ventanas nuevas se abren en el mismo panel.
                args.Handled = true;
                Browser.CoreWebView2.Navigate(args.Uri);
            };
            if (_pendingUrl is { } url) { _pendingUrl = null; Navigate(url); }
        }
        catch (Exception error)
        {
            Notify("No se pudo iniciar el navegador integrado (WebView2): " + error.Message, true);
        }
    }

    private async Task NavigateBrowserAsync(string url, bool show)
    {
        if (show) SelectInspector(3);
        if (!_browserReady)
        {
            _pendingUrl = url;
            BrowserAddress.Text = url;
            if (_inspectorIndex == 3) await EnsureBrowserAsync();
            return;
        }
        Navigate(url);
    }

    private void Navigate(string text)
    {
        var url = text.Trim();
        if (url.Length == 0) return;
        if (!url.Contains("://", StringComparison.Ordinal))
            url = (url.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) || url.StartsWith("127.", StringComparison.Ordinal) ? "http://" : "https://") + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) { Notify("Dirección no válida: " + text, true); return; }
        BrowserEmpty.Visibility = Visibility.Collapsed;
        Browser.Visibility = Visibility.Visible;
        BrowserAddress.Text = uri.ToString();
        Browser.Source = uri;
    }

    private void UpdateBrowserButtons()
    {
        BrowserBack.IsEnabled = _browserReady && Browser.CanGoBack;
        BrowserForward.IsEnabled = _browserReady && Browser.CanGoForward;
    }

    private async void BrowserAddress_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        await EnsureBrowserAsync();
        if (_browserReady) Navigate(BrowserAddress.Text);
    }

    private void BrowserBack_Click(object sender, RoutedEventArgs e) { if (_browserReady && Browser.CanGoBack) Browser.GoBack(); }
    private void BrowserForward_Click(object sender, RoutedEventArgs e) { if (_browserReady && Browser.CanGoForward) Browser.GoForward(); }
    private void BrowserReload_Click(object sender, RoutedEventArgs e) { if (_browserReady && Browser.Source is not null) Browser.Reload(); }

    private async void BrowserExternal_Click(object sender, RoutedEventArgs e)
    {
        var target = _browserReady ? Browser.Source?.ToString() : BrowserAddress.Text;
        if (!string.IsNullOrWhiteSpace(target) && Uri.TryCreate(target, UriKind.Absolute, out var uri)) await Launcher.LaunchUriAsync(uri);
    }

    // ------------------------------------------------------------ Archivos

    private readonly System.Collections.ObjectModel.ObservableCollection<FileEntry> _fileRoots = [];

    private void LoadFileTree(bool force)
    {
        var root = ViewModel.WorkspaceRoot;
        if (!force && root == _filesRoot && _fileRoots.Count > 0) return;
        _filesRoot = root;
        _fileRoots.Clear();
        FileTree.ItemsSource ??= _fileRoots;
        FilesEmpty.Visibility = root is null ? Visibility.Visible : Visibility.Collapsed;
        if (root is null) return;
        foreach (var entry in ReadEntries(root, root)) { entry.GitBadge = ViewModel.GitBadgeFor(entry); _fileRoots.Add(entry); }
    }

    private void RefreshGitBadges(IEnumerable<FileEntry> entries)
    {
        foreach (var entry in entries)
        {
            entry.GitBadge = ViewModel.GitBadgeFor(entry);
            if (entry.Children.Count > 0) RefreshGitBadges(entry.Children);
        }
    }

    private static List<FileEntry> ReadEntries(string directory, string root)
    {
        try
        {
            var dirs = Directory.EnumerateDirectories(directory).Where(d => !HiddenEntries.Contains(Path.GetFileName(d)))
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).Select(d => new FileEntry(d, true, root));
            var files = Directory.EnumerateFiles(directory).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).Take(2_000)
                .Select(f => new FileEntry(f, false, root));
            return dirs.Concat(files).ToList();
        }
        catch (Exception) { return []; }
    }

    private void FileTree_Expanding(TreeView sender, TreeViewExpandingEventArgs args)
    {
        if (args.Item is FileEntry entry) LoadChildren(entry);
    }

    /// <summary>Carga los hijos de una carpeta la primera vez (Expanding no se dispara al desplegar desde código).</summary>
    private void LoadChildren(FileEntry entry)
    {
        if (!entry.IsDirectory || !entry.HasUnrealizedChildren) return;
        foreach (var child in ReadEntries(entry.FullPath, entry.Root)) { child.GitBadge = ViewModel.GitBadgeFor(child); entry.Children.Add(child); }
        entry.HasUnrealizedChildren = false;
    }

    private void FileTree_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        if (args.InvokedItem is not FileEntry entry) return;
        if (entry.IsDirectory)
        {
            LoadChildren(entry);
            entry.IsExpanded = !entry.IsExpanded;
            return;
        }
        ShowFilePreview(entry);
    }
    private void ShowFilePreview(FileEntry entry)
    {
        _previewFile = entry;
        FilePreviewTitle.Text = entry.RelativePath;
        FilePreviewHeader.Visibility = Visibility.Visible;
        FilePreviewRow.Height = new GridLength(1.2, GridUnitType.Star);
        try
        {
            var info = new FileInfo(entry.FullPath);
            if (AttachmentChip.IsImagePath(entry.FullPath)) SetPreviewMessage($"[imagen · {info.Length / 1024.0:N1} KB] Ábrela con el botón de abrir o adjúntala al prompt.");
            else if (info.Length > 1_500_000) SetPreviewMessage($"[archivo de {info.Length / 1024.0:N0} KB: demasiado grande para la vista previa]");
            else
            {
                var text = File.ReadAllText(entry.FullPath);
                if (text.AsSpan(0, Math.Min(text.Length, 4096)).Contains('\0')) { SetPreviewMessage("[archivo binario]"); return; }
                var dark = ViewModel.IsDark;
                var (code, numbers, truncated) = Views.SyntaxHighlighter.Build(text, entry.Name, dark);
                FilePreviewCode.Foreground = Views.SyntaxHighlighter.PlainBrush(dark);
                FilePreviewLines.Foreground = Views.SyntaxHighlighter.LineNumberBrush(dark);
                FilePreviewScroll.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(dark ? Microsoft.UI.ColorHelper.FromArgb(0xFF, 0x1E, 0x1E, 0x1E) : Microsoft.UI.Colors.White);
                FilePreviewCode.Blocks.Clear();
                FilePreviewCode.Blocks.Add(code);
                FilePreviewLines.Text = numbers;
                if (truncated) FilePreviewTitle.Text += $"  (primeras {Views.SyntaxHighlighter.MaxLines:N0} líneas)";
                FilePreviewScroll.ChangeView(0, 0, null, true);
            }
        }
        catch (Exception error) { SetPreviewMessage("[no se pudo leer: " + error.Message + "]"); }
    }

    private void SetPreviewMessage(string message)
    {
        FilePreviewCode.Blocks.Clear();
        var paragraph = new Microsoft.UI.Xaml.Documents.Paragraph();
        paragraph.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = message });
        FilePreviewCode.Blocks.Add(paragraph);
        FilePreviewLines.Text = string.Empty;
    }
    private void FilePreviewClose_Click(object sender, RoutedEventArgs e)
    {
        _previewFile = null;
        FilePreviewHeader.Visibility = Visibility.Collapsed;
        FilePreviewRow.Height = new GridLength(0);
        FilePreviewCode.Blocks.Clear();
        FilePreviewLines.Text = string.Empty;
    }

    private void FileAttach_Click(object sender, RoutedEventArgs e)
    {
        if (_previewFile is null) return;
        ViewModel.AttachFile(_previewFile.FullPath);
        Notify($"Adjuntado al prompt: @{_previewFile.Name}");
    }

    private void FileCopyPath_Click(object sender, RoutedEventArgs e)
    {
        if (_previewFile is null) return;
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(_previewFile.FullPath);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
    }

    private async void FileOpen_Click(object sender, RoutedEventArgs e)
    {
        if (_previewFile is null || !File.Exists(_previewFile.FullPath)) return;
        await Launcher.LaunchFileAsync(await Windows.Storage.StorageFile.GetFileFromPathAsync(_previewFile.FullPath));
    }

    private async void FilesReveal_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.WorkspaceRoot is { } root) await Launcher.LaunchFolderPathAsync(root);
    }

    private async void FileFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        _fileSearch?.Cancel();
        var query = FileFilter.Text.Trim();
        var root = ViewModel.WorkspaceRoot;
        if (query.Length == 0 || root is null)
        {
            FileSearchResults.Visibility = Visibility.Collapsed;
            FileTree.Visibility = Visibility.Visible;
            return;
        }
        var cts = _fileSearch = new CancellationTokenSource();
        try
        {
            await Task.Delay(180, cts.Token);
            var results = await Task.Run(() => SearchFiles(root, query, cts.Token), cts.Token);
            if (cts.IsCancellationRequested) return;
            FileSearchResults.ItemsSource = results;
            FileSearchResults.Visibility = Visibility.Visible;
            FileTree.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException) { }
    }

    private static List<FileEntry> SearchFiles(string root, string query, CancellationToken token)
    {
        var results = new List<FileEntry>();
        var pending = new Stack<string>([root]);
        var skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".git", ".nexora", "node_modules", "vendor", "bin", "obj", ".venv", "venv", "__pycache__" };
        while (pending.Count > 0 && results.Count < 300)
        {
            token.ThrowIfCancellationRequested();
            var dir = pending.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                    if (Path.GetFileName(file).Contains(query, StringComparison.OrdinalIgnoreCase)) results.Add(new FileEntry(file, false, root));
                foreach (var sub in Directory.EnumerateDirectories(dir))
                    // Los enlaces y junctions pueden formar ciclos.
                    if (!skipped.Contains(Path.GetFileName(sub)) && (File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0) pending.Push(sub);
            }
            catch (Exception) { }
        }
        return results.OrderBy(r => r.RelativePath.Length).ToList();
    }

    private void FileSearchResults_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is FileEntry entry) ShowFilePreview(entry);
    }

    // ------------------------------------------------------------ Dictado por micrófono

    private Views.Dictation? _dictation;
    private bool _dictationBusy;

    private async void MicButton_Click(object sender, RoutedEventArgs e)
    {
        if (_dictation?.IsListening == true) { DictationText.Text = "Escribiendo lo último…"; _dictation.Stop(); return; }
        if (_dictationBusy) return;
        _dictationBusy = true;
        try
        {
            if (!Views.Dictation.IsInstalled && !await InstallDictationAsync()) return;
            _dictation ??= CreateDictation();
            Views.SpeechReader.Stop();   // que la lectura en voz alta no se cuele en el dictado
            SetDictating(true);
            if (await _dictation.StartAsync() is { } problem) { SetDictating(false); Notify(problem, true); }
        }
        catch (Exception error) { SetDictating(false); Notify("No se pudo iniciar el dictado: " + error.Message, true); }
        finally { _dictationBusy = false; }
    }

    /// <summary>La primera vez se baja el modelo, con permiso del usuario y mostrando el avance.</summary>
    private async Task<bool> InstallDictationAsync()
    {
        var pack = Services.LocalSpeech.Dictation;
        var dialog = CreateDialog("Preparar el dictado", new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = $"Para escribir lo que dices, Nexora necesita descargar una sola vez {pack.Megabytes} MB (sherpa-onnx y el modelo Parakeet de NVIDIA, desde GitHub).\n\nDespués funciona sin Internet, es gratis y tu voz no sale de este PC."
        });
        dialog.PrimaryButtonText = "Descargar";
        dialog.CloseButtonText = "Ahora no";
        dialog.DefaultButton = ContentDialogButton.Primary;
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return false;
        DictationBar.Visibility = Visibility.Visible;
        DictationLevel.Value = 0;
        DictationText.Text = "Descargando el dictado…";
        try
        {
            var progress = new Progress<int>(percent => { DictationLevel.Value = percent; DictationText.Text = percent < 99 ? $"Descargando el dictado… {percent} %" : "Preparando el dictado…"; });
            await Task.Run(() => Services.LocalSpeech.InstallAsync(pack, progress));
            return true;
        }
        catch (Exception error) { Notify($"No se pudo descargar el dictado ({error.Message}). Pulsa el micrófono para reintentarlo.", true); return false; }
        finally { DictationBar.Visibility = Visibility.Collapsed; }
    }

    private Views.Dictation CreateDictation()
    {
        var dictation = new Views.Dictation();
        dictation.Level += (level, speaking) => DispatcherQueue.TryEnqueue(() =>
        {
            if (!dictation.IsListening) return;
            DictationLevel.Value = level * 100;
            DictationText.Text = speaking ? "Te oigo… se escribe al hacer una pausa." : "Escuchando… habla y lo escribo en el mensaje.";
        });
        dictation.Final += text => DispatcherQueue.TryEnqueue(() =>
        {
            // Cada frase reconocida se añade al mensaje (con espacio y mayúscula inicial si empieza el texto).
            var current = ViewModel.PromptText ?? string.Empty;
            var sentence = text.Trim();
            if (current.Length == 0 && sentence.Length > 0) sentence = char.ToUpper(sentence[0]) + sentence[1..];
            ViewModel.PromptText = current.Length == 0 || current.EndsWith(' ') || current.EndsWith('\n') ? current + sentence : current + " " + sentence;
            PromptBox.SelectionStart = PromptBox.Text.Length;
        });
        dictation.Stopped += reason => DispatcherQueue.TryEnqueue(() =>
        {
            if (!dictation.IsListening) SetDictating(false);   // puede haberse vuelto a pulsar mientras escribía lo último
            if (reason is not null) Notify(reason, true);
        });
        return dictation;
    }

    private void SetDictating(bool on)
    {
        Views.SpeechReader.Muted = on;
        DictationBar.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        DictationLevel.Value = 0;
        DictationText.Text = "Escuchando… habla y lo escribo en el mensaje.";
        MicIcon.Foreground = NexoraAI.Themes.ThemePalette.Brush(on ? "SolOnAccent" : "SolText");
        MicButton.Background = on ? NexoraAI.Themes.ThemePalette.Brush("SolRed") : new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
        ToolTipService.SetToolTip(MicButton, on ? "Dejar de dictar" : "Dictar con el micrófono");
        if (on) PromptBox.Focus(FocusState.Programmatic);
    }

    // ------------------------------------------------------------ Acciones de la respuesta final

    private void FinalCopy_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not AssistantFinalItem item) return;
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(item.Text);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
        Notify("Respuesta copiada al portapapeles.");
    }

    private async void FinalSpeak_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not AssistantFinalItem item) return;
        try { await Views.SpeechReader.ToggleAsync(item, item.Text); }
        catch (Exception error) { Notify("No se pudo leer en voz alta: " + error.Message, true); }
    }

    /// <summary>Mantiene el icono de altavoz/detener de cada respuesta según lo que esté sonando.</summary>
    private void OnSpeechChanged(object? owner) => DispatcherQueue.TryEnqueue(() =>
    {
        foreach (var item in ViewModel.Timeline.OfType<AssistantFinalItem>()) item.IsSpeaking = ReferenceEquals(item, owner);
    });

    // ------------------------------------------------------------ Servidores

    private void ServerBrowse_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is DevServerItem { HasUrl: true } item) _ = NavigateBrowserAsync(item.Url!, show: true);
    }

    private void ServerLogs_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is DevServerItem item) ViewModel.ShowDevServerLogsCommand.Execute(item);
    }

    private void ServerStop_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is DevServerItem item) ViewModel.StopDevServerCommand.Execute(item);
    }
}
