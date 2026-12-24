using System.Text;

namespace NexoraAI.Services;

/// <summary>
/// Compactación automática: cuando el historial no resumido crece demasiado, el propio modelo resume
/// la parte antigua y el hilo continúa con ese resumen en lugar de los mensajes originales.
/// </summary>
internal static class ContextCompactor
{
    private const double CharsPerToken = 3.2;
    private const int DefaultThresholdChars = 60_000;

    public sealed record Result(int Messages, string Summary);

    /// <summary>Umbral en caracteres: la mitad del presupuesto en la nube con límite; 60.000 en el resto.</summary>
    public static int ThresholdChars(int? budgetTokens) =>
        budgetTokens is { } budget ? Math.Max(4_000, (int)(budget * 0.5 * CharsPerToken)) : DefaultThresholdChars;

    private static int Size(ConversationMessage message) =>
        Math.Min(message.Content.Length, 16_000) + (message.ToolCalls?.Sum(call => call.Function.Arguments.Length + 40) ?? 0);

    public static async Task<Result?> CompactIfNeededAsync(ChatCompletionClient chat, TaskConversation task, AppState settings,
        int? budgetTokens, CancellationToken token, Action? onStart = null, bool stageFinished = false)
    {
        List<ConversationMessage> pending;
        int start;
        lock (task.Messages)
        {
            start = Math.Min(task.SummarizedCount, task.Messages.Count);
            pending = task.Messages.Skip(start).ToList();
        }
        // Al cerrar una etapa se resume mucho antes: la siguiente empieza con el contexto despejado.
        var threshold = ThresholdChars(budgetTokens) / (stageFinished ? 4 : 1);
        if (pending.Sum(Size) <= threshold) return null;

        // Conservar intactos los mensajes recientes (~40 % del umbral) y resumir el resto.
        var keep = threshold * 2 / 5;
        var cut = pending.Count;
        var tail = 0;
        while (cut > 0 && tail + Size(pending[cut - 1]) <= keep) tail += Size(pending[--cut]);
        // No partir un grupo llamada→respuesta: la parte conservada debe empezar fuera de un mensaje "tool".
        while (cut < pending.Count && pending[cut].Role == "tool") cut++;
        if (cut < 4) return null;

        var transcript = Render(pending.Take(cut), budgetTokens);
        var prompt = new StringBuilder()
            .AppendLine("Eres el módulo de compactación de contexto de un agente de ingeniería de software.")
            .AppendLine("Resume el trabajo realizado en la conversación siguiente para que el agente pueda continuar sin ella.")
            .AppendLine("Incluye, en viñetas breves: objetivo del usuario; archivos leídos y modificados (con rutas); decisiones tomadas;")
            .AppendLine("comandos ejecutados y su resultado (sobre todo pruebas y compilaciones); errores pendientes; y próximos pasos.")
            .AppendLine("Las peticiones del usuario se conservan aparte, literales: no las copies. Compáralas con lo hecho e indica qué partes están HECHAS y cuáles FALTAN (páginas, archivos, secciones, imágenes).")
            .AppendLine("No inventes nada. Máximo 300 palabras. Responde solo con el resumen, en español.")
            .AppendLine();
        if (!string.IsNullOrWhiteSpace(task.Summary)) prompt.AppendLine("Resumen anterior (intégralo):").AppendLine(task.Summary).AppendLine();
        ConversationMessage[] all;
        lock (task.Messages) all = task.Messages.ToArray();
        var brief = TaskBrief.Pinned(all, new HashSet<ConversationMessage>(), budgetTokens is { } size ? Math.Max(1_500, (int)(size * 0.2 * CharsPerToken)) : 20_000);
        if (brief.Length > 0) prompt.AppendLine(brief).AppendLine();
        prompt.AppendLine("Conversación a resumir:").Append(transcript);

        onStart?.Invoke();
        var previousMax = settings.MaxOutputTokens;
        settings.MaxOutputTokens = 900;
        try
        {
            var turn = await chat.CompleteTurnAsync(settings, [new ConversationMessage { Role = "user", Content = prompt.ToString() }], null, token);
            var summary = turn.Content.Trim();
            if (summary.Length < 20) return null;
            lock (task.Messages)
            {
                task.Summary = summary;
                task.SummarizedCount = start + cut;
            }
            return new Result(cut, summary);
        }
        finally { settings.MaxOutputTokens = previousMax; }
    }

    private static string Render(IEnumerable<ConversationMessage> messages, int? budgetTokens)
    {
        var lines = new List<string>();
        foreach (var message in messages)
        {
            if (message.Role == "assistant")
            {
                if (!string.IsNullOrWhiteSpace(message.Content)) lines.Add("Agente: " + Clip(message.Content, 1_200));
                foreach (var call in message.ToolCalls ?? [])
                    lines.Add($"Agente → {call.Function.Name}({Clip(call.Function.Arguments, 200)})");
            }
            else if (message.Role == "tool")
                lines.Add($"Resultado de {message.ToolName}: {Clip(message.ToolSummary ?? message.Content, 400)}");
            else
                lines.Add((message.IsInternal ? "Motor: " : "Usuario: ") + Clip(message.Content, 1_500));
        }
        // La propia petición de resumen debe caber en el presupuesto: se conserva el final si hay que recortar.
        var maxChars = budgetTokens is { } budget ? Math.Max(3_000, (int)(budget * 0.45 * CharsPerToken)) : 40_000;
        var text = string.Join('\n', lines);
        return text.Length <= maxChars ? text : "… (inicio omitido) …\n" + text[^maxChars..];
    }

    private static string Clip(string text, int length)
    {
        text = text.ReplaceLineEndings("\n");
        return text.Length <= length ? text : text[..length] + "…";
    }
}

