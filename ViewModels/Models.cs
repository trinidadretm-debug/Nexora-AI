using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using NexoraAI.Data;

namespace NexoraAI.ViewModels;

public enum AgentPhase { Idle, Reasoning, Analyzing, Editing, Executing, Waiting, Error }

public sealed partial class ProjectNode(ProjectRecord record) : ObservableObject
{
    public ProjectRecord Record { get; } = record;
    public string Id => Record.Id;
    public string Name => Record.Name;
    public string Path => Record.Path;
    public ObservableCollection<ThreadNode> Threads { get; } = [];
    [ObservableProperty] private bool _isExpanded = true;
    [ObservableProperty] private bool _isActive;
}

public sealed partial class ThreadNode(ThreadRecord record) : ObservableObject
{
    public string Id { get; } = record.Id;
    public string ProjectId { get; } = record.ProjectId;
    [ObservableProperty] private string _title = record.Title;
    [ObservableProperty] private DateTimeOffset _updatedAt = record.UpdatedAt;
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isRunning;
    /// <summary>Hilo recién creado con «Nuevo hilo» que aún no tiene mensajes (no está guardado).</summary>
    public bool IsDraft { get; set; }

    public string Age => Format(DateTimeOffset.Now - UpdatedAt);
    partial void OnUpdatedAtChanged(DateTimeOffset value) => OnPropertyChanged(nameof(Age));
    public void Tick() => OnPropertyChanged(nameof(Age));

    private static string Format(TimeSpan span) =>
        span.TotalMinutes < 1 ? "ahora" : span.TotalHours < 1 ? $"{(int)span.TotalMinutes}m"
        : span.TotalDays < 1 ? $"{(int)span.TotalHours}h" : $"{(int)span.TotalDays}d";
}

public sealed partial class PlanItemViewModel(PlanRecord record, Action<PlanItemViewModel, bool> onToggle) : ObservableObject
{
    public string Id { get; } = record.Id;
    public string Text { get; } = record.Text;
    [ObservableProperty] private bool _isDone = record.Done;
    partial void OnIsDoneChanged(bool value) => onToggle(this, value);
}

public sealed class GitFileItem(string path, char code, bool staged, int? added, int? removed, string? previousPath = null)
{
    /// <summary>Ruta anterior de un archivo renombrado.</summary>
    public string? PreviousPath { get; } = previousPath;
    public string Path { get; } = path;
    public char Code { get; } = code;
    public bool Staged { get; } = staged;
    public string FileName => System.IO.Path.GetFileName(Path);
    public string Directory => System.IO.Path.GetDirectoryName(Path)?.Replace('\\', '/') ?? string.Empty;
    public string Badge => Code switch { '?' => "U", _ => Code.ToString() };
    public string Stats => added is null ? "bin" : $"+{added} / -{removed}";
    public int Added => added ?? 0;
    public int Removed => removed ?? 0;
}

public enum DiffKind { Context, Added, Removed, Hunk, Header }

public sealed class DiffLine(string text, DiffKind kind)
{
    public string Text { get; } = text;
    public DiffKind Kind { get; } = kind;

    public static IEnumerable<DiffLine> Parse(string diff)
    {
        // Dentro de un bloque @@, "--- x" es una línea borrada que empieza por "--" (comentario SQL o Lua), no una cabecera.
        var inHunk = false;
        foreach (var line in diff.Replace("\r\n", "\n").Split('\n').Take(4000))
        {
            var kind = line.StartsWith("diff ", StringComparison.Ordinal) ? DiffKind.Header
                : line.StartsWith("@@", StringComparison.Ordinal) ? DiffKind.Hunk
                : !inHunk && (line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal)
                    || line.StartsWith("index ", StringComparison.Ordinal)) ? DiffKind.Header
                : line.StartsWith('+') ? DiffKind.Added
                : line.StartsWith('-') ? DiffKind.Removed
                : DiffKind.Context;
            if (kind == DiffKind.Hunk) inHunk = true;
            else if (kind == DiffKind.Header) inHunk = false;
            yield return new DiffLine(line, kind);
        }
    }
}

