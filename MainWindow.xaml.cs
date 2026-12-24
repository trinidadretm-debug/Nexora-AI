using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace NexoraAI;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        AppTitleBar.Subtitle = $"{AppInfo.DisplayVersion} · Agente de ingeniería autónomo";
        Title = $"Nexora AI {AppInfo.DisplayVersion}";
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon("Assets/AppIcon.ico");
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var width = Math.Min(1680, (int)(area.Width * 0.92));
        var height = Math.Min(1040, (int)(area.Height * 0.92));
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 1100;
            presenter.PreferredMinimumHeight = 640;
        }
        ApplyTheme(NexoraAI.Themes.ThemePalette.Solarized, mica: false);
        RootFrame.Navigate(typeof(MainPage));
        Closed += async (_, _) =>
        {
            if (RootFrame.Content is MainPage page) await page.ViewModel.DisposeAsync();
        };
    }

    /// <summary>Aplica el tema (Solarized, Claro u Oscuro) a todo el árbol visual y a los botones nativos de la barra de título.</summary>
    internal void ApplyTheme(string theme, bool mica)
    {
        var dark = NexoraAI.Themes.ThemePalette.IsDark(theme);
        NexoraAI.Themes.ThemePalette.Apply(theme);
        // Forzar el cambio de diccionario aunque Solarized y Oscuro compartan "Dark": los pinceles ya tienen su color nuevo.
        WindowRoot.RequestedTheme = dark ? ElementTheme.Light : ElementTheme.Dark;
        WindowRoot.RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
        var (bg, panel, text, muted, hover) = NexoraAI.Themes.ThemePalette.Chrome(theme);

        WindowRoot.Background = mica ? new SolidColorBrush(Colors.Transparent) : new SolidColorBrush(bg);
        TitleBarBackground.Background = mica ? new SolidColorBrush(Colors.Transparent) : new SolidColorBrush(panel);
        RootFrame.Background = new SolidColorBrush(bg);

        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        var bar = AppWindow.TitleBar;
        bar.ButtonBackgroundColor = Colors.Transparent;
        bar.ButtonInactiveBackgroundColor = Colors.Transparent;
        bar.ButtonForegroundColor = text;
        bar.ButtonInactiveForegroundColor = muted;
        bar.ButtonHoverBackgroundColor = hover;
        bar.ButtonHoverForegroundColor = text;
        bar.ButtonPressedBackgroundColor = hover;
        bar.ButtonPressedForegroundColor = text;
    }
}
