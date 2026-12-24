using System.Text;
using System.Text.Json;

namespace NexoraAI.Services;

/// <summary>
/// Subagentes: el agente principal delega tareas acotadas a otros agentes, cada uno con el proveedor y el modelo que
/// elija (p. ej. un modelo local gratis para leer y resumir, o uno en la nube más capaz para una parte difícil). Cada
/// subagente es una ejecución independiente del mismo motor: no ve la conversación principal, no puede crear más
/// subagentes ni tocar el plan del proyecto, y devuelve su respuesta final.
/// </summary>
internal sealed class SubagentTool(ChatCompletionClient chat, AgentToolService tools, RunJournal journal) : IToolExecutor
{
    public const string ToolName = "subagent_run";
    public const int MaxTasks = 4;
    private const int MaxAnswerChars = 6_000;

    /// <summary>Progreso en vivo de los subagentes: (id de la llamada, texto).</summary>
    public event Action<string, string>? LiveOutput;

    /// <summary>Para pruebas: sustituye la lectura de claves del Administrador de credenciales.</summary>
    internal Func<ModelProvider, AppState, string>? KeyReader { get; set; }

    internal sealed record Option(ModelProvider Provider, string? DefaultModel);

    private string ReadKey(ModelProvider provider, AppState state) =>
        KeyReader?.Invoke(provider, state) ?? ModelProviders.ReadKey(provider, state);

    /// <summary>Proveedores utilizables: los locales sin clave y los que tienen una clave guardada.</summary>
    internal IReadOnlyList<Option> Available(AppState state) => ModelProviders.All
        .Where(provider => !provider.RequiresKey || ReadKey(provider, state).Length > 0)
        .Select(provider => new Option(provider, DefaultModel(provider, state)))
        .ToList();

    private static string? DefaultModel(ModelProvider provider, AppState state) =>
        state.ModelByProvider.TryGetValue(provider.Id, out var model) && !string.IsNullOrWhiteSpace(model) ? model
        : ModelProviders.Current(state).Id == provider.Id && !string.IsNullOrWhiteSpace(state.Model) ? state.Model
        : null;