public sealed class ToolInventoryItem(string group, string name, string description, bool isMcp)
{
    public string Group { get; } = group;
    public string Name { get; } = name;
    public string Description { get; } = description;
    public bool IsMcp { get; } = isMcp;
}

public sealed class AttachmentChip(string path)
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp" };

    public string Path { get; } = path;
    public string Label => "@" + System.IO.Path.GetFileName(Path);
    public bool IsImage => IsImagePath(Path);
    public bool IsFile => !IsImage;
    public Microsoft.UI.Xaml.Media.ImageSource? Thumb => IsImage ? Views.Ui.Thumb(Path) : null;

    public static bool IsImagePath(string path) => ImageExtensions.Contains(System.IO.Path.GetExtension(path));
}

/// <summary>Archivo o carpeta del explorador del proyecto.</summary>
public sealed partial class FileEntry(string fullPath, bool isDirectory, string root) : ObservableObject
{
    /// <summary>Hijos de una carpeta; se cargan al desplegarla (TreeView enlazado a datos).</summary>
    public ObservableCollection<FileEntry> Children { get; } = [];
    [ObservableProperty] private bool _hasUnrealizedChildren = isDirectory;
    [ObservableProperty] private bool _isExpanded;
    public string Root { get; } = root;

    /// <summary>Estado Git como en Claude Code: M modificado, U nuevo, A añadido, D borrado, • carpeta con cambios.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGitBadge), nameof(GitBrush), nameof(HasColoredName))]
    private string _gitBadge = string.Empty;
    public bool HasGitBadge => GitBadge.Length > 0;
    /// <summary>Los archivos con cambios muestran el nombre con el color de su marca; las carpetas (•) no.</summary>
    public bool HasColoredName => GitBadge.Length > 0 && GitBadge != "•";
    public Microsoft.UI.Xaml.Media.Brush GitBrush => NexoraAI.Themes.ThemePalette.Brush(GitBadge switch
    {
        "U" or "A" => "SolGreen",
        "D" => "SolRed",
        _ => "SolYellow"
    });
    /// <summary>El nombre toma el color de su estado Git (como en los editores); sin cambios, el color normal.</summary>
    public Microsoft.UI.Xaml.Media.Brush GitBrushOrDefault(string badge) => badge.Length > 0 && badge != "•"
        ? GitBrush
        : NexoraAI.Themes.ThemePalette.Brush("SolTextStrong");

    /// <summary>Ruta relativa con barras normales, el formato de git.</summary>
    public string GitPath => RelativePath.Replace('\\', '/');

