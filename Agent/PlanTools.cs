using System.Text;
using System.Text.Json;
using NexoraAI.Data;
using NexoraAI.Services;

namespace NexoraAI.Agent;

/// <summary>Permite al agente gestionar la cola persistente de subtareas (pestaña PLAN).</summary>
public sealed class PlanTools(AppDatabase database, Func<string?> currentProject) : IToolExecutor
{
    public event Action? PlanChanged;

    public IEnumerable<JsonElement> GetDefinitions(AppState state)
    {
        // El plan del proyecto es del agente principal: un subagente solo resuelve la tarea que se le delegó.
        if (currentProject() is null || state.SubagentDepth > 0) yield break;
        yield return ToolHelpers.Definition("plan_list", "Lista las fases persistentes del proyecto, en orden, con su estado y sus identificadores.",
            new { type = "object", properties = new { }, additionalProperties = false });
        yield return ToolHelpers.Definition("plan_add", "Registra una sola vez las fases ordenadas y verificables de un proyecto nuevo. Cada fase debe describir un entregable concreto y su criterio de comprobación; no lo uses para anexar tareas a un plan existente.",
            new
            {
                type = "object",
                properties = new { items = new { type = "array", items = new { type = "string" } } },
                required = new[] { "items" },
                additionalProperties = false
            });
        yield return ToolHelpers.Definition("plan_complete", "Avanza solo la primera fase pendiente. Marca done=true únicamente tras terminar y comprobar sus entregables; usa done=false para reabrir una fase.",
            new
            {
                type = "object",
                properties = new Dictionary<string, object> { ["id"] = new { type = "string" }, ["done"] = new { type = "boolean" } },
                required = new[] { "id" },
                additionalProperties = false
            });
    }

    public bool Handles(string toolName) => toolName is "plan_list" or "plan_add" or "plan_complete";

    public Task<ToolExecution> ExecuteAsync(ChatToolCall call, AppState state, Func<string, string, Task<bool>> confirm, CancellationToken cancellationToken)
    {
        var project = currentProject();
        if (project is null) return Task.FromResult<ToolExecution>("Error: no hay un proyecto activo.");
        using var args = ToolHelpers.ParseArguments(call.Function.Arguments);
        var existingPlanKept = false;
        switch (call.Function.Name)
        {
            case "plan_add":
                if (!args.RootElement.TryGetProperty("items", out var items) || items.ValueKind is not (JsonValueKind.Array or JsonValueKind.String))
                    return Task.FromResult<ToolExecution>("Error: falta items (lista de fases, por ejemplo {\"items\":[\"Maquetar portada\",\"Formulario de contacto\"]}).");
                // Algunos modelos envían las fases como un único texto con una fase por línea.
                var texts = items.ValueKind == JsonValueKind.String
                    ? (items.GetString() ?? string.Empty).Split('\n').Select(line => line.Trim().TrimStart('-', '*', '•').Trim())
                    : items.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()?.Trim());
                var phases = texts.Where(text => !string.IsNullOrWhiteSpace(text)).Take(12).ToArray();
                if (phases.Length == 0) return Task.FromResult<ToolExecution>("Error: el plan debe incluir al menos una fase.");
                var existing = database.GetPlan(project);
                // Un plan terminado es de un encargo anterior: deja sitio al nuevo.
                if (existing.Count > 0 && existing.All(item => item.Done))
                {
                    database.ClearCompletedPlan(project);
                    existing = [];
                }
                if (existing.Count == 0)
                {
                    foreach (var phase in phases) database.AddPlan(project, phase!);
                    PlanChanged?.Invoke();
                }
                else existingPlanKept = true;
                break;
            case "plan_complete":
                var id = ToolHelpers.GetString(args.RootElement, "id");
                var done = !args.RootElement.TryGetProperty("done", out var d) || d.ValueKind != JsonValueKind.False;
                var plan = database.GetPlan(project);
                var target = plan.FirstOrDefault(p => p.Id == id) ?? (int.TryParse(id, out var index) && index >= 1 && index <= plan.Count ? plan[index - 1] : null);
                if (target is null) return Task.FromResult<ToolExecution>("Error: subtarea no encontrada; usa plan_list.");
                if (done)
                {
                    var next = plan.FirstOrDefault(item => !item.Done);
                    if (next is null) return Task.FromResult<ToolExecution>("Error: todas las fases ya están completadas.");
                    if (next.Id != target.Id)
                        return Task.FromResult<ToolExecution>($"Error: respeta el orden del plan. Completa primero «{next.Text}» (ID {next.Id}).");
                }
                database.SetPlanDone(target.Id, done);
                PlanChanged?.Invoke();
                break;
        }
        var output = new StringBuilder();
        if (existingPlanKept) output.AppendLine("El plan existente se conserva; no se añadieron fases duplicadas.");
        foreach (var item in database.GetPlan(project))
            output.Append(item.Done ? "[x] " : "[ ] ").Append(item.Id).Append(" · ").AppendLine(item.Text);
        return Task.FromResult<ToolExecution>(output.Length == 0 ? "El plan está vacío." : output.ToString());
    }
}
