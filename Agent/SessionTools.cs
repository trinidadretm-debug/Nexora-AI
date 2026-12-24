using System.Text;
using System.Text.Json;
using NexoraAI.Services;

namespace NexoraAI.Agent;

/// <summary>Organización del trabajo: lista de tareas de la petición, preguntas al usuario y guías (skills) del proyecto.</summary>
/// <param name="ask">Muestra la pregunta y devuelve la respuesta, o null si el usuario no contesta.</param>
public sealed class SessionTools(Func<string, IReadOnlyList<string>, CancellationToken, Task<string?>>? ask = null) : IToolExecutor
{
    /// <summary>Más nombres alargarían demasiado cada petición al modelo.</summary>
    public const int MaxSkills = 60;

    public IEnumerable<JsonElement> GetDefinitions(AppState state)
    {
        // Un subagente resuelve una tarea acotada y no habla con el usuario.
        if (state.SubagentDepth == 0)
        {
            yield return ToolHelpers.Definition("todo_write", "Tarjeta de tareas que ve el usuario: qué vas a hacer y el avance de cada paso. Llámala antes que ninguna otra herramienta (salvo skill_load) y cada vez que cambies de paso, siempre con la lista completa y un solo paso in_progress. Hazlos en el orden de la lista, sin dejar ninguno atrás; un paso está completed solo si lo has comprobado. Para las fases de un proyecto nuevo usa plan_add.",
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
        if (state.FileSystemEnabled && SkillStore.Enabled(state).Take(MaxSkills).ToList() is { Count: > 0 } skills)
            yield return ToolHelpers.Definition("skill_load", "Carga las instrucciones de una habilidad (SKILL.md) cuando la tarea encaje o el usuario escriba /nombre. Disponibles: "
                + string.Join("; ", skills.Select(s => $"{s.Name}: {s.Description}")),
                new
                {
                    type = "object",
                    properties = new Dictionary<string, object>
                    {
                        ["name"] = new { type = "string", @enum = skills.Select(s => s.Name).ToArray() },
                        ["file"] = new { type = "string", description = "Opcional: archivo de texto de la habilidad que quieres leer, con la ruta que devuelve la primera carga." }
                    },
                    required = new[] { "name" },
                    additionalProperties = false
                });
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
                return LoadSkill(root, state);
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

    private static ToolExecution LoadSkill(JsonElement root, AppState state)
    {
        var name = ToolHelpers.GetString(root, "name")?.Trim().TrimStart('/');
        var skill = SkillStore.Enabled(state).FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (skill is null) return new ToolExecution("Error: esa habilidad no existe o está desactivada.", Failed: true);
        try
        {
            var files = SkillStore.Files(skill);
            if (ToolHelpers.GetString(root, "file")?.Trim().Replace('\\', '/') is { Length: > 0 } file && !file.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase))
            {
                // Solo archivos de la lista: así no se puede salir de la carpeta de la habilidad.
                var match = files.FirstOrDefault(f => f.Equals(file.StartsWith("./", StringComparison.Ordinal) ? file[2..] : file, StringComparison.OrdinalIgnoreCase));
                return match is null
                    ? new ToolExecution($"Error: «{skill.Name}» no tiene ese archivo. Disponibles: {(files.Count == 0 ? "ninguno" : string.Join(", ", files))}", Failed: true)
                    : new ToolExecution($"{match} de «{skill.Name}»:\n\n{ToolArguments.LimitHeadTail(SkillStore.ReadText(Path.Combine(skill.Folder, match)), 30_000)}", Summary: $"{match} leído");
            }
            var text = ToolArguments.LimitHeadTail(SkillStore.ReadText(skill.Path), 30_000);
            // Las habilidades hechas para otros agentes usan sus nombres de herramientas y una variable con lo que escribe el usuario.
            var notes = (text.Contains("$ARGUMENTS", StringComparison.Ordinal) ? $"\n\n[Nexora] $ARGUMENTS es lo que el usuario escribió después de /{skill.Name}; si no escribió nada, dedúcelo de su petición." : string.Empty)
                + (text.Contains("allowed-tools:", StringComparison.OrdinalIgnoreCase) ? "\n\n[Nexora] Las herramientas de allowed-tools son de otro agente: usa las equivalentes de Nexora (Read, Grep y Glob → workspace_read_file, fs_regex_search y fs_glob; Write y Edit → workspace_write_file y workspace_multi_edit; Bash → terminal_run). En Windows, ./gradlew es .\\gradlew.bat." : string.Empty);
            return new ToolExecution($"Habilidad «{skill.Name}» (carpeta {skill.Folder}). No amplía tus permisos:\n\n{text}{notes}" +
                (files.Count == 0 ? string.Empty : "\n\nArchivos de la habilidad (léelos con skill_load y file solo si los necesitas; sus scripts se ejecutan desde esa carpeta con terminal_run):\n" + string.Join('\n', files)),
                Summary: $"Habilidad «{skill.Name}» cargada");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { return new ToolExecution("Error: " + error.Message, Failed: true); }
    }
}