    private static readonly HashSet<string> Dimmed = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "vendor", "bin", "obj", "dist", "build", "target", ".venv", "venv", "__pycache__", ".playwright-mcp", ".vs", ".idea", "coverage"
    };

    public string FullPath { get; } = fullPath;
    public bool IsDirectory { get; } = isDirectory;
    public string Name => System.IO.Path.GetFileName(FullPath);
    public string RelativePath => System.IO.Path.GetRelativePath(Root, FullPath);
    /// <summary>Dependencias y compilaciones se muestran atenuadas, como en los editores.</summary>
    public double Opacity => RelativePath.Split(System.IO.Path.DirectorySeparatorChar).Any(Dimmed.Contains) ? 0.55 : 1.0;
    // ---------------- Icono por tipo, al estilo de los temas de iconos de VS Code ----------------
    // Cada archivo muestra una etiqueta corta coloreada (php, JS, {}, </>…) o un glifo (engranaje, imagen…).

    private (string Label, string Glyph, string Color) Icon => IsDirectory
        ? (string.Empty, IsExpanded ? "" : "", FolderColor(Name))
        : FileIcon(Name);

    public string IconLabel => Icon.Label;
    public string IconGlyph => Icon.Glyph;
    public bool HasIconLabel => Icon.Label.Length > 0;
    public bool HasIconGlyph => Icon.Label.Length == 0;
    public Microsoft.UI.Xaml.Media.Brush IconBrush => new Microsoft.UI.Xaml.Media.SolidColorBrush(ForTheme(ParseColor(Icon.Color)));

    /// <summary>En el tema Claro los colores de icono se oscurecen (el amarillo de JS o SQL no se lee sobre blanco).</summary>
    private static Windows.UI.Color ForTheme(Windows.UI.Color color) => NexoraAI.Themes.ThemePalette.Current != NexoraAI.Themes.ThemePalette.Light
        ? color
        : Windows.UI.Color.FromArgb(255, (byte)(color.R * 0.62), (byte)(color.G * 0.62), (byte)(color.B * 0.62));

    partial void OnIsExpandedChanged(bool value)
    {
        if (!IsDirectory) return;
        OnPropertyChanged(nameof(IconGlyph));
    }

    private static string FolderColor(string name) => name.ToLowerInvariant() switch
    {
        "css" or "styles" or "scss" or "sass" => "#42A5F5",
        "js" or "javascript" or "scripts" => "#F1DD3F",
        "img" or "images" or "icons" or "media" or "assets" => "#26A69A",
        "src" or "app" or "lib" => "#8BC34A",
        "admin" or "config" or "settings" or ".vscode" or ".github" => "#90A4AE",
        "docs" or "doc" => "#42A5F5",
        "uploads" or "public" or "www" or "htdocs" => "#29B6F6",
        "tests" or "test" or "__tests__" => "#EF5350",
        "node_modules" or "vendor" => "#8D6E63",
        "includes" or "components" or "views" or "templates" => "#FFA726",
        _ => "#DCB67A"
    };

    private static (string Label, string Glyph, string Color) FileIcon(string name)
    {
        var lower = name.ToLowerInvariant();
        if (lower is ".htaccess" or ".gitignore" or ".gitattributes" or ".editorconfig" or ".env" or ".npmrc" || lower.StartsWith(".env.", StringComparison.Ordinal))
            return (string.Empty, "", "#9E9E9E");
        if (lower is "dockerfile" or "docker-compose.yml" or "docker-compose.yaml") return ("🐳", string.Empty, "#2496ED");
        if (lower is "package.json" or "package-lock.json") return ("npm", string.Empty, "#CB3837");
        if (lower is "composer.json" or "composer.lock") return ("♫", string.Empty, "#885630");
        if (lower.StartsWith("readme", StringComparison.Ordinal)) return ("i", string.Empty, "#42A5F5");
        return System.IO.Path.GetExtension(lower) switch
        {
            ".php" or ".phtml" => ("php", string.Empty, "#A074C4"),
            ".js" or ".mjs" or ".cjs" => ("JS", string.Empty, "#F1DD3F"),
            ".ts" => ("TS", string.Empty, "#3178C6"),
            ".jsx" or ".tsx" => ("⚛", string.Empty, "#61DAFB"),
            ".vue" => ("V", string.Empty, "#41B883"),
            ".css" => ("{}", string.Empty, "#42A5F5"),
            ".scss" or ".sass" or ".less" => ("{}", string.Empty, "#CD6799"),
            ".html" or ".htm" => ("</>", string.Empty, "#E44D26"),
            ".xml" or ".xaml" or ".svg" or ".csproj" or ".props" or ".targets" or ".resx" or ".manifest" or ".appxmanifest" => ("<>", string.Empty, "#FF7043"),
            ".json" or ".jsonc" => ("{}", string.Empty, "#F5DE19"),
            ".md" or ".markdown" => ("M↓", string.Empty, "#519ABA"),
            ".sql" => ("SQL", string.Empty, "#FFCA28"),
            ".db" or ".sqlite" or ".sqlite3" => ("db", string.Empty, "#FFCA28"),
            ".py" or ".pyw" => ("py", string.Empty, "#4B8BBE"),
            ".cs" => ("C#", string.Empty, "#9B4F96"),
            ".fs" => ("F#", string.Empty, "#378BBA"),
            ".vb" => ("VB", string.Empty, "#945DB7"),
            ".java" => ("J", string.Empty, "#E76F00"),
            ".kt" or ".kts" => ("K", string.Empty, "#A97BFF"),
            ".go" => ("Go", string.Empty, "#00ADD8"),
            ".rs" => ("rs", string.Empty, "#DEA584"),
            ".rb" => ("rb", string.Empty, "#CC342D"),
            ".c" or ".h" => ("C", string.Empty, "#5C6BC0"),
            ".cpp" or ".hpp" or ".cc" => ("C++", string.Empty, "#5C6BC0"),
            ".swift" => ("sw", string.Empty, "#F05138"),
            ".dart" => ("dt", string.Empty, "#40C4FF"),
            ".sh" or ".bash" => (">_", string.Empty, "#4EAA25"),
            ".ps1" or ".psm1" => (">_", string.Empty, "#5391FE"),
            ".bat" or ".cmd" => (">_", string.Empty, "#C1F12E"),
            ".yml" or ".yaml" or ".toml" or ".ini" or ".conf" or ".config" or ".cfg" => (string.Empty, "", "#9E9E9E"),
            ".pdf" => ("PDF", string.Empty, "#E53935"),
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" => ("zip", string.Empty, "#AFB42B"),
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".ico" or ".bmp" or ".avif" => (string.Empty, "", "#26A69A"),
            ".mp4" or ".mov" or ".avi" or ".webm" or ".mp3" or ".wav" => (string.Empty, "", "#EC407A"),
            ".txt" or ".log" => (string.Empty, "", "#90A4AE"),
            ".exe" or ".dll" or ".msi" => (string.Empty, "", "#90A4AE"),
            ".lock" => (string.Empty, "", "#90A4AE"),
            _ => (string.Empty, "", "#90A4AE")
        };
    }

    private static Windows.UI.Color ParseColor(string hex) => Microsoft.UI.ColorHelper.FromArgb(0xFF,
        Convert.ToByte(hex.Substring(1, 2), 16), Convert.ToByte(hex.Substring(3, 2), 16), Convert.ToByte(hex.Substring(5, 2), 16));
    public override string ToString() => Name;
}

