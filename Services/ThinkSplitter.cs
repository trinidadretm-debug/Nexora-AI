using System.Text;
using System.Text.RegularExpressions;

namespace NexoraAI.Services;

/// <summary>
/// Separa en streaming el razonamiento del contenido visible. Admite &lt;think&gt;…&lt;/think&gt; (modelos locales como
/// Qwen o DeepSeek) y &lt;thought&gt;…&lt;/thought&gt; (Gemini con include_thoughts). Las etiquetas pueden llegar partidas
/// entre fragmentos SSE, así que se retiene el sufijo ambiguo.
/// </summary>
public sealed class ThinkSplitter
{
    private static readonly (string Open, string Close)[] Tags = [("<think>", "</think>"), ("<thought>", "</thought>")];
    private readonly StringBuilder _pending = new();
    private string? _close;   // etiqueta de cierre esperada mientras se está dentro del razonamiento

    public IEnumerable<(bool IsThink, string Text)> Push(string fragment)
    {
        _pending.Append(fragment);
        var results = new List<(bool, string)>();
        while (true)
        {
            var buffer = _pending.ToString();
            int index;
            string tag;
            if (_close is not null)
            {
                tag = _close;
                index = buffer.IndexOf(tag, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                (index, tag) = Tags.Select(t => (buffer.IndexOf(t.Open, StringComparison.OrdinalIgnoreCase), t.Open))
                    .Where(t => t.Item1 >= 0).DefaultIfEmpty((-1, string.Empty)).MinBy(t => t.Item1);
            }
            if (index >= 0)
            {
                if (index > 0) results.Add((_close is not null, buffer[..index]));
                _pending.Clear().Append(buffer[(index + tag.Length)..]);
                _close = _close is null ? Tags.First(t => t.Open.Equals(tag, StringComparison.OrdinalIgnoreCase)).Close : null;
                continue;
            }
            // Conserva un posible inicio de etiqueta al final del búfer.
            var candidates = _close is not null ? [_close] : Tags.Select(t => t.Open).ToArray();
            var keep = 0;
            foreach (var candidate in candidates)
                for (var length = Math.Min(candidate.Length - 1, buffer.Length); length > keep; length--)
                    if (candidate.StartsWith(buffer[^length..], StringComparison.OrdinalIgnoreCase)) { keep = length; break; }
            var emit = buffer[..^keep];
            if (emit.Length > 0) results.Add((_close is not null, emit));
            _pending.Clear().Append(buffer[^keep..]);
            return results;
        }
    }

    public string Flush()
    {
        var rest = _pending.ToString();
        _pending.Clear();
        return _close is not null ? string.Empty : rest;
    }

    public static string Strip(string content) =>
        Regex.Replace(content, "<(think|thought)>.*?(</\\1>|$)", string.Empty, RegexOptions.Singleline | RegexOptions.IgnoreCase).TrimStart();
}
