using System.Text.RegularExpressions;

namespace NexoraAI.Services;

/// <summary>
/// Detecta el idioma en que escribe el usuario (heurística ligera por palabras frecuentes) para obligar al modelo a
/// pensar, narrar y responder en ese idioma. Los modelos en la nube tienden a pasarse al inglés cuando el código, las
/// herramientas o los documentos están en inglés.
/// </summary>
internal static partial class LanguageHint
{
    private static readonly HashSet<string> Spanish = new(StringComparer.OrdinalIgnoreCase)
    {
        "de", "la", "que", "el", "en", "los", "las", "por", "para", "con", "una", "un", "es", "del", "al", "lo", "se", "no", "si",
        "como", "más", "mas", "pero", "sus", "este", "esta", "esto", "hay", "puedes", "quiero", "crear", "crea", "haz", "hacer",
        "revisa", "revisar", "agrega", "añade", "cambia", "cambiar", "corrige", "archivo", "archivos", "proyecto", "también", "porque", "cuando"
    };

    private static readonly HashSet<string> English = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "is", "to", "of", "with", "you", "please", "can", "this", "that", "it", "for", "on", "are", "be", "what",
        "how", "make", "create", "fix", "add", "change", "file", "files", "project", "should", "would", "could", "my", "your"
    };

    /// <summary>"español", "English", "português"… según el texto; español si no queda claro (idioma de la app).</summary>
    public static string Detect(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "español";
        var sample = text.Length > 4_000 ? text[..4_000] : text;
        if (sample.Any(c => c is 'ñ' or 'Ñ' or '¿' or '¡')) return "español";
        int es = 0, en = 0, pt = 0;
        foreach (Match word in Words().Matches(sample))
        {
            var w = word.Value;
            if (Spanish.Contains(w)) es++;
            if (English.Contains(w)) en++;
            if (w is "você" or "não" or "também" or "obrigado" or "fazer" or "arquivo" or "então") pt += 2;
        }
        if (pt > es && pt > en) return "português";
        return en > es * 1.5 && en >= 3 ? "English" : "español";
    }

    /// <summary>Instrucción para el final del contexto de cada turno (lo que más pesa para el modelo).</summary>
    public static string Instruction(string language) => language == "English"
        ? "LANGUAGE: The user writes in English. Think, narrate each step and answer in English."
        : $"IDIOMA OBLIGATORIO: el usuario escribe en {language}. Piensa y razona en {language}, escribe en {language} la frase que acompaña " +
          $"a cada herramienta, los resúmenes y la respuesta final. No cambies a inglés aunque el código, los documentos o los resultados de las herramientas estén en inglés " +
          "(los nombres de archivos, comandos y código se quedan como están).";

    [GeneratedRegex(@"[\p{L}]+")]
    private static partial Regex Words();
}