    public IEnumerable<JsonElement> GetDefinitions(AppState state)
    {
        if (!state.SubagentsEnabled || state.SubagentDepth > 0 || !Directory.Exists(state.WorkspacePath)) yield break;
        var options = Available(state);
        if (options.Count == 0) yield break;
        var canEdit = AgentToolService.CanEdit(state.PermissionMode);
        var catalog = string.Join("; ", options.Select(option =>
            $"{option.Provider.Id} = {option.Provider.Name} ({(option.Provider.IsLocal ? "local, sin coste" : "nube, consume tu cuota")}" +
            (option.DefaultModel is null ? ", indica model" : $", modelo por defecto {option.DefaultModel}") + ")"));
        var description =
            "Delega tareas a subagentes: agentes independientes, cada uno con el proveedor y el modelo que elijas. " +
            "Úsalo para repartir trabajo acotado (revisar varias partes del proyecto a la vez, investigar un error, redactar o revisar un archivo) " +
            "o para usar un modelo más adecuado para una parte. El subagente NO ve esta conversación: describe en task el objetivo completo, " +
            "los archivos o carpetas implicados y qué debe devolver. Devuelve la respuesta final de cada subagente. " +
            "access=lectura (por defecto): solo lee y busca en el proyecto; varias tareas de lectura se ejecutan en paralelo. " +
            (canEdit ? "access=edicion: además escribe archivos y usa la terminal con tus mismos permisos; se ejecutan de una en una y debes comprobar su trabajo. "
                     : "La edición no está disponible en el modo actual. ") +
            $"Máximo {MaxTasks} tareas por llamada. Proveedores disponibles: {catalog}.";
        yield return Definition(ToolName, description, new
        {
            type = "object",
            properties = new Dictionary<string, object>
            {
                ["tasks"] = new
                {
                    type = "array",
                    minItems = 1,
                    maxItems = MaxTasks,
                    items = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["task"] = new { type = "string", description = "Instrucciones completas para el subagente." },
                            ["provider"] = new { type = "string", @enum = options.Select(option => option.Provider.Id).ToArray() },
                            ["model"] = new { type = "string", description = "Modelo del proveedor; si se omite se usa el predeterminado." },
                            ["access"] = new { type = "string", @enum = canEdit ? new[] { "lectura", "edicion" } : new[] { "lectura" } }
                        },
                        required = new[] { "task", "provider" },
                        additionalProperties = false
                    }
                }
            },
            required = new[] { "tasks" },
            additionalProperties = false
        });
    }

    private static JsonElement Definition(string name, string description, object parameters)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new { type = "function", function = new { name, description, parameters } }));
        return document.RootElement.Clone();
    }

    public bool Handles(string toolName) => toolName == ToolName;

    internal sealed record Assignment(int Index, string Task, Option Option, string Model, bool Edit);

    public async Task<ToolExecution> ExecuteAsync(ChatToolCall call, AppState state, Func<string, string, Task<bool>> confirm, CancellationToken cancellationToken)
    {
        if (!state.SubagentsEnabled) return new ToolExecution("Error: los subagentes están desactivados en Capacidades.", Failed: true);
        if (state.SubagentDepth > 0) return new ToolExecution("Error: un subagente no puede crear otros subagentes.", Failed: true);
        using var args = ToolArguments.Parse(call.Function.Arguments);
        var root = args.RootElement;

        // Se aceptan también una sola tarea en la raíz ({"task":…,"provider":…}), frecuente en modelos pequeños.
        var items = root.TryGetProperty("tasks", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object).ToList()
            : root.TryGetProperty("task", out _) ? [root] : [];
        if (items.Count == 0) return new ToolExecution("Error: falta tasks, por ejemplo {\"tasks\":[{\"task\":\"Revisa css/ y resume los estilos\",\"provider\":\"lmstudio\"}]}.", Failed: true);
        if (items.Count > MaxTasks) return new ToolExecution($"Error: como máximo {MaxTasks} tareas por llamada.", Failed: true);

        var options = Available(state);
        var assignments = new List<Assignment>();
        foreach (var (item, index) in items.Select((item, index) => (item, index + 1)))
        {
            var task = ToolArguments.GetString(item, "task")?.Trim();
            if (string.IsNullOrWhiteSpace(task)) return new ToolExecution($"Error: la tarea {index} no tiene task.", Failed: true);
            var providerId = ToolArguments.GetString(item, "provider")?.Trim();
            var option = options.FirstOrDefault(o => o.Provider.Id.Equals(providerId, StringComparison.OrdinalIgnoreCase));
            if (option is null)
                return new ToolExecution($"Error: proveedor «{providerId}» no disponible en la tarea {index}. Usa uno de: {string.Join(", ", options.Select(o => o.Provider.Id))}.", Failed: true);
            var model = ToolArguments.GetString(item, "model")?.Trim();
            if (string.IsNullOrWhiteSpace(model)) model = option.DefaultModel;
            if (string.IsNullOrWhiteSpace(model))
                return new ToolExecution($"Error: {option.Provider.Name} no tiene modelo predeterminado; indica model en la tarea {index}. "
                    + await ModelHintAsync(option.Provider, state, cancellationToken), Failed: true);
            var edit = string.Equals(ToolArguments.GetString(item, "access"), "edicion", StringComparison.OrdinalIgnoreCase);
            if (edit && !AgentToolService.CanEdit(state.PermissionMode))
                return new ToolExecution("Error: el modo actual no permite editar; usa access=lectura.", Failed: true);
            assignments.Add(new Assignment(index, task, option, model, edit));
        }

        var summary = string.Join("\n", assignments.Select(a =>
            $"{a.Index}. {a.Option.Provider.Name} · {a.Model} · {(a.Edit ? "edición" : "lectura")}{(a.Option.Provider.IsLocal ? string.Empty : " · consume cuota en la nube")}\n   {Short(a.Task, 200)}"));
        if (!await confirm("Lanzar subagentes", $"El agente quiere delegar {assignments.Count} tarea(s):\n{summary}"))
            return "El usuario rechazó lanzar los subagentes.";

        // Las de lectura no se pisan entre sí: van en paralelo. Las de edición, de una en una y después.
        var results = new SubagentResult[assignments.Count];
        var readers = assignments.Where(a => !a.Edit).ToList();
        await Task.WhenAll(readers.Select(async a => results[a.Index - 1] = await RunAsync(a, call.Id, state, confirm, cancellationToken)));
        foreach (var a in assignments.Where(a => a.Edit))
            results[a.Index - 1] = await RunAsync(a, call.Id, state, confirm, cancellationToken);

        var output = new StringBuilder();
        foreach (var result in results)
        {
            var a = result.Assignment;
            output.AppendLine($"## Subagente {a.Index} · {a.Option.Provider.Name} · {a.Model} · {(a.Edit ? "edición" : "lectura")} · {Status(result.Status)} · {result.Rounds} rondas");
            if (result.Error is not null) output.AppendLine("Error: " + result.Error);
            output.AppendLine(string.IsNullOrWhiteSpace(result.Answer) ? "(sin respuesta final)" : ToolArguments.LimitHeadTail(result.Answer.Trim(), MaxAnswerChars));
            if (result.ChangedFiles.Count > 0) output.AppendLine("Archivos modificados: " + string.Join(", ", result.ChangedFiles));
            output.AppendLine();
        }
        var changed = results.Any(r => r.ChangedFiles.Count > 0);
        if (changed) output.AppendLine("Comprueba los cambios de los subagentes antes de darlos por buenos.");
        var failedAll = results.All(r => r.Error is not null);
        return new ToolExecution(output.ToString().TrimEnd(), Changed: changed, Failed: failedAll,
            Summary: $"{results.Count(r => r.Error is null)} de {results.Length} subagentes terminaron");
    }

    internal sealed record SubagentResult(Assignment Assignment, string Status, int Rounds, string? Answer, List<string> ChangedFiles, string? Error);

    private async Task<SubagentResult> RunAsync(Assignment a, string callId, AppState parent, Func<string, string, Task<bool>> confirm, CancellationToken token)
    {
        var label = $"#{a.Index} {a.Option.Provider.Name}";
        var settings = Configure(parent, a, ReadKey(a.Option.Provider, parent));
        var chatTask = new TaskConversation { WorkspacePath = parent.WorkspacePath, Title = "Subagente: " + Short(a.Task, 60) };
        chatTask.Messages.Add(new ConversationMessage { Role = "user", Content = a.Task });
        var run = new AgentRun(chatTask.Id, a.Task, RunProfile.From(settings));
        LiveOutput?.Invoke(callId, $"[{label}] Iniciando con {a.Model} ({(a.Edit ? "edición" : "lectura")})…\n");
        string? error = null;
        try
        {
            await new AgentEngine(chat, tools, journal).ExecuteAsync(run, chatTask, settings, false, confirm, () => Task.CompletedTask,
                update =>
                {
                    if (update.Phase is "tool" or "retry" or "budget" && !string.IsNullOrWhiteSpace(update.Text))
                        LiveOutput?.Invoke(callId, $"[{label}] {Short(update.Text, 220)}\n");
                }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception failure) { error = failure.Message; }

        List<ConversationMessage> messages;
        lock (chatTask.Messages) messages = chatTask.Messages.ToList();
        var answer = messages.LastOrDefault(m => m.Role == "assistant" && !m.IsInternal && !string.IsNullOrWhiteSpace(m.Content))?.Content;
        var changed = messages.Where(m => m.Role == "tool" && m.ToolChanged && m.ToolChangedPath is { Length: > 0 })
            .Select(m => m.ToolChangedPath!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (error is null && run.Status is "failed") error = "la ejecución del subagente falló";
        LiveOutput?.Invoke(callId, $"[{label}] {Status(run.Status)}{(error is null ? string.Empty : " · " + error)}\n");
        return new SubagentResult(a, run.Status, run.Rounds, answer, changed, error);
    }

    /// <summary>Copia de los ajustes del agente principal con el proveedor, el modelo y los permisos del subagente.</summary>
    internal static AppState Configure(AppState parent, Assignment a, string key)
    {
        var settings = JsonSerializer.Deserialize<AppState>(JsonSerializer.Serialize(parent))!;
        settings.Tasks = [];
        settings.WorkspacePath = parent.WorkspacePath;
        settings.ReplyLanguage = parent.ReplyLanguage;
        settings.ProviderId = a.Option.Provider.Id;
        settings.ProviderName = a.Option.Provider.Name;
        settings.BaseUrl = a.Option.Provider.BaseUrl;
        settings.Model = a.Model;
        settings.ApiKey = key;
        settings.MaxOutputTokens = null;
        settings.SubagentDepth = parent.SubagentDepth + 1;
        if (!a.Edit)
        {
            // Lectura: solo herramientas de archivos de lectura y búsqueda.
            settings.PermissionMode = "safe";
            settings.TerminalEnabled = false;
            settings.McpEnabled = false;
            settings.ComputerUseEnabled = false;
        }
        settings.ComputerUseEnabled = false; // el escritorio del usuario nunca se delega
        return settings;
    }

    private static async Task<string> ModelHintAsync(ModelProvider provider, AppState state, CancellationToken token)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var models = await new ModelCatalogClient().ListAsync(provider, ModelProviders.ReadKey(provider, state), timeout.Token);
            return models.Count == 0 ? "El proveedor no devolvió modelos." : "Modelos disponibles: " + string.Join(", ", models.Take(25)) + (models.Count > 25 ? "…" : ".");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) { return $"No se pudo consultar la lista de modelos ({error.Message})."; }
    }

    private static string Status(string status) => status switch
    {
        "answered" => "terminó",
        "verified" => "terminó y verificó",
        "unverified" => "terminó sin verificar",
        "repeated" => "se detuvo por repetirse",
        "paused" => "agotó sus rondas",
        "failed" => "falló",
        "stopped" => "detenido",
        _ => status
    };

    private static string Short(string text, int max)
    {
        var line = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return line.Length <= max ? line : line[..(max - 1)] + "…";
    }
}
