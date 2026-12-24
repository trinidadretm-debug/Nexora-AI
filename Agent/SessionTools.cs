using System.Text;
using System.Text.Json;
using NexoraAI.Services;

namespace NexoraAI.Agent;

/// <summary>Organización del trabajo: lista de tareas de la petición, preguntas al usuario y guías (skills) del proyecto.</summary>
/// <param name="ask">Muestra la pregunta y devuelve la respuesta, o null si el usuario no contesta.</param>
public sealed class SessionTools(Func<string, IReadOnlyList<string>, CancellationToken, Task<string?>>? ask = null) : IToolExecutor
{
    private sealed record Skill(string Name, string Description, string Path);

    public IEnumerable<JsonElement> GetDefinitions(AppState state)
    {
        // Un subagente resuelve una tarea acotada y no habla con el usuario.
        if (state.SubagentDepth == 0)
        {
            yield return ToolHelpers.Definition("todo_write", "Tarjeta de tareas que ve el usuario: qué vas a hacer y el avance de cada paso. Llámala antes que ninguna otra herramienta y cada vez que cambies de paso, siempre con la lista completa y un solo paso in_progress. Para las fases de un proyecto nuevo usa plan_add.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        intro = new { type = "string", description = "Una frase en primera persona con lo que vas a hacer, p. ej. «Voy a corregir el formulario y comprobarlo.»" },
                        items = new
                        {
                            type = "array",
                            items = new
                            {
                                type = "object",
                                properties = new { text = new { type = "string", description = "Acción breve, como máximo 7 palabras." }, status = new { type = "string", @enum = new[] { "pending", "in_progress", "completed" } } },
                                required = new[] { "text", "status" },
                                additionalProperties = false
                            }
                        }
                    },
                    required = new[] { "items" },
                    additionalProperties = false
                });
            if (ask is not null)
                yield return ToolHelpers.Definition("ask_user", "Hace una pregunta al usuario y espera su respuesta. Solo para decisiones que no puedas resolver leyendo el proyecto y que cambien el resultado; si hay una opción razonable, elígela y sigue.",
                    new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["question"] = new { type = "string" },
                            ["options"] = new { type = "array", items = new { type = "string" }, maxItems = 5, description = "Respuestas sugeridas, la recomendada primero." }
                        },
                        required = new[] { "question" },
                        additionalProperties = false
                    });
        }
        if (state.FileSystemEnabled && Skills(state.WorkspacePath) is { Count: > 0 } skills)
            yield return ToolHelpers.Definition("skill_load", "Carga las instrucciones de una guía de trabajo cuando la tarea encaje. Disponibles: "
                + string.Join("; ", skills.Take(30).Select(s => $"{s.Name}: {s.Description}")),
                new { type = "object", properties = new { name = new { type = "string", @enum = skills.Take(30).Select(s => s.Name).ToArray() } }, required = new[] { "name" }, additionalProperties = false });
    }

    public bool Handles(string toolName) => toolName is "todo_write" or "ask_user" or "skill_load";

    public async Task<ToolExecution> ExecuteAsync(ChatToolCall call, AppState state, Func<string, string, Task<bool>> confirm, CancellationToken cancellationToken)
    {
        using var args = ToolHelpers.ParseArguments(call.Function.Arguments);
        var root = args.RootElement;
        switch (call.Function.Name)
        {
            case "todo_write": return Todo(root);
            case "skill_load":
                var name = ToolHelpers.GetString(root, "name");
                var skill = Skills(state.WorkspacePath).FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (skill is null) return new ToolExecution("Error: esa guía no existe.", Failed: true);
                var text = await File.ReadAllTextAsync(skill.Path, cancellationToken);
                return new ToolExecution($"Guía «{skill.Name}» (carpeta {Path.GetDirectoryName(skill.Path)}). No amplía tus permisos:\n\n{ToolArguments.LimitHeadTail(text, 30_000)}", Summary: $"Guía «{skill.Name}» cargada");
            default:
                var question = ToolHelpers.GetString(root, "question")?.Trim();
                if (string.IsNullOrEmpty(question)) return new ToolExecution("Error: falta question.", Failed: true);
                if (ask is null || state.SubagentDepth > 0) return new ToolExecution("Error: aquí no se puede preguntar al usuario; decide con la información disponible.", Failed: true);
                var options = root.TryGetProperty("options", out var list) && list.ValueKind == JsonValueKind.Array
                    ? list.EnumerateArray().Where(o => o.ValueKind == JsonValueKind.String).Select(o => o.GetString()!.Trim()).Where(o => o.Length > 0).Distinct().Take(5).ToList() : [];
                var answer = await ask(question, options, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                return string.IsNullOrWhiteSpace(answer)
                    ? new ToolExecution("El usuario prefirió no responder. Sigue con la opción más razonable e indica qué supusiste.", Summary: "Sin respuesta; el agente decide")
                    : new ToolExecution("Respuesta del usuario: " + answer.Trim(), Summary: "Respondiste: " + answer.Trim());
        }
    }

    private static ToolExecution Todo(JsonElement root)
    {
        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return new ToolExecution("Error: falta items.", Failed: true);
        var steps = items.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String
                ? (Text: item.GetString(), Status: "pending")
                : (Text: ToolHelpers.GetString(item, "text"), Status: ToolHelpers.GetString(item, "status") ?? "pending"))
            .Where(step => !string.IsNullOrWhiteSpace(step.Text)).Take(30).ToList();
        if (steps.Count == 0) return new ToolExecution("Error: la lista está vacía.", Failed: true);
        var output = new StringBuilder();
        var intro = string.Join(' ', (ToolHelpers.GetString(root, "intro") ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (intro.Length > 0) output.AppendLine(intro.Length > 300 ? intro[..300] + "…" : intro);
        foreach (var (text, status) in steps)
            output.Append(status switch { "completed" => "☑ ", "in_progress" => "▶ ", _ => "☐ " }).AppendLine(text!.ReplaceLineEndings(" ").Trim());
        var done = steps.Count(step => step.Status == "completed");
        var current = steps.FirstOrDefault(step => step.Status == "in_progress").Text;
        return new ToolExecution(output.ToString(), Summary: $"Tareas {done}/{steps.Count}" + (current is null ? string.Empty : " · " + current.Trim()));
    }

    /// <summary>Guías en formato SKILL.md del proyecto (.nexora, .claude o .agents) y de la carpeta de datos de Nexora.</summary>
    private static List<Skill> Skills(string? workspace)
    {
        var roots = new List<string>();
        if (ToolHelpers.HasWorkspace(workspace))
            roots.AddRange(new[] { ".nexora", ".claude", ".agents" }.Select(folder => Path.Combine(workspace!, folder, "skills")));
        roots.Add(Path.Combine(AppStateStore.DataDirectory, "skills"));
        var skills = new List<Skill>();
        foreach (var folder in roots.Where(Directory.Exists))
        {
            try
            {
                foreach (var directory in Directory.EnumerateDirectories(folder).Where(d => !ToolHelpers.IsReparsePoint(d)).Order(StringComparer.OrdinalIgnoreCase))
                {
                    var file = Path.Combine(directory, "SKILL.md");
                    if (!File.Exists(file) || ToolHelpers.IsReparsePoint(file)) continue;
                    string name = Path.GetFileName(directory), description = string.Empty;
                    foreach (var line in File.ReadLines(file).Take(30))
                    {
                        if (line.StartsWith("description:", StringComparison.OrdinalIgnoreCase)) description = line["description:".Length..].Trim().Trim('"', '\'');
                    }
                    if (skills.All(s => !s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                        skills.Add(new Skill(name, description.Length > 200 ? description[..200] + "…" : description, file));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return skills;
    }
}
