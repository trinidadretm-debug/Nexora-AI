using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NexoraAI.Services;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace NexoraAI;

/// <summary>Habilidades del agente (SKILL.md): añadir, crear, editar, activar y quitar desde «⋯ Más → Habilidades».</summary>
public sealed partial class MainPage
{
    private async void Skills_Click(object sender, RoutedEventArgs e) => await ShowSkillsAsync();

    /// <summary>WinUI no admite un diálogo sobre otro: cada acción cierra la lista, hace su trabajo y la vuelve a abrir.</summary>
    private async Task ShowSkillsAsync()
    {
        string? message = null;
        var failed = false;
        while (true)
        {
            Func<Task<string?>>? next = null;
            var dialog = CreateDialog("Habilidades del agente", new Grid());
            void Do(Func<Task<string?>> action) { next = action; dialog.Hide(); }
            dialog.Content = SkillsPanel(Do, message, failed);
            dialog.Resources["ContentDialogMaxWidth"] = 720d;
            dialog.CloseButtonText = "Cerrar";
            await ShowDialogAsync(dialog);
            if (next is null) return;
            try { message = await next(); failed = false; if (message == UseSkill) return; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or OperationCanceledException)
            { message = "No se pudo completar: " + error.Message; failed = true; }
        }
    }

    private const string UseSkill = "\0usar";

    private StackPanel SkillsPanel(Action<Func<Task<string?>>> run, string? message, bool failed)
    {
        var panel = new StackPanel { Spacing = 10, Width = 620 };
        panel.Children.Add(Muted("Una habilidad es un archivo SKILL.md con instrucciones para un tipo de trabajo. El agente la carga cuando la tarea encaja, o cuando escribes /nombre en tu mensaje. Nexora trae las más habituales; puedes desactivarlas o personalizarlas. " +
                                 "Añade solo habilidades de confianza: el agente sigue lo que dicen, aunque no amplían sus permisos."));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(FlatButton("Pegar código…", () => run(PasteSkillAsync)));
        buttons.Children.Add(FlatButton("Añadir archivo…", () => run(AddSkillFileAsync)));
        buttons.Children.Add(FlatButton("Añadir carpeta…", () => run(AddSkillFolderAsync)));
        buttons.Children.Add(FlatButton("Crear nueva…", () => run(() => EditSkillAsync(null))));
        panel.Children.Add(buttons);
        if (!string.IsNullOrEmpty(message))
            panel.Children.Add(new TextBlock { Text = message, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Foreground = NexoraAI.Themes.ThemePalette.Brush(failed ? "SolRed" : "SolGreen") });
        if (!ViewModel.Settings.FileSystemEnabled)
            panel.Children.Add(new TextBlock { Text = "El agente no puede usarlas ahora: activa «Sistema de archivos» en MCP + Guardrails.", FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Foreground = NexoraAI.Themes.ThemePalette.Brush("SolRed") });

        var skills = SkillStore.List(ViewModel.Settings.WorkspacePath);
        if (skills.Count == 0) { panel.Children.Add(Muted("No hay habilidades. Pega el código de un SKILL.md, añade el archivo, un .zip o una carpeta, o crea la primera.")); return panel; }
        var list = new StackPanel { Spacing = 6, Padding = new Thickness(0, 0, 14, 0) };
        foreach (var skill in skills) list.Children.Add(SkillRow(skill, run));
        panel.Children.Add(new ScrollViewer { Content = list, MaxHeight = 380 });
        if (skills.Count > Agent.SessionTools.MaxSkills)
            panel.Children.Add(Muted($"El agente ve como máximo {Agent.SessionTools.MaxSkills} habilidades activas a la vez. Desactiva las que no uses."));
        return panel;
    }

