using System.Text.RegularExpressions;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace NexoraAI.Views;

/// <summary>Renderizado Markdown ligero (párrafos, viñetas, encabezados, tablas, **negrita**, *cursiva*, `código` y bloques ```) en RichTextBlock nativo.</summary>
public static partial class Markdown
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(Markdown), new PropertyMetadata(null, (d, e) => Schedule((RichTextBlock)d, e.NewValue as string ?? string.Empty)));

    private sealed class RenderState
    {
        public long LastRender;
        public string? Pending;
        public Microsoft.UI.Dispatching.DispatcherQueueTimer? Timer;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<RichTextBlock, RenderState> States = new();

    /// <summary>Durante el streaming el texto cambia muchas veces por segundo: como máximo un renderizado cada 150 ms.</summary>
    private static void Schedule(RichTextBlock target, string text)
    {
        var state = States.GetOrCreateValue(target);
        var now = Environment.TickCount64;
        if (now - state.LastRender >= 150 && state.Timer?.IsRunning != true)
        {
            state.LastRender = now;
            Render(target, text);
            return;
        }
        state.Pending = text;
        if (state.Timer is null)
        {
            state.Timer = target.DispatcherQueue.CreateTimer();
            state.Timer.Interval = TimeSpan.FromMilliseconds(150);
            state.Timer.IsRepeating = false;
            state.Timer.Tick += (_, _) =>
            {
                if (state.Pending is not { } pending) return;
                state.Pending = null;
                state.LastRender = Environment.TickCount64;
                Render(target, pending);
            };
        }
        if (!state.Timer.IsRunning) state.Timer.Start();
    }

    public static string GetText(DependencyObject element) => (string)element.GetValue(TextProperty);
    public static void SetText(DependencyObject element, string value) => element.SetValue(TextProperty, value);

    [GeneratedRegex(@"(`[^`\n]+`|\*\*[^*\n]+\*\*|(?<![\w*\\])\*[^\s*](?:[^*\n]*[^\s*])?\*(?![\w*]))")]
    private static partial Regex InlinePattern();

    /// <summary>Línea que separa la cabecera de una tabla: |---|:--:|.</summary>
    [GeneratedRegex(@"^\s*\|?\s*:?-+:?\s*(\|\s*:?-+:?\s*)*\|?\s*$")]
    private static partial Regex TableSeparator();

    [GeneratedRegex(@"(?<!\\)\|")]
    private static partial Regex CellSeparator();

    private static Brush Res(string key) => NexoraAI.Themes.ThemePalette.Brush(key);
    private static FontFamily Mono => (FontFamily)Application.Current.Resources["MonoFont"];

    private static void Render(RichTextBlock target, string text)
    {
        target.Blocks.Clear();
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var code = new List<string>();
        var inCode = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            if (raw.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                if (inCode) { target.Blocks.Add(CodeBlock(string.Join('\n', code))); code.Clear(); }
                inCode = !inCode;
                continue;
            }
            if (inCode) { code.Add(raw); continue; }
            var line = raw.TrimEnd();
            if (line.Length == 0) continue;
            if (line.Contains('|') && i + 1 < lines.Length && lines[i + 1].Contains('|') && TableSeparator().IsMatch(lines[i + 1]))
            {
                var rows = new List<string[]> { Cells(line) };
                for (i += 2; i < lines.Length && lines[i].Contains('|') && lines[i].Trim().Length > 0; i++) rows.Add(Cells(lines[i]));
                i--;
                target.Blocks.Add(Table(rows));
                continue;
            }

            var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 6) };
            var trimmed = line.TrimStart();
            var indent = line.Length - trimmed.Length;
            if (Regex.IsMatch(trimmed, @"^([-*•]|\d+[.)])\s+"))
            {
                var marker = Regex.Match(trimmed, @"^([-*•]|\d+[.)])\s+");
                var bullet = marker.Groups[1].Value is "-" or "*" or "•" ? "•" : marker.Groups[1].Value;
                paragraph.TextIndent = -14;
                paragraph.Margin = new Thickness(18 + indent * 4, 0, 0, 3);
                paragraph.Inlines.Add(new Run { Text = bullet + "  ", Foreground = Res("SolCyan") });
                trimmed = trimmed[marker.Length..];
            }
            else if (trimmed.StartsWith('#'))
            {
                var level = trimmed.TakeWhile(c => c == '#').Count();
                trimmed = trimmed[level..].Trim();
                paragraph.FontWeight = FontWeights.SemiBold;
                paragraph.FontSize = level <= 1 ? 17 : level == 2 ? 15.5 : 14;
                paragraph.Margin = new Thickness(0, 6, 0, 4);
            }
            AddInlines(paragraph, trimmed);
            target.Blocks.Add(paragraph);
        }
        if (inCode && code.Count > 0) target.Blocks.Add(CodeBlock(string.Join('\n', code)));
    }

    private static void AddInlines(Paragraph paragraph, string text)
    {
        var position = 0;
        foreach (Match match in InlinePattern().Matches(text))
        {
            if (match.Index > position) paragraph.Inlines.Add(new Run { Text = text[position..match.Index] });
            var token = match.Value;
            if (token.StartsWith('`'))
                paragraph.Inlines.Add(InlineCode(token[1..^1]));
            else if (!token.StartsWith("**", StringComparison.Ordinal))
                paragraph.Inlines.Add(new Italic { Inlines = { new Run { Text = token[1..^1] } } });
            else
                paragraph.Inlines.Add(new Bold { Inlines = { new Run { Text = token[2..^2] } } });
            position = match.Index + match.Length;
        }
        if (position < text.Length) paragraph.Inlines.Add(new Run { Text = text[position..] });
    }

    private static string[] Cells(string line)
    {
        line = line.Trim();
        if (line.StartsWith('|')) line = line[1..];
        if (line.EndsWith('|') && !line.EndsWith("\\|", StringComparison.Ordinal)) line = line[..^1];
        return CellSeparator().Split(line).Select(c => c.Replace("\\|", "|").Trim()).ToArray();
    }

    private static Paragraph Table(List<string[]> rows)
    {
        var columns = rows.Max(r => r.Length);
        var grid = new Grid();
        for (var c = 0; c < columns; c++)
            // Reparto según el texto más largo, acotado para que una columna no deje sin sitio a las demás.
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Clamp(rows.Max(r => c < r.Length ? r[c].Length : 0), 8, 45), GridUnitType.Star) });
        for (var r = 0; r < rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var c = 0; c < columns; c++)
            {
                var content = new Paragraph();
                if (r == 0) content.FontWeight = FontWeights.SemiBold;
                AddInlines(content, c < rows[r].Length ? rows[r][c] : string.Empty);
                var cell = new Border
                {
                    BorderBrush = Res("SolCyanSoft"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(8, 5, 8, 5),
                    Background = r == 0 ? Res("SolCyanSoft") : null,
                    Child = new RichTextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, Blocks = { content } }
                };
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }
        var paragraph = new Paragraph { Margin = new Thickness(0, 4, 0, 10) };
        paragraph.Inlines.Add(new InlineUIContainer { Child = grid });
        return paragraph;
    }

    private static Inline InlineCode(string code) => new InlineUIContainer
    {
        Child = new Border
        {
            Background = Res("SolCyanSoft"),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(4, 0, 4, 1),
            Margin = new Thickness(1, 0, 1, -4),
            Child = new TextBlock { Text = code, FontFamily = Mono, FontSize = 12.5, Foreground = Res("SolCyan"), IsTextSelectionEnabled = true }
        }
    };

    private static Paragraph CodeBlock(string code)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0, 2, 0, 8) };
        paragraph.Inlines.Add(new InlineUIContainer
        {
            Child = new Border
            {
                Background = Res("SolCyanSoft"),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10, 8, 10, 8),
                Child = new TextBlock { Text = code, FontFamily = Mono, FontSize = 12, Foreground = Res("SolCyan"), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }
            }
        });
        return paragraph;
    }
}

