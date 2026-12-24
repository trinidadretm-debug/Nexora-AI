using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace NexoraAI.Views;

/// <summary>
/// Resaltado de sintaxis ligero (una pasada con expresiones regulares) para la vista previa de archivos, con la paleta
/// Solarized de la app: palabras clave, cadenas, comentarios, números, variables, funciones y etiquetas HTML.
/// </summary>
internal static partial class SyntaxHighlighter
{
    public const int MaxLines = 4_000;

    private sealed record Language(string Comment, string Keywords, bool Variables, bool Tags, bool IgnoreCase = false);

    private const string CLike = @"//[^\n]*|/\*[\s\S]*?\*/";
    private const string Hash = @"#[^\n]*";

    private static readonly Dictionary<string, Language> Languages = BuildLanguages();

    private static Dictionary<string, Language> BuildLanguages()
    {
        var js = new Language(CLike, "abstract|as|async|await|break|case|catch|class|const|continue|debugger|default|delete|do|else|enum|export|extends|false|finally|for|from|function|get|if|implements|import|in|instanceof|interface|let|new|null|of|private|protected|public|readonly|return|set|static|super|switch|this|throw|true|try|type|typeof|undefined|var|void|while|yield", false, false);
        var php = new Language(CLike + "|" + Hash, "abstract|and|array|as|break|case|catch|class|clone|const|continue|declare|default|do|echo|else|elseif|empty|enddeclare|endfor|endforeach|endif|endswitch|endwhile|extends|false|final|finally|fn|for|foreach|function|global|if|implements|include|include_once|instanceof|interface|isset|list|match|namespace|new|null|or|print|private|protected|public|readonly|require|require_once|return|static|switch|throw|trait|true|try|unset|use|var|while|yield|self|parent|die|exit", true, true);
        var cs = new Language(CLike, "abstract|as|async|await|base|bool|break|byte|case|catch|char|class|const|continue|decimal|default|delegate|do|double|else|enum|event|explicit|extern|false|finally|fixed|float|for|foreach|get|goto|if|implicit|in|init|int|interface|internal|is|lock|long|namespace|new|null|object|operator|out|override|params|partial|private|protected|public|readonly|record|ref|required|return|sbyte|sealed|set|short|sizeof|static|string|struct|switch|this|throw|true|try|typeof|uint|ulong|unchecked|unsafe|ushort|using|value|var|virtual|void|volatile|when|where|while|with|yield", false, false);
        var java = new Language(CLike, "abstract|assert|boolean|break|byte|case|catch|char|class|const|continue|default|do|double|else|enum|extends|false|final|finally|float|for|if|implements|import|instanceof|int|interface|long|native|new|null|package|private|protected|public|return|short|static|super|switch|synchronized|this|throw|throws|true|try|var|void|volatile|while|fun|val|when|object|data", false, false);
        var go = new Language(CLike, "break|case|chan|const|continue|default|defer|else|fallthrough|for|func|go|goto|if|import|interface|map|package|range|return|select|struct|switch|type|var|true|false|nil|string|int|bool|error|byte|rune|float64|any", false, false);
        var rust = new Language(CLike, "as|async|await|break|const|continue|crate|dyn|else|enum|extern|false|fn|for|if|impl|in|let|loop|match|mod|move|mut|pub|ref|return|self|Self|static|struct|super|trait|true|type|unsafe|use|where|while|Some|None|Ok|Err", false, false);
        var py = new Language(Hash + @"|""""""[\s\S]*?""""""|'''[\s\S]*?'''", "and|as|assert|async|await|break|class|continue|def|del|elif|else|except|False|finally|for|from|global|if|import|in|is|lambda|None|nonlocal|not|or|pass|raise|return|self|True|try|while|with|yield|print", false, false);
        var sql = new Language(@"--[^\n]*|/\*[\s\S]*?\*/", "add|all|alter|and|as|asc|auto_increment|between|bigint|by|cascade|case|char|check|collate|column|constraint|create|current_timestamp|database|date|datetime|decimal|default|delete|desc|distinct|drop|else|end|engine|exists|float|foreign|from|group|having|if|in|index|inner|insert|int|integer|interval|into|is|join|key|left|like|limit|not|null|on|or|order|outer|primary|references|right|select|set|table|text|then|timestamp|truncate|union|unique|unsigned|update|use|values|varchar|view|when|where|with|charset|character|enum|boolean|now|count|sum|avg|min|max|date_sub|month|year|day", false, false, IgnoreCase: true);
        var css = new Language(@"/\*[\s\S]*?\*/", "important|media|import|keyframes|root|hover|focus|active|before|after|not|var|calc|rgba|rgb|hsl|px|em|rem|vh|vw|auto|none|flex|grid|block|inline|absolute|relative|fixed", false, false);
        var html = new Language(@"<!--[\s\S]*?-->", "DOCTYPE|html", false, true);
        var sh = new Language(Hash, "if|then|else|elif|fi|for|while|do|done|case|esac|function|in|return|echo|export|local|true|false|param|foreach|begin|process|end|try|catch|finally|throw|switch|Write-Host|Write-Output|Get-ChildItem|Set-Location", true, false, IgnoreCase: true);
        var json = new Language(@"(?!)", "true|false|null", false, false);
        var yaml = new Language(Hash, "true|false|null|yes|no|on|off", false, false);
        var map = new Dictionary<string, Language>(StringComparer.OrdinalIgnoreCase);
        void Add(Language language, params string[] extensions) { foreach (var e in extensions) map[e] = language; }
        Add(js, ".js", ".mjs", ".cjs", ".jsx", ".ts", ".tsx", ".vue", ".svelte", ".dart", ".swift");
        Add(php, ".php", ".phtml", ".blade.php");
        Add(cs, ".cs", ".fs", ".vb", ".c", ".h", ".cpp", ".hpp", ".cc");
        Add(java, ".java", ".kt", ".kts", ".scala", ".gradle");
        Add(go, ".go");
        Add(rust, ".rs");
        Add(py, ".py", ".pyw", ".rb");
        Add(sql, ".sql");
        Add(css, ".css", ".scss", ".sass", ".less");
        Add(html, ".html", ".htm", ".xml", ".xaml", ".svg", ".csproj", ".props", ".targets", ".config", ".manifest", ".appxmanifest", ".resx");
        Add(sh, ".sh", ".bash", ".ps1", ".psm1", ".bat", ".cmd");
        Add(json, ".json", ".jsonc");
        Add(yaml, ".yml", ".yaml", ".toml", ".ini", ".env");
        return map;
    }

    private static readonly Dictionary<string, Regex> Cache = [];

    private static Regex PatternFor(Language language)
    {
        var key = language.GetHashCode().ToString();
        lock (Cache)
        {
            if (Cache.TryGetValue(key, out var cached)) return cached;
            var parts = new List<string>
            {
                $"(?<comment>{language.Comment})",
                @"(?<string>""(?:\\.|[^""\\\n])*""|'(?:\\.|[^'\\\n])*'|`(?:\\.|[^`\\])*`)"
            };
            if (language.Tags) parts.Add(@"(?<tag></?[A-Za-z][\w:\-]*|/?>|<\?php|\?>)|(?<attr>\b[\w\-:]+(?==))");
            if (language.Variables) parts.Add(@"(?<var>\$[A-Za-z_][\w]*)");
            parts.Add(@"(?<number>\b(?:0x[0-9a-fA-F]+|\d+(?:\.\d+)?)\b)");
            parts.Add($@"(?<keyword>\b(?:{language.Keywords})\b)");
            parts.Add(@"(?<func>\b[A-Za-z_][\w]*(?=\s*\())");
            var regex = new Regex(string.Join("|", parts), RegexOptions.Compiled | (language.IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None));
            Cache[key] = regex;
            return regex;
        }
    }

    /// <summary>Texto coloreado (como Runs) y números de línea; null si la extensión no tiene resaltado.</summary>
    public static (Paragraph Code, string LineNumbers, bool Truncated) Build(string text, string fileName, bool dark = true)
    {
        text = text.Replace("\r\n", "\n");
        var lines = text.Split('\n');
        var truncated = lines.Length > MaxLines;
        if (truncated) text = string.Join('\n', lines.Take(MaxLines));
        var count = Math.Min(lines.Length, MaxLines);
        var numbers = new StringBuilder();
        for (var i = 1; i <= count; i++) numbers.Append(i).Append('\n');

        var paragraph = new Paragraph();
        var extension = fileName.EndsWith(".blade.php", StringComparison.OrdinalIgnoreCase) ? ".blade.php" : Path.GetExtension(fileName);
        if (!Languages.TryGetValue(extension, out var language) || text.Length > 600_000)
        {
            paragraph.Inlines.Add(new Run { Text = text });
            return (paragraph, numbers.ToString(), truncated);
        }

        var position = 0;
        foreach (Match match in PatternFor(language).Matches(text))
        {
            if (match.Index > position) paragraph.Inlines.Add(new Run { Text = text[position..match.Index] });
            var run = new Run { Text = match.Value };
            var group = match.Groups["comment"].Success ? "comment"
                : match.Groups["string"].Success ? "string"
                : match.Groups["tag"].Success ? "tag"
                : match.Groups["attr"].Success ? "attr"
                : match.Groups["var"].Success ? "var"
                : match.Groups["number"].Success ? "number"
                : match.Groups["keyword"].Success ? "keyword"
                : "func";
            Style(run, group, dark);
            paragraph.Inlines.Add(run);
            position = match.Index + match.Length;
        }
        if (position < text.Length) paragraph.Inlines.Add(new Run { Text = text[position..] });
        return (paragraph, numbers.ToString(), truncated);
    }

    /// <summary>Palabras de control (morado en VS Code); el resto de palabras clave van en azul.</summary>
    private static readonly HashSet<string> Control = new(StringComparer.OrdinalIgnoreCase)
    {
        "if", "else", "elseif", "elif", "for", "foreach", "while", "do", "switch", "case", "break", "continue", "return", "try", "catch",
        "finally", "throw", "yield", "await", "match", "default", "goto", "include", "include_once", "require", "require_once", "import",
        "from", "export", "then", "fi", "done", "esac", "with", "pass", "raise", "except", "in", "of", "loop", "defer", "go", "select", "echo", "print"
    };

    // Colores de VS Code: Dark+ (tema oscuro) y Light+ (tema claro).
    private static readonly Brush DarkComment = Hex("#6A9955"), DarkString = Hex("#CE9178"), DarkNumber = Hex("#B5CEA8"),
        DarkKeyword = Hex("#569CD6"), DarkControl = Hex("#C586C0"), DarkVariable = Hex("#9CDCFE"), DarkFunction = Hex("#DCDCAA"),
        DarkTag = Hex("#569CD6"), DarkAttribute = Hex("#9CDCFE");
    private static readonly Brush LightComment = Hex("#008000"), LightString = Hex("#A31515"), LightNumber = Hex("#098658"),
        LightKeyword = Hex("#0000FF"), LightControl = Hex("#AF00DB"), LightVariable = Hex("#001080"), LightFunction = Hex("#795E26"),
        LightTag = Hex("#800000"), LightAttribute = Hex("#E50000");

    /// <summary>Color del texto normal del código.</summary>
    public static Brush PlainBrush(bool dark) => dark ? Hex("#D4D4D4") : Hex("#1F1F1F");
    public static Brush LineNumberBrush(bool dark) => dark ? Hex("#858585") : Hex("#237893");

    private static void Style(Run run, string group, bool dark)
    {
        switch (group)
        {
            case "comment": run.Foreground = dark ? DarkComment : LightComment; run.FontStyle = Windows.UI.Text.FontStyle.Italic; break;
            case "string": run.Foreground = dark ? DarkString : LightString; break;
            case "tag": run.Foreground = dark ? DarkTag : LightTag; break;
            case "attr": run.Foreground = dark ? DarkAttribute : LightAttribute; break;
            case "var": run.Foreground = dark ? DarkVariable : LightVariable; break;
            case "number": run.Foreground = dark ? DarkNumber : LightNumber; break;
            case "keyword": run.Foreground = Control.Contains(run.Text) ? (dark ? DarkControl : LightControl) : (dark ? DarkKeyword : LightKeyword); break;
            default: run.Foreground = dark ? DarkFunction : LightFunction; break;
        }
    }

    private static Brush Hex(string hex) => new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0xFF,
        Convert.ToByte(hex.Substring(1, 2), 16), Convert.ToByte(hex.Substring(3, 2), 16), Convert.ToByte(hex.Substring(5, 2), 16)));
    private static Brush Res(string key) => NexoraAI.Themes.ThemePalette.Brush(key);
}
