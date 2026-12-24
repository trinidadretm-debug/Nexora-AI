using System.Text.RegularExpressions;

namespace NexoraAI.Services;

/// <summary>
/// Localiza el fragmento de workspace_edit_file. Primero busca coincidencia exacta; si no la hay, tolera los dos fallos
/// típicos de los modelos pequeños: copiar los números de línea de workspace_read_file ("97: texto") y cambiar la
/// sangría o los espacios finales. Si aun así no coincide, el error indica dónde está la línea más parecida.
/// </summary>
internal static partial class EditMatcher
{
    /// <summary>Nota de la última coincidencia aproximada (null si fue exacta); se añade al resultado de la herramienta.</summary>
    [ThreadStatic] public static string? Approximate;

    public static bool TryLocate(string text, ref string oldText, ref string newText, out int start, out int length, out string error)
    {
        Approximate = null;
        start = length = 0;
        error = string.Empty;
        if (oldText.Length == 0) { error = "Error: old_text está vacío."; return false; }

        var exact = Count(text, oldText, out var first);
        if (exact == 1) { start = first; length = oldText.Length; return true; }
        if (exact > 1)
        {
            error = $"Error: el fragmento aparece {exact} veces. Incluye más líneas de contexto alrededor para que sea único.";
            return false;
        }

        // 1) Números de línea copiados del resultado de workspace_read_file.
        if (HasLineNumbers(oldText))
        {
            var strippedOld = StripLineNumbers(oldText);
            var strippedNew = HasLineNumbers(newText) ? StripLineNumbers(newText) : newText;
            exact = Count(text, strippedOld, out first);
            if (exact == 1)
            {
                oldText = strippedOld; newText = strippedNew;
                start = first; length = strippedOld.Length;
                return true;
            }
            oldText = strippedOld; newText = strippedNew;
        }

        // 2) Coincidencia por líneas ignorando sangría y espacios finales.
        var lines = SplitLines(text);
        var wanted = oldText.Replace("\r\n", "\n").Split('\n').Select(Normalize).ToList();
        while (wanted.Count > 0 && wanted[^1].Length == 0) wanted.RemoveAt(wanted.Count - 1);
        while (wanted.Count > 0 && wanted[0].Length == 0) wanted.RemoveAt(0);
        if (wanted.Count == 0) { error = "Error: old_text solo contiene espacios."; return false; }

        var hits = new List<int>();
        for (var i = 0; i + wanted.Count <= lines.Count; i++)
        {
            var ok = true;
            for (var j = 0; j < wanted.Count && ok; j++) ok = Normalize(lines[i + j].Text) == wanted[j];
            if (ok) hits.Add(i);
        }
        if (hits.Count == 1)
        {
            var firstLine = lines[hits[0]];
            var lastLine = lines[hits[0] + wanted.Count - 1];
            start = firstLine.Start;
            length = lastLine.Start + lastLine.Text.Length - start;
            // Conserva la sangría real del archivo si el modelo la cambió en la primera línea.
            var fileIndent = Indent(firstLine.Text);
            var modelIndent = Indent(newText.Replace("\r\n", "\n").Split('\n').FirstOrDefault(l => l.Trim().Length > 0) ?? string.Empty);
            if (modelIndent.Length == 0 && fileIndent.Length > 0)
                newText = string.Join(text.Contains("\r\n") ? "\r\n" : "\n",
                    newText.Replace("\r\n", "\n").Split('\n').Select(l => l.Length == 0 ? l : fileIndent + l));
            newText = newText.TrimEnd('\r', '\n');
            return true;
        }
        if (hits.Count > 1)
        {
            error = $"Error: el fragmento (ignorando sangría) aparece {hits.Count} veces, en las líneas {string.Join(", ", hits.Take(5).Select(h => h + 1))}. Incluye más contexto.";
            return false;
        }

        // 3) Coincidencia aproximada: el modelo recuerda un bloque largo con 1-2 caracteres distintos (p. ej. "};" en vez
        //    de "];" tras una edición anterior). Solo si el bloque tiene ≥3 líneas, la diferencia es mínima y la zona es única.
        if (wanted.Count >= 3)
        {
            var totalChars = wanted.Sum(w => w.Length);
            var allowed = Math.Max(2, totalChars / 50);
            int best = -1, bestDistance = int.MaxValue, secondDistance = int.MaxValue;
            for (var i = 0; i + wanted.Count <= lines.Count; i++)
            {
                var distance = 0;
                for (var j = 0; j < wanted.Count && distance <= allowed * 3; j++)
                    distance += Levenshtein(Normalize(lines[i + j].Text), wanted[j], allowed * 3 - distance + 1);
                if (distance < bestDistance) { secondDistance = bestDistance; bestDistance = distance; best = i; }
                else if (distance < secondDistance) secondDistance = distance;
            }
            if (best >= 0 && bestDistance <= allowed && secondDistance > bestDistance + allowed)
            {
                var firstLine = lines[best];
                var lastLine = lines[best + wanted.Count - 1];
                start = firstLine.Start;
                length = lastLine.Start + lastLine.Text.Length - start;
                newText = newText.TrimEnd('\r', '\n');
                Approximate = $"Coincidencia aproximada en las líneas {best + 1}-{best + wanted.Count} ({bestDistance} caracteres distintos del old_text enviado): se reemplazó ese bloque.";
                return true;
            }
        }

        // 4) Pista: dónde está la línea más parecida a la primera del fragmento.
        var probe = wanted[0];
        var near = lines.Select((line, index) => (index, score: Similarity(Normalize(line.Text), probe)))
            .Where(p => p.score > 0.6).OrderByDescending(p => p.score).Take(3).ToList();
        error = "Error: el fragmento no aparece en el archivo (ni ignorando sangría ni números de línea). " +
                (near.Count > 0
                    ? $"La primera línea se parece a la línea {string.Join(" o ", near.Select(n => n.index + 1))}. "
                    : string.Empty) +
                "Vuelve a leer esa zona con workspace_read_file y copia el texto exacto, sin los números de línea; si el cambio es grande, usa workspace_write_file con el archivo completo.";
        return false;
    }