    private Border SkillRow(Skill skill, Action<Func<Task<string?>>> run)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = "/" + skill.Name + (skill.Bundled ? "  · incluida" : skill.Own ? "  · tuya" : "  · de este proyecto"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontFamily = (FontFamily)Application.Current.Resources["MonoFont"], FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis });
        var description = Muted(skill.Description.Length == 0 ? "Sin descripción: el agente no sabrá cuándo usarla." : skill.Description);
        description.MaxLines = 2;
        description.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTipService.SetToolTip(description, skill.Description);
        text.Children.Add(description);
        row.Children.Add(text);

        var toggle = new ToggleSwitch { IsOn = !ViewModel.Settings.DisabledSkills.Contains(skill.Name, StringComparer.OrdinalIgnoreCase), OnContent = null, OffContent = null, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(toggle, "Activar " + skill.Name);
        toggle.Toggled += (_, _) => ViewModel.SetSkillEnabled(skill.Name, toggle.IsOn);
        Grid.SetColumn(toggle, 1);
        row.Children.Add(toggle);

        var menu = new MenuFlyout();
        void Item(string label, Action action) { var item = new MenuFlyoutItem { Text = label }; item.Click += (_, _) => action(); menu.Items.Add(item); }
        Item("Usar en el mensaje", () => run(() =>
        {
            ViewModel.SetSkillEnabled(skill.Name, true);
            PromptBox.Text = $"/{skill.Name} " + PromptBox.Text;
            PromptBox.SelectionStart = PromptBox.Text.Length;
            return Task.FromResult<string?>(UseSkill);
        }));
        if (skill.Own || skill.Bundled) Item(skill.Own ? "Editar…" : "Personalizar…", () => run(() => EditSkillAsync(skill)));
        Item("Abrir su carpeta", () => _ = Launcher.LaunchFolderPathAsync(skill.Folder));
        if (skill.Own) Item("Quitar", () => run(async () =>
        {
            if (!await ConfirmAsync("Quitar habilidad", $"«{skill.Name}» y sus archivos se enviarán a la Papelera. Si Nexora trae una con el mismo nombre, volverá a usarse esa.", "Quitar")) return null;
            SkillStore.Remove(skill);
            return $"«{skill.Name}» está en la Papelera.";
        }));
        var more = new Button { Content = new FontIcon { Glyph = "\uE712", FontSize = 12 }, Flyout = menu, Style = (Style)Application.Current.Resources["GhostButton"], Width = 30, Height = 30, Padding = new Thickness(0) };
        AutomationProperties.SetName(more, "Acciones de " + skill.Name);
        Grid.SetColumn(more, 2);
        row.Children.Add(more);
        return new Border { Child = row, Padding = new Thickness(12, 6, 8, 6), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), BorderBrush = NexoraAI.Themes.ThemePalette.Brush("SolLineStrong") };
    }

    private async Task<string?> AddSkillFileAsync()
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Downloads };
        foreach (var type in new[] { ".md", ".zip", ".skill" }) picker.FileTypeFilter.Add(type);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainAppWindow!));
        return await picker.PickSingleFileAsync() is { } file ? await InstallSkillsAsync(file.Path) : null;
    }

    private async Task<string?> AddSkillFolderAsync()
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainAppWindow!));
        return await picker.PickSingleFolderAsync() is { } folder ? await InstallSkillsAsync(folder.Path) : null;
    }

    private async Task<string?> InstallSkillsAsync(string path)
    {
        using var import = await Task.Run(() => SkillStore.Open(path));
        return await InstallSkillsAsync(import);
    }

    private async Task<string?> PasteSkillAsync()
    {
        var error = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = NexoraAI.Themes.ThemePalette.Brush("SolRed") };
        var body = new TextBox
        {
            Header = "Código del SKILL.md", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 340, MaxLength = SkillStore.MaxText,
            FontFamily = (FontFamily)Application.Current.Resources["MonoFont"], FontSize = 12, PlaceholderText = "---\nname: revisar-php\ndescription: Al revisar código PHP\n---\n\n1. Lee primero…"
        };
        ScrollViewer.SetVerticalScrollBarVisibility(body, ScrollBarVisibility.Auto);
        var name = new TextBox { Header = "Nombre (opcional si el código ya lo trae)" };
        var content = new StackPanel { Spacing = 10, Width = 560 };
        foreach (var element in new UIElement[] { body, name, error }) content.Children.Add(element);
        while (true)
        {
            var dialog = CreateDialog("Pegar SKILL.md", content);
            dialog.Resources["ContentDialogMaxWidth"] = 720d;
            dialog.PrimaryButtonText = "Añadir";
            dialog.CloseButtonText = "Cancelar";
            dialog.Opened += (_, _) => body.Focus(FocusState.Programmatic);
            var accepted = await ShowDialogAsync(dialog) == ContentDialogResult.Primary;
            dialog.Content = null;
            if (!accepted) return null;
            try
            {
                using var import = SkillStore.OpenText(body.Text, name.Text);
                // Si no quiere reemplazar la que ya existe, vuelve al texto pegado para cambiar el nombre.
                if (await InstallSkillsAsync(import) is { } done) return done;
                error.Text = string.Empty;
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException) { error.Text = "No se pudo añadir: " + failure.Message; }
        }
    }

    private async Task<string?> InstallSkillsAsync(SkillStore.Import import)
    {
        var names = string.Join(", ", import.Items.Select(i => i.Name));
        var existing = import.Existing;
        if ((import.Items.Count > 1 || existing.Count > 0) && !await ConfirmAsync("Añadir habilidades", $"Se añadirán {import.Items.Count}: {names}." +
                (existing.Count == 0 ? string.Empty : $"\n\nYa existen y se reemplazarán (la versión actual va a la Papelera): {string.Join(", ", existing)}."), "Añadir")) return null;
        await Task.Run(() => SkillStore.Install(import));
        return $"Añadida{(import.Items.Count == 1 ? string.Empty : "s")}: {names}.";
    }

    private async Task<string?> EditSkillAsync(Skill? skill)
    {
        var error = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = NexoraAI.Themes.ThemePalette.Brush("SolRed") };
        var name = new TextBox { Header = "Nombre", PlaceholderText = "revisar-php" };
        var description = new TextBox { Header = "Cuándo debe usarla el agente", PlaceholderText = "Al revisar o corregir código PHP del proyecto", TextWrapping = TextWrapping.Wrap };
        // Al editar se muestra el archivo completo, para no perder campos de la cabecera.
        var body = new TextBox
        {
            Header = skill is null ? "Instrucciones" : "SKILL.md", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = skill is null ? 260 : 400, MaxLength = SkillStore.MaxText,
            FontFamily = (FontFamily)Application.Current.Resources["MonoFont"], FontSize = 12, PlaceholderText = "1. Lee primero…\n2. Comprueba…",
            Text = skill is null ? string.Empty : SkillStore.ReadText(skill.Path).ReplaceLineEndings("\r")
        };
        ScrollViewer.SetVerticalScrollBarVisibility(body, ScrollBarVisibility.Auto);
        var content = new StackPanel { Spacing = 10, Width = 560 };
        if (skill is null) { content.Children.Add(name); content.Children.Add(description); }
        content.Children.Add(body);
        content.Children.Add(error);
        while (true)
        {
            var dialog = CreateDialog(skill is null ? "Crear habilidad" : skill.Bundled ? $"Personalizar «{skill.Name}» (se guarda tu copia)" : $"Editar «{skill.Name}»", content);
            dialog.Resources["ContentDialogMaxWidth"] = 720d;
            dialog.PrimaryButtonText = "Guardar";
            dialog.CloseButtonText = "Cancelar";
            var accepted = await ShowDialogAsync(dialog) == ContentDialogResult.Primary;
            dialog.Content = null;
            if (!accepted) return null;
            var id = skill?.Name ?? SkillStore.Slug(name.Text);
            if (id.Length == 0) { error.Text = "Escribe un nombre."; continue; }
            if (skill is null && string.IsNullOrWhiteSpace(description.Text)) { error.Text = "Explica cuándo debe usarla: así sabe el agente cuándo cargarla."; continue; }
            if (string.IsNullOrWhiteSpace(body.Text)) { error.Text = "Escribe las instrucciones."; continue; }
            if (skill is null && Directory.Exists(System.IO.Path.Combine(SkillStore.OwnFolder, id))) { error.Text = $"Ya existe «{id}». Elige otro nombre o edita la que tienes."; continue; }
            try { SkillStore.Save(id, skill is null ? SkillStore.Compose(id, description.Text, body.Text.ReplaceLineEndings("\n")) : body.Text); }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException) { error.Text = "No se pudo guardar: " + failure.Message; continue; }
            return $"Guardada: {id}.";
        }
    }

    // ------------------------------------------------------------ Menú «/» del mensaje

    private List<Skill> _menuSkills = [];

    /// <summary>Al escribir «/» al principio del mensaje aparecen las habilidades activas; se filtran mientras se escribe.</summary>
    private void PromptBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var text = PromptBox.Text;
        if (!text.StartsWith('/') || text.Any(char.IsWhiteSpace) || !ViewModel.Settings.FileSystemEnabled) { SkillMenu.Visibility = Visibility.Collapsed; return; }
        if (SkillMenu.Visibility == Visibility.Collapsed) _menuSkills = SkillStore.Enabled(ViewModel.Settings);
        var typed = text[1..];
        // Primero las que empiezan igual y después las que lo contienen en el nombre o la descripción.
        var matches = _menuSkills.Where(s => s.Name.StartsWith(typed, StringComparison.OrdinalIgnoreCase))
            .Concat(_menuSkills.Where(s => s.Name.Contains(typed, StringComparison.OrdinalIgnoreCase)))
            .Concat(_menuSkills.Where(s => typed.Length > 2 && s.Description.Contains(typed, StringComparison.CurrentCultureIgnoreCase))).Distinct().ToList();
        SkillMenuList.Items.Clear();
        foreach (var skill in matches)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new TextBlock { Text = "/" + skill.Name, FontFamily = (FontFamily)Application.Current.Resources["MonoFont"], FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            var description = Muted(skill.Description);
            description.TextWrapping = TextWrapping.NoWrap;
            description.TextTrimming = TextTrimming.CharacterEllipsis;
            description.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(description, 1);
            row.Children.Add(description);
            var item = new ListViewItem { Content = row, Tag = skill.Name, MinHeight = 32, Padding = new Thickness(10, 0, 10, 0), HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(item, "/" + skill.Name);
            SkillMenuList.Items.Add(item);
        }
        SkillMenuList.SelectedIndex = matches.Count > 0 ? 0 : -1;
        SkillMenu.Visibility = matches.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SkillMenu_ItemClick(object sender, ItemClickEventArgs e)
    {
        // ItemClick entrega el contenido del ListViewItem, no el propio elemento.
        if (SkillMenuList.Items.OfType<ListViewItem>().FirstOrDefault(i => ReferenceEquals(i.Content, e.ClickedItem) || ReferenceEquals(i, e.ClickedItem)) is { } item) PickSkill(item);
    }

    private void PickSkill(ListViewItem item)
    {
        PromptBox.Text = $"/{item.Tag} ";
        PromptBox.SelectionStart = PromptBox.Text.Length;
        SkillMenu.Visibility = Visibility.Collapsed;
        PromptBox.Focus(FocusState.Programmatic);
    }

    /// <summary>Teclas del menú «/»: flechas, Intro o Tab para elegir y Esc para cerrarlo.</summary>
    private bool HandleSkillMenuKey(VirtualKey key)
    {
        if (SkillMenu.Visibility != Visibility.Visible) return false;
        var count = SkillMenuList.Items.Count;
        switch (key)
        {
            case VirtualKey.Down or VirtualKey.Up:
                SkillMenuList.SelectedIndex = (SkillMenuList.SelectedIndex + (key == VirtualKey.Down ? 1 : count - 1)) % count;
                SkillMenuList.ScrollIntoView(SkillMenuList.SelectedItem);
                return true;
            case VirtualKey.Enter or VirtualKey.Tab when SkillMenuList.SelectedItem is ListViewItem item:
                PickSkill(item);
                return true;
            case VirtualKey.Escape:
                SkillMenu.Visibility = Visibility.Collapsed;
                return true;
            default: return false;
        }
    }

    private static TextBlock Muted(string text) => new() { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = NexoraAI.Themes.ThemePalette.Brush("SolTextMuted") };

    private static Button FlatButton(string text, Action click)
    {
        var button = new Button { Content = text, Style = (Style)Application.Current.Resources["FlatButton"] };
        button.Click += (_, _) => click();
        return button;
    }
}