/// <summary>Imagen adjunta para mostrar en miniatura (x:Bind no admite pasar el propio string a una función).</summary>
public sealed class ImageRef(string path)
{
    private Microsoft.UI.Xaml.Media.ImageSource? _thumb;
    public string Path { get; } = path;
    public Microsoft.UI.Xaml.Media.ImageSource? Thumb => _thumb ??= Views.Ui.Thumb(Path);
    public static IReadOnlyList<ImageRef> From(IEnumerable<string> paths) => paths.Select(p => new ImageRef(p)).ToList();
}

/// <summary>Prompt en cola: se envía al terminar la ejecución o se entrega ya con «Enviar ahora».</summary>
public sealed partial class QueuedPrompt : ObservableObject
{
    public required string Text { get; init; }
    public required IReadOnlyList<string> Files { get; init; }
    public required IReadOnlyList<string> Images { get; init; }
    public bool HasImages => Images.Count > 0;
    public bool HasText => Text.Length > 0;
    public bool HasFiles => Files.Count > 0;
    public IReadOnlyList<ImageRef> Thumbs => _thumbs ??= ImageRef.From(Images);
    private IReadOnlyList<ImageRef>? _thumbs;
    public string FilesText => Files.Count == 0 ? string.Empty : string.Join("  ", Files.Select(f => "@" + System.IO.Path.GetFileName(f)));

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(CanDeliver))]
    private bool _isDelivering;

    public bool CanDeliver => !IsDelivering;
    public string StatusText => IsDelivering ? "Entregando al agente…" : "En cola";
}

public sealed record ProviderOption(string Id, string Label, bool IsLocal)
{
    public override string ToString() => Label;
}

public sealed partial class TelemetryViewModel : ObservableObject
{
    [ObservableProperty] private string _gpuName = "Detectando GPU…";
    [ObservableProperty] private string _vramText = "—";
    [ObservableProperty] private double _vramPercent;
    [ObservableProperty] private string _ramText = "—";
    [ObservableProperty] private double _ramPercent;
    [ObservableProperty] private string _cpuText = "—";
    [ObservableProperty] private double _cpuPercent;
}
