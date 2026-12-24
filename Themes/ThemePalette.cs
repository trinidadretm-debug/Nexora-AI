using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace NexoraAI.Themes;

/// <summary>
/// Tres temas: Solarized (oscuro original), Claro (Windows 11) y Oscuro (gris neutro de Windows 11).
/// WinUI solo tiene diccionarios Dark/Light, así que "Oscuro" reutiliza el diccionario oscuro y cambia en vivo el color
/// de cada pincel (los ThemeResource apuntan a esas mismas instancias, por lo que la interfaz se actualiza al momento).
/// </summary>
public static class ThemePalette
{
    public const string Solarized = "Solarized";
    public const string Light = "Claro";
    public const string Dark = "Oscuro";
    public static readonly string[] All = [Solarized, Light, Dark];

    public static string Current { get; private set; } = Solarized;
    public static bool IsDark(string theme) => theme != Light;

    /// <summary>Tema guardado (admite los nombres antiguos "Solarized Dark/Light").</summary>
    public static string Normalize(string? saved) => saved switch
    {
        Light or Dark or Solarized => saved,
        _ when saved?.Contains("Light", StringComparison.OrdinalIgnoreCase) == true => Light,
        _ => Solarized
    };

    /// <summary>Colores RGB de Solarized Dark → gris neutro (se conserva la transparencia de cada pincel).</summary>
    private static readonly Dictionary<uint, uint> ToNeutral = new()
    {
        [0x002B36] = 0x1E1E1E, // fondo / campos
        [0x073642] = 0x272727, // paneles / tarjetas / botones
        [0x0A3C49] = 0x303030, // hover
        [0x586E75] = 0x4D4D4D, // bordes
        [0x839496] = 0xC2C2C2, // texto
        [0x93A1A1] = 0xDDDDDD, // texto fuerte
        [0xFDF6E3] = 0xFFFFFF, // texto brillante
        [0x657B83] = 0x8F8F8F, // texto apagado
        [0x3A1F25] = 0x3D2326, // fondo de error
        [0x0B4352] = 0x353535, // burbuja del usuario → gris grafito
        [0xEEE8D5] = 0xF2F2F2, // texto de la burbuja
    };

    private static Dictionary<SolidColorBrush, Color>? _solarized;
    private static Dictionary<string, (SolidColorBrush Brush, Color Original)>? _accents;

    /// <summary>
    /// Acentos por tema (los pinceles SolBlue, SolGreen… son globales y se usan con StaticResource y desde código, así
    /// que se cambia su color en vivo): Claro necesita tonos más oscuros para leerse sobre blanco; Oscuro, más brillantes.
    /// </summary>
    private static readonly Dictionary<string, (uint Light, uint Dark)> Accents = new()
    {
        ["Blue"] = (0x0F6CBD, 0x4CA5F5),
        ["Cyan"] = (0x00777F, 0x3DC9B0),
        ["Green"] = (0x2E7D32, 0x89D185),
        ["Red"] = (0xC42B1C, 0xF1707B),
        ["Yellow"] = (0x8A5A00, 0xE5C07B),
        ["Violet"] = (0x5B4BB7, 0xB48EF0),
        ["Orange"] = (0xB4440E, 0xF0883E),
    };

