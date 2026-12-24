using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using NexoraAI.ViewModels;

namespace NexoraAI.Views;

/// <summary>Funciones para x:Bind (colores de acento, visibilidad, formato).</summary>
public static class Ui
{
    private static Brush Res(string key) => NexoraAI.Themes.ThemePalette.Brush(key);

    public static Brush PhaseBrush(AgentPhase phase) => phase switch
    {
        AgentPhase.Reasoning => Res("SolViolet"),
        AgentPhase.Analyzing => Res("SolCyan"),
        AgentPhase.Editing => Res("SolGreen"),
        AgentPhase.Executing or AgentPhase.Waiting => Res("SolYellow"),
        AgentPhase.Error => Res("SolRed"),
        _ => Res("SolBorder")
    };

    public static Brush PhaseSoftBrush(AgentPhase phase) => phase switch
    {
        AgentPhase.Reasoning => Res("SolVioletSoft"),
        AgentPhase.Analyzing => Res("SolCyanSoft"),
        AgentPhase.Editing => Res("SolGreenSoft"),
        AgentPhase.Executing or AgentPhase.Waiting => Res("SolYellowSoft"),
        AgentPhase.Error => Res("SolRedSoft"),
        _ => new SolidColorBrush(Microsoft.UI.Colors.Transparent)
    };

    public static Visibility IsReasoning(AgentPhase phase) => phase == AgentPhase.Reasoning ? Visibility.Visible : Visibility.Collapsed;
    public static Visibility IsNotReasoning(AgentPhase phase) => phase != AgentPhase.Reasoning ? Visibility.Visible : Visibility.Collapsed;
    public static bool IsBusy(AgentPhase phase) => phase is not (AgentPhase.Idle or AgentPhase.Error);

    /// <summary>Miniatura decodificada a baja resolución (no carga la imagen completa en memoria).</summary>
    public static ImageSource? Thumb(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path)) return null;
        try { return new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(path)) { DecodePixelHeight = 160 }; }
        catch { return null; }
    }

    public static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    public static Visibility Collapsed(bool value) => value ? Visibility.Collapsed : Visibility.Visible;
    public static Visibility VisibleIfAny(int count) => count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public static Visibility VisibleIfNone(int count) => count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public static Visibility VisibleIfText(string? text) => string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    public static Visibility VisibleIfNull(object? value) => value is null ? Visibility.Visible : Visibility.Collapsed;
    public static Visibility VisibleIfNotNull(object? value) => value is null ? Visibility.Collapsed : Visibility.Visible;
    public static bool Not(bool value) => !value;

    public static Brush TaskBrush(bool active) => active ? Res("SolTextBright") : Res("SolTextMuted");

    public static string Percent(double value) => $"{value:0}%";
    public static Brush FileBrush(bool isDirectory) => isDirectory ? Res("SolYellow") : Res("SolCyan");
    public static string AutoSpeakGlyph(bool on) => on ? "" : "";
    public static Brush AutoSpeakBrush(bool on) => on ? Res("SolBlue") : Res("SolTextMuted");
    public static Brush AutoSpeakBackground(bool on) => on ? Res("SolBlueSoft") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    public static string SendTip(bool running) => running ? "Añadir a la cola (Ctrl+Enter)" : "Enviar (Ctrl+Enter)";
    public static string ReadyText(bool running) => running ? "Trabajando" : "Listo";
    public static string ThemeGlyph(string theme) => NexoraAI.Themes.ThemePalette.Glyph(theme);
    public static string ThemeTip(string theme) => $"Tema: {theme} (pulsa para cambiar: Solarized → Claro → Oscuro)";
    public static string Plus(int value) => $"+{value}";
    public static string Minus(int value) => $"-{value}";
    public static string AcceptLabel(GitFileItem? file) => file?.Staged == true ? "− Quitar" : "✓ Aceptar";

    public static Brush DiffForeground(DiffKind kind) => kind switch
    {
        DiffKind.Added => Res("SolGreen"),
        DiffKind.Removed => Res("SolRed"),
        DiffKind.Hunk => Res("SolBlue"),
        DiffKind.Header => Res("SolViolet"),
        _ => Res("SolBorder")
    };

    public static Brush DiffBackground(DiffKind kind) => kind switch
    {
        DiffKind.Added => Res("SolGreenSoft"),
        DiffKind.Removed => Res("SolRedSoft"),
        _ => new SolidColorBrush(Microsoft.UI.Colors.Transparent)
    };

    public static Brush BadgeBrush(char code) => code switch
    {
        'A' or '?' => Res("SolGreen"),
        'D' => Res("SolRed"),
        'R' or 'C' => Res("SolBlue"),
        'U' => Res("SolOrange"),
        _ => Res("SolYellow")
    };

    public static Brush McpBrush(bool running, string? error) =>
        running ? Res("SolCyan") : string.IsNullOrEmpty(error) ? Res("SolBorder") : Res("SolRed");

    public static Brush ThreadDot(bool running) => running ? Res("SolYellow") : Res("SolCyan");
    public static Brush ActiveBackground(bool active) => active ? Res("SolBlueSoft") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    public static Brush ToolStatusBrush(bool running, bool failed) => running ? Res("SolYellow") : failed ? Res("SolRed") : Res("SolGreen");
    public static string ToolStatusGlyph(bool running, bool failed) => running ? "…" : failed ? "✕" : "✓";

    public static Brush ApprovalBrush(bool guardrail) => guardrail ? Res("SolRed") : Res("SolYellow");
    public static Brush ApprovalSoft(bool guardrail) => guardrail ? Res("SolRedSoft") : Res("SolYellowSoft");
    public static string ApprovalGlyph(bool guardrail) => guardrail ? "⛔" : "⚠";

    public static Brush InfoBrush(bool success) => success ? Res("SolGreen") : Res("SolBorder");
    public static string InfoGlyph(bool success) => success ? "✓" : "ⓘ";
}

/// <summary>Convertidor identidad para x:Bind TwoWay sobre SelectedItem (object → tipo concreto).</summary>
public sealed partial class PassThroughConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, string language) => value;
    public object? ConvertBack(object? value, Type targetType, object? parameter, string language) => value;
}

public sealed partial class TimelineTemplateSelector : DataTemplateSelector
{
    public DataTemplate? Welcome { get; set; }
    public DataTemplate? User { get; set; }
    public DataTemplate? RunBlock { get; set; }
    public DataTemplate? Final { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => item switch
    {
        WelcomeItem => Welcome,
        AssistantFinalItem => Final,
        UserMessageItem => User,
        RunBlockItem => RunBlock,
        _ => null
    };

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}

public sealed partial class StepTemplateSelector : DataTemplateSelector
{
    public DataTemplate? Text { get; set; }
    public DataTemplate? Think { get; set; }
    public DataTemplate? Tool { get; set; }
    public DataTemplate? FileEdit { get; set; }
    public DataTemplate? Approval { get; set; }
    public DataTemplate? Info { get; set; }
    public DataTemplate? Error { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => item switch
    {
        AssistantTextStep => Text,
        ThinkStep => Think,
        ToolStep => Tool,
        FileEditStep => FileEdit,
        ApprovalStep => Approval,
        QuestionStep => Question,
        InfoStep => Info,
        ErrorStep => Error,
        SteerStep => Steer,
        _ => null
    };

    public DataTemplate? Steer { get; set; }
    public DataTemplate? Question { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}

public sealed partial class TreeTemplateSelector : DataTemplateSelector
{
    public DataTemplate? Project { get; set; }
    public DataTemplate? Thread { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => item is ProjectNode ? Project : Thread;
    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}

