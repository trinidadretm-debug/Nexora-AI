using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace NexoraAI;

/// <summary>Exportar / importar la configuración directamente desde la pantalla principal (botón «⋯ Más»).</summary>
public sealed partial class MainPage
{
    private async void ExportConfig_Click(object sender, RoutedEventArgs e)
    {
        var includeHistory = new CheckBox { Content = "Incluir proyectos e hilos", IsChecked = true };
        var includeKeys = new CheckBox { Content = "Incluir claves API y secretos MCP (cifrados con contraseña)" };
        var password = new PasswordBox { PlaceholderText = "Contraseña (mínimo 6 caracteres)", IsEnabled = false };
        var repeat = new PasswordBox { PlaceholderText = "Repite la contraseña", IsEnabled = false };
        includeKeys.Checked += (_, _) => { password.IsEnabled = repeat.IsEnabled = true; };
        includeKeys.Unchecked += (_, _) => { password.IsEnabled = repeat.IsEnabled = false; };
        var hint = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = NexoraAI.Themes.ThemePalette.Brush("SolTextMuted"),
            Text = "Se guardan tus ajustes (tema, proveedor, modelo, voz, Acceso total…) y los servidores MCP en un archivo .zip para llevarlos a otro PC. " +
                   "Las rutas de los proyectos deben existir allí. Las claves API y los secretos MCP (env y headers) nunca se guardan en claro: solo viajan cifrados con tu contraseña; sin ella se omiten." };
        var error = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = NexoraAI.Themes.ThemePalette.Brush("SolRed") };
        var content = new StackPanel { Spacing = 10, Width = 440 };
        foreach (var element in new UIElement[] { hint, includeHistory, includeKeys, password, repeat, error }) content.Children.Add(element);

        while (true)
        {
            var dialog = CreateDialog("⬆ Exportar configuración", content);
            dialog.PrimaryButtonText = "Exportar…";
            dialog.CloseButtonText = "Cancelar";
            dialog.DefaultButton = ContentDialogButton.Primary;
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
            if (includeKeys.IsChecked == true && password.Password.Length < 6) { error.Text = "La contraseña debe tener al menos 6 caracteres."; continue; }
            if (includeKeys.IsChecked == true && password.Password != repeat.Password) { error.Text = "Las contraseñas no coinciden."; continue; }
            break;
        }

        var picker = new FileSavePicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary, SuggestedFileName = $"Nexora-configuracion-{DateTime.Now:yyyy-MM-dd}" };
        picker.FileTypeChoices.Add("Configuración de Nexora", [".zip"]);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainAppWindow!));
        if (await picker.PickSaveFileAsync() is not { } file) return;
        try
        {
            var summary = await Services.ConfigTransfer.ExportAsync(file.Path, includeHistory.IsChecked == true,
                includeKeys.IsChecked == true ? password.Password : null, AppInfo.DisplayVersion);
            Notify($"Configuración exportada a {file.Path} · proyectos e hilos: {(summary.History ? "sí" : "no")} · claves API: {summary.Keys} · secretos MCP: {summary.McpSecrets}");
        }
        catch (Exception failure) { Notify("No se pudo exportar: " + failure.Message, true); }
    }

    private async void ImportConfig_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        picker.FileTypeFilter.Add(".zip");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainAppWindow!));
        if (await picker.PickSingleFileAsync() is not { } file) return;

        Services.ConfigTransfer.Summary summary;
        try { summary = Services.ConfigTransfer.Inspect(file.Path); }
        catch (Exception failure) { Notify("No se pudo leer el archivo: " + failure.Message, true); return; }

        var details = new TextBlock { FontSize = 12.5, TextWrapping = TextWrapping.Wrap,
            Text = $"Exportado desde Nexora {summary.Version} el {summary.Created:dd/MM/yyyy HH:mm}.\n\n" +
                   $"• Ajustes: {(summary.Settings ? "sí" : "no")}\n• Servidores MCP: {(summary.Mcp ? "sí" : "no")}\n" +
                   $"• Proyectos e hilos: {(summary.History ? "sí" : "no")}\n• Claves API: {summary.Keys}\n• Secretos MCP: {summary.McpSecrets}\n\n" +
                   "Al importar se reemplaza la configuración actual (se guarda una copia en la carpeta backups) y Nexora se reinicia. " +
                   "Por seguridad, los servidores MCP llegan desactivados y podrás revisar sus comandos antes de activarlos; el archivo no puede activar Acceso total ni desactivar Guardrails." };
        var password = new PasswordBox { PlaceholderText = "Contraseña de las claves API y secretos MCP", Visibility = summary.NeedsPassword ? Visibility.Visible : Visibility.Collapsed };
        var error = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = NexoraAI.Themes.ThemePalette.Brush("SolRed") };
        var content = new StackPanel { Spacing = 10, Width = 440 };
        foreach (var element in new UIElement[] { details, password, error }) content.Children.Add(element);

        int keys;
        while (true)
        {
            var dialog = CreateDialog("⬇ Importar configuración", content);
            dialog.PrimaryButtonText = "Importar y reiniciar";
            dialog.CloseButtonText = "Cancelar";
            dialog.DefaultButton = ContentDialogButton.Primary;
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
            try { keys = Services.ConfigTransfer.Stage(file.Path, password.Password); break; }
            catch (Exception failure) { error.Text = failure.Message; }
        }

        Notify($"Importación lista ({keys} claves API). Reiniciando Nexora para aplicarla…");
        await Task.Delay(800);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true });
        Application.Current.Exit();
    }

    /// <summary>
    /// Tras importar una configuración, sus servidores MCP llegan desactivados: son comandos que se ejecutarían con los
    /// permisos del usuario. Se muestran para que el usuario decida cuáles activar.
    /// </summary>
    private async Task ReviewImportedConfigAsync()
    {
        if (Services.ConfigTransfer.ReadReview() is not { } review) return;
        var mono = (Microsoft.UI.Xaml.Media.FontFamily)Application.Current.Resources["MonoFont"];
        var content = new StackPanel { Spacing = 10, Width = 480 };
        foreach (var change in review.SafetyChanges)
            content.Children.Add(new TextBlock { Text = "⚠ " + change, TextWrapping = TextWrapping.Wrap, FontSize = 12.5 });
        var choices = new List<(CheckBox Box, string Name)>();
        if (review.Servers.Count > 0)
        {
            content.Children.Add(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, FontSize = 12.5,
                Text = "La configuración importada incluye estos servidores MCP. Cada uno ejecuta un comando en este PC con tus permisos, " +
                       "por eso se importaron desactivados. Activa solo los que reconozcas y confíes."
            });
            foreach (var server in review.Servers)
            {
                var box = new CheckBox { Content = server.Name };
                content.Children.Add(box);
                content.Children.Add(new TextBlock
                {
                    Text = server.Detail, FontFamily = mono, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
                    Margin = new Thickness(28, -6, 0, 4), Foreground = NexoraAI.Themes.ThemePalette.Brush("SolTextMuted")
                });
                choices.Add((box, server.Name));
            }
        }
        var dialog = CreateDialog("Revisar configuración importada", new ScrollViewer { Content = content, MaxHeight = 460 });
        dialog.PrimaryButtonText = review.Servers.Count > 0 ? "Activar seleccionados" : "Entendido";
        if (review.Servers.Count > 0) dialog.CloseButtonText = "Mantener desactivados";
        dialog.DefaultButton = ContentDialogButton.Close;
        var accepted = await ShowDialogAsync(dialog) == ContentDialogResult.Primary;
        Services.ConfigTransfer.ClearReview();
        if (!accepted) return;
        var enabled = 0;
        foreach (var (box, name) in choices.Where(choice => choice.Box.IsChecked == true))
        {
            if (ViewModel.Mcp.Servers.FirstOrDefault(s => s.Name == name) is not { IsRunning: false } server) continue;
            await ViewModel.Mcp.ToggleAsync(server);
            enabled++;
        }
        if (enabled > 0) Notify($"Servidores MCP activados: {enabled}.");
    }

    private async void OpenDataFolder_Click(object sender, RoutedEventArgs e) =>
        await Launcher.LaunchFolderPathAsync(Services.AppStateStore.DataDirectory);
}