    private static int Count(string text, string value, out int first)
    {
        first = text.IndexOf(value, StringComparison.Ordinal);
        if (first < 0) return 0;
        var count = 1;
        for (var at = text.IndexOf(value, first + 1, StringComparison.Ordinal); at >= 0 && count < 50; at = text.IndexOf(value, at + 1, StringComparison.Ordinal)) count++;
        return count;
    }

    private static bool HasLineNumbers(string value)
    {
        var lines = value.Replace("\r\n", "\n").Split('\n').Where(l => l.Trim().Length > 0).ToList();
        return lines.Count > 0 && lines.All(l => LineNumber().IsMatch(l));
    }

    private static string StripLineNumbers(string value) =>
        string.Join(value.Contains("\r\n") ? "\r\n" : "\n", value.Replace("\r\n", "\n").Split('\n').Select(l => LineNumber().Replace(l, string.Empty, 1)));

    private static string Normalize(string line) => WhiteSpace().Replace(line.Trim(), " ");

    private static string Indent(string line) => line[..(line.Length - line.TrimStart().Length)];

    private static List<(int Start, string Text)> SplitLines(string text)
    {
        var result = new List<(int, string)>();
        var position = 0;
        while (position <= text.Length)
        {
            var end = text.IndexOf('\n', position);
            if (end < 0) { result.Add((position, text[position..])); break; }
            var lineEnd = end > position && text[end - 1] == '\r' ? end - 1 : end;
            result.Add((position, text[position..lineEnd]));
            position = end + 1;
        }
        return result;
    }

    /// <summary>Distancia de edición con corte temprano (devuelve <paramref name="cap"/> si la supera).</summary>
    private static int Levenshtein(string a, string b, int cap)
    {
        if (a == b) return 0;
        if (Math.Abs(a.Length - b.Length) >= cap) return cap;
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) previous[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            var rowMin = current[0];
            for (var j = 1; j <= b.Length; j++)
            {
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                rowMin = Math.Min(rowMin, current[j]);
            }
            if (rowMin >= cap) return cap;
            (previous, current) = (current, previous);
        }
        return Math.Min(previous[b.Length], cap);
    }

    private static double Similarity(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        if (a == b) return 1;
        var shorter = a.Length < b.Length ? a : b;
        var longer = a.Length < b.Length ? b : a;
        if (longer.Contains(shorter, StringComparison.Ordinal)) return (double)shorter.Length / longer.Length;
        var common = 0;
        while (common < shorter.Length && shorter[common] == longer[common]) common++;
        return (double)common / longer.Length;
    }

    [GeneratedRegex(@"^\s*\d+:\s?")]
    private static partial Regex LineNumber();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();
}