    private static void ApplyAccents()
    {
        if (_accents is null)
        {
            _accents = [];
            foreach (var name in Accents.Keys)
                foreach (var key in new[] { $"Sol{name}", $"Sol{name}Soft" })
                    if (Application.Current.Resources.TryGetValue(key, out var value) && value is SolidColorBrush brush)
                        _accents[key] = (brush, brush.Color);
        }
        foreach (var (key, (brush, original)) in _accents)
        {
            var name = key[3..].Replace("Soft", string.Empty);
            if (Current == Solarized || !Accents.TryGetValue(name, out var pair)) { brush.Color = original; continue; }
            var rgb = Current == Light ? pair.Light : pair.Dark;
            brush.Color = Color.FromArgb(original.A, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        }
    }

    /// <summary>Traduce un color de Solarized Dark a su equivalente del tema activo (para pinceles creados en código).</summary>
    public static Color Translate(Color color)
    {
        if (Current != Dark) return color;
        var rgb = (uint)(color.R << 16 | color.G << 8 | color.B);
        return ToNeutral.TryGetValue(rgb, out var mapped)
            ? Color.FromArgb(color.A, (byte)(mapped >> 16), (byte)(mapped >> 8), (byte)mapped)
            : color;
    }

    private static readonly Dictionary<string, SolidColorBrush> Live = [];

    /// <summary>
    /// Pincel para usar desde código. Los acentos globales se devuelven tal cual (ya cambian en vivo); para las claves de
    /// tema (SolText, SolBorder…) se devuelve un pincel propio que se recolorea en cada cambio de tema, porque leer
    /// Application.Resources desde código no sigue el tema de la ventana y dejaba textos invisibles al cambiar.
    /// </summary>
    public static Brush Brush(string key)
    {
        if (Live.TryGetValue(key, out var live)) return live;
        if (ThemeColor(key) is { } color)
        {
            live = new SolidColorBrush(color);
            Live[key] = live;
            return live;
        }
        return Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush ? brush : new SolidColorBrush(Microsoft.UI.Colors.Gray);
    }

    private static Color? ThemeColor(string key)
    {
        var dictionary = Current == Light ? ThemeDictionary("Light") : DarkDictionary();
        return dictionary is not null && dictionary.TryGetValue(key, out var value) && value is SolidColorBrush brush ? brush.Color : null;
    }

    public static void Apply(string theme)
    {
        Current = Normalize(theme);
        ApplyAccents();
        try { ApplyBrushes(); }
        finally
        {
            foreach (var (key, brush) in Live)
                if (ThemeColor(key) is { } color) brush.Color = color;
        }
    }

    private static void ApplyBrushes()
    {
        if (DarkDictionary() is not { } dictionary) return;
        // Se guarda una vez la paleta Solarized original para poder volver a ella.
        _solarized ??= dictionary.Values.OfType<SolidColorBrush>().Distinct().ToDictionary(b => b, b => b.Color);
        foreach (var (brush, original) in _solarized)
        {
            var rgb = (uint)(original.R << 16 | original.G << 8 | original.B);
            brush.Color = Current == Dark && ToNeutral.TryGetValue(rgb, out var mapped)
                ? Color.FromArgb(original.A, (byte)(mapped >> 16), (byte)(mapped >> 8), (byte)mapped)
                : original;
        }
    }

    /// <summary>Colores del marco de la ventana (fondo, barra de título y botones nativos).</summary>
    public static (Color Background, Color Panel, Color Text, Color Muted, Color Hover) Chrome(string theme) => Normalize(theme) switch
    {
        Light => (Rgb(0xF9F9F9), Rgb(0xF3F3F3), Rgb(0x1A1A1A), Rgb(0x767676), Color.FromArgb(24, 0, 0, 0)),
        Dark => (Rgb(0x1E1E1E), Rgb(0x272727), Rgb(0xDDDDDD), Rgb(0x8F8F8F), Color.FromArgb(40, 255, 255, 255)),
        _ => (Rgb(0x002B36), Rgb(0x073642), Rgb(0x93A1A1), Rgb(0x586E75), Color.FromArgb(40, 0xFD, 0xF6, 0xE3))
    };

    /// <summary>Icono nativo (Segoe Fluent): sol para Claro, luna para Oscuro, paleta para Solarized.</summary>
    public static string Glyph(string theme) => Normalize(theme) switch { Light => "", Dark => "", _ => "" };

    private static Color Rgb(uint value) => Color.FromArgb(255, (byte)(value >> 16), (byte)(value >> 8), (byte)value);

    private static ResourceDictionary? ThemeDictionary(string themeKey)
    {
        static ResourceDictionary? Find(ResourceDictionary root, string themeKey)
        {
            if (root.ThemeDictionaries.TryGetValue(themeKey, out var value) && value is ResourceDictionary d && d.ContainsKey("SolBg")) return d;
            foreach (var merged in root.MergedDictionaries)
                if (Find(merged, themeKey) is { } found) return found;
            return null;
        }
        return Find(Application.Current.Resources, themeKey);
    }

    private static ResourceDictionary? DarkDictionary()
    {
        static ResourceDictionary? Find(ResourceDictionary root)
        {
            foreach (var key in new object[] { "Default", "Dark" })
                if (root.ThemeDictionaries.TryGetValue(key, out var value) && value is ResourceDictionary d && d.ContainsKey("SolBg")) return d;
            foreach (var merged in root.MergedDictionaries)
                if (Find(merged) is { } found) return found;
            return null;
        }
        return Find(Application.Current.Resources);
    }
}
