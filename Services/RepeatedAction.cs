using System.Text.Json;

namespace NexoraAI.Services;

// Track consecutive observations within one run attempt. An intentional resume starts fresh.
internal sealed class RepeatedAction
{
    private ChatToolFunction? _previous;
    private string? _output;
    private int? _warningRound;

    public (string? Notice, bool Pause) Observe(ChatToolCall call, string output, bool changed, int round)
    {
        var same = !changed && _previous?.Name == call.Function.Name && _output == output
            && SameArguments(_previous.Arguments, call.Function.Arguments);
        _previous = changed ? null : call.Function;
        _output = changed ? null : output;
        if (!same)
        {
            _warningRound = null;
            return (null, false);
        }
        if (_warningRound is null)
        {
            _warningRound = round;
            return ("La misma acción devolvió el mismo resultado dos veces. El agente debe usar ese resultado o probar otro paso.", false);
        }
        if (_warningRound == round) return (null, false);
        return ("La acción volvió a dar el mismo resultado después del aviso.", true);
    }

    private static bool SameArguments(string first, string second)
    {
        if (first == second) return true;
        try
        {
            using var left = JsonDocument.Parse(first);
            using var right = JsonDocument.Parse(second);
            return JsonElement.DeepEquals(left.RootElement, right.RootElement);
        }
        catch (JsonException) { return false; }
    }
}

// Cuenta errores consecutivos aunque cambien los argumentos (p. ej. un modelo que prueba selectores distintos
// y todos fallan). RepeatedAction solo detecta la misma llamada con el mismo resultado.
internal sealed class FailureStreak
{
    public const int WarnAt = 3;
    public const int SecondWarnAt = 6;
    public const int PauseAt = 9;

    public int Count { get; private set; }

    public static bool IsFailure(string output) => output.StartsWith("Error", StringComparison.Ordinal);

    /// <param name="failed">La herramienta informó un fallo aunque su texto no empiece por "Error" (p. ej. código de salida ≠ 0).</param>
    public (string? Notice, bool Pause) Observe(string toolName, string output, bool failed)
    {
        if (!failed)
        {
            Count = 0;
            return (null, false);
        }
        Count++;
        if (Count >= PauseAt)
            return ($"Se acumularon {Count} errores seguidos sin avanzar.", true);
        if (Count != WarnAt && Count != SecondWarnAt) return (null, false);
        var notice = $"Las últimas {Count} herramientas terminaron con error. No repitas la misma estrategia con pequeñas variaciones: "
            + "revisa el mensaje de error, obtén información nueva antes de volver a intentarlo o explica al usuario qué lo impide.";
        if (IsBrowserTool(toolName))
            notice += " En el navegador no adivines selectores CSS: llama a browser_snapshot y usa exactamente el valor ref "
                + "(por ejemplo e12) que aparece en la instantánea. Si el elemento no aparece en ella, la página no lo tiene.";
        if (Count == SecondWarnAt)
            notice += $" Si vuelve a fallar, la ejecución se pausará al llegar a {PauseAt} errores seguidos.";
        return (notice, false);
    }

    internal static bool IsBrowserTool(string toolName) =>
        toolName.StartsWith("mcp__playwright", StringComparison.OrdinalIgnoreCase)
        || toolName.Contains("__browser_", StringComparison.OrdinalIgnoreCase);
}
