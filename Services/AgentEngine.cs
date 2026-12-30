using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;

namespace NexoraAI.Services;

internal sealed record RunUpdate(string Phase, string Text, ConversationMessage? Message = null,
    string? ToolName = null, string? ToolCallId = null, string? Arguments = null);

internal sealed partial class AgentEngine(ChatCompletionClient chat, AgentToolService tools, RunJournal journal)
{
    public async Task ExecuteAsync(
        AgentRun run, TaskConversation task, AppState settings, bool resume,
        Func<string, string, Task<bool>> confirm, Func<Task> saveMessages,
        Action<RunUpdate> update, CancellationToken cancellationToken,
        Func<IReadOnlyList<ConversationMessage>>? takeSteering = null)
    {
        if (run.Profile != RunProfile.From(settings))
            throw new InvalidOperationException("La carpeta, el proveedor, el modelo o los permisos cambiaron. Restaura la configuración anterior para reanudar esta ejecución.");

        // Un subagente corre dentro de la ejecución principal, que ya tiene reservado el motor.
        using var lease = settings.SubagentDepth > 0 ? null : journal.Acquire();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(settings.SubagentDepth > 0 ? TimeSpan.FromMinutes(30)
            : settings.PermissionMode == "full" ? TimeSpan.FromHours(8) : TimeSpan.FromMinutes(90));
        var token = budget.Token;
        var rounds = settings.PermissionMode switch
        {
            "full" => settings.Reasoning == "deep" ? 400 : 200,
            "autonomous" => 100,
            _ => 40
        };
        // Los subagentes resuelven una tarea acotada: margen suficiente para investigar, sin bucles largos.
        if (settings.SubagentDepth > 0) rounds = settings.PermissionMode == "safe" ? 25 : Math.Min(rounds, 60);
        var nudges = 0;
        var emptyNudges = 0;
        var cutNudges = 0;
        var malformedToolNudges = 0;
        var repetition = new RepeatedAction();
        var failures = new FailureStreak();
        var steering = new List<ConversationMessage>();
        // Lo que aún falta apuntar en la lista de tareas (ver ListNote).
        List<string> pendingSteps = [], newRequests = [];
        var listDue = false;
        // La web cambió y nadie la ha mirado todavía en el navegador (panel_browser check).
        var pageCheckDue = false;
        var pageCheckNudges = 0;
        // Idioma del usuario: el de su petición (o, si es muy corta como "continuar", el de su primer mensaje del hilo).
        var language = LanguageHint.Detect(run.Objective.Length >= 25 ? run.Objective
            : task.Messages.FirstOrDefault(m => m.Role == "user" && !m.IsInternal)?.Content ?? run.Objective);
        var pending = run.PendingTool;
        var trackProjectPlan = false;
        // Etapas sin cerrar del encargo y aviso de que acaba de cerrarse una.
        List<string> openPhases = [];
        var stageFinished = false;
        var structureNotes = 0;
        var hasUnverifiedChange = false;
        var checkPassedSinceChange = false;
        var localContextLimit = (int?)null;
        var localContextQueries = 0;
        // Solo lo que pudo cambiar archivos (o una comprobación a medias) deja pendiente una verificación; una navegación
        // o un servidor interrumpidos no.
        if (resume && pending is not null && (IsProjectMutationTool(pending) || pending is "workspace_run_check"))
        {
            run.NeedsVerification = true;
            run.VerificationPassed = null;
        }
        hasUnverifiedChange = resume && run.NeedsVerification;

        run.Status = "running";
        run.PendingTool = null;
        journal.Record(run, resume ? "resume" : "start", resume ? "Ejecución reanudada" : "Ejecución iniciada", pending);
        var definitions = tools.GetToolDefinitions(settings);
        var instructions = settings.FileSystemEnabled ? ProjectInstructions.Load(settings.WorkspacePath) : string.Empty;
        try
        {
            if (resume)
            {
                await SaveAsync(new ConversationMessage
                {
                    Role = "user",
                    Content = "Nexora se cerró a mitad del trabajo y lo retomas ahora: los servidores y procesos que hubieras iniciado ya no están en marcha. " + (pending is null
                        ? "Retoma el objetivo de esta ejecución desde el historial. Comprueba el estado actual antes de modificarlo."
                        : $"La ejecución anterior se interrumpió durante {pending}. Su efecto es incierto. Inspecciona el estado actual antes de decidir qué hacer; evita repetir la acción a ciegas.")
                }, display: false);
            }

            var enabled = definitions.Select(definition => definition.GetProperty("function").GetProperty("name").GetString()!)
                .ToHashSet(StringComparer.Ordinal);
            // Solo la petición de ESTA ejecución decide si se obliga a escribir o a planificar. Antes se miraba todo el
            // historial del hilo, y un "crea…" antiguo dejaba al modelo con únicamente workspace_write_file en cualquier
            // petición posterior (p. ej. "levanta el servidor"), que acababa en "el modelo no llamó a la herramienta".
            var requireWorkspaceWrite = enabled.Contains("workspace_write_file")
                && IsFileCreationRequest(run.Objective, []);
            var requireProjectPlan = enabled.Contains("plan_add") && (IsNewProjectRequest(run.Objective, []) || TaskBrief.IsLarge(run.Objective));
            // «Continúa» sigue por la primera etapa sin terminar, también tras cerrar y abrir Nexora.
            openPhases = enabled.Contains("plan_complete") && TaskBrief.LastPlan(task.Messages) is { } lastPlan ? TaskBrief.OpenPhases(lastPlan.Content) : [];
            if (!requireProjectPlan && !resume && !TaskBrief.IsFollowUp(run.Objective)) openPhases = [];
            var phaseNudges = 0;
            trackProjectPlan = requireProjectPlan || openPhases.Count > 0;
            // Un plan ya terminado es de un encargo anterior; al reanudar vale el que haya.
            var projectPlanCreated = !requireProjectPlan || openPhases.Count > 0 || resume && TaskBrief.LastPlan(task.Messages) is not null;
            var workspaceWriteAttempted = false;
            var projectPhaseChanged = false;
            var projectPhaseVerified = false;
            // Evidencia de una fase que no cambió archivos (p. ej. importar la base de datos con terminal_run).
            var projectPhaseEvidence = false;
            // Acciones aplazadas por ir detrás de otra con efectos: el modelo no puede darlas por hechas.
            var deferredCalls = new Dictionary<string, string>(StringComparer.Ordinal);
            var deferredNudges = 0;
            // Pasos sin terminar de la tarjeta de tareas, según la última llamada a todo_write.
            string[] openTasks = [];
            // Una continuación hereda los pasos que quedaron a medias, también tras cerrar y abrir Nexora.
            var trackedTasks = TaskBrief.LastTodo(task.Messages) is { } lastTodo ? TaskBrief.OpenSteps(lastTodo.Content) : [];
            // Toda petición entra en la lista: hasta que el modelo la envíe con todo_write, se le recuerda lo que debe incluir.
            pendingSteps = trackedTasks.ToList();
            listDue = enabled.Contains("todo_write");
            var roundsWithoutList = 0;
            var droppedTasks = new List<string>();
            // Pasos que el modelo adelantó sin hacerlos; se avisa una vez de cada uno.
            var skippedTasks = new List<string>();
            var changedFiles = false;
            var briefReviewed = false;
            var openTasksNudged = false;
            // La lista no se cree a ciegas: un «Corregir…» sin el cambio que le corresponde vuelve a pendiente.
            string? lastList;
            // workSinceList: acciones cuyo efecto no se conoce por archivo (un comando, un clic, un subagente).
            bool workSinceList = false, verifiedSinceList = false;
            var changedSinceList = new List<string>();
            var changedInRun = new List<string>();
            lock (task.Messages)
            {
                var listed = TaskBrief.LastTodo(task.Messages);
                lastList = listed?.Content;
                if (listed is not null)
                    foreach (var message in task.Messages.Skip(task.Messages.IndexOf(listed)).Where(message => message.ToolChanged)) NoteChange(message.ToolChangedPath);
            }
            void NoteChange(string? path)
            {
                if (string.IsNullOrEmpty(path)) { workSinceList = true; return; }
                changedSinceList.Add(path);
                changedInRun.Add(path);
            }
            var reopenedSteps = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            // Lecturas desde el último cambio, para no quedarse releyendo lo mismo sin empezar a corregir.
            var seenReads = new HashSet<string>(StringComparer.Ordinal);
            int rereads = 0, idleRounds = 0, idleNudges = 0;
            // Rondas sin cambiar archivos ni cerrar pasos, aunque haya clics y capturas de por medio.
            int openRounds = 0, openNudges = 0;
            var fileWriteNudges = 0;
            for (var round = 0; round < rounds; round++)
            {
                token.ThrowIfCancellationRequested();
                // Mensajes que el usuario entregó durante la ejecución: se insertan entre rondas, tras los resultados de herramientas.
                await DeliverSteeringAsync();
                var requiredTool = requireProjectPlan && !projectPlanCreated ? "plan_add"
                    : requireWorkspaceWrite && !workspaceWriteAttempted ? "workspace_write_file" : null;
                var turn = await CompleteAsync(requiredTool is not null, requiredTool);
                token.ThrowIfCancellationRequested();
                if (turn.ToolCalls.Count > 20)
                    throw new InvalidDataException("El modelo solicitó demasiadas herramientas en una ronda. Reanuda y pide acciones más pequeñas.");
                run.Rounds++;
                // Argumentos vacíos (herramientas sin parámetros) o JSON codificado dos veces no son llamadas truncadas.
                foreach (var call in turn.ToolCalls) call.Function.Arguments = ToolArguments.Normalize(call.Function.Arguments);
                var malformedCall = turn.ToolCalls.FirstOrDefault(call => !HasValidToolArguments(call.Function.Arguments));
                if (malformedCall is not null)
                {
                    var detail = $"{malformedCall.Function.Name}: argumentos JSON incompletos ({malformedCall.Function.Arguments.Length} caracteres).";
                    journal.Record(run, "tool_invalid", "El modelo generó argumentos de herramienta incompletos", detail);
                    if (malformedToolNudges++ < 2 && round + 1 < rounds)
                    {
                        await SaveAsync(new ConversationMessage
                        {
                            Role = "assistant",
                            Content = "El proveedor devolvió una llamada de herramienta incompleta. No ejecuté ni guardé ese archivo; voy a pedir el contenido en una llamada más pequeña."
                        });
                        await SaveAsync(new ConversationMessage
                        {
                            Role = "user",
                            Content = $"La llamada {malformedCall.Function.Name} llegó con argumentos JSON incompletos y no se ejecutó. Reintenta con JSON completo y válido. Si era un archivo grande, divide el trabajo en archivos más pequeños y solicita una sola escritura por llamada; conserva la ruta y el objetivo originales. No afirmes que se guardó hasta recibir confirmación de la herramienta."
                        }, display: false);
                        continue;
                    }
                    await SaveAsync(new ConversationMessage
                    {
                        Role = "assistant",
                        Content = "No pude guardar ese archivo: el proveedor truncó varias veces los argumentos JSON. No se aplicó la última escritura; reanuda la tarea para volver a intentarla en partes más pequeñas."
                    });
                    End("failed");
                    return;
                }
                var reply = new ConversationMessage
                {
                    Role = "assistant", Content = turn.Content,
                    ToolCalls = turn.ToolCalls.Count > 0 ? turn.ToolCalls.ToList() : null
                };
                // La escritura "obligatoria" solo se reclama si el modelo pegó código en vez de guardarlo: una petición
                // como "crea la base de datos" también activa la detección y no implica escribir un archivo.
                var missingRequiredAction = requiredTool is not null && reply.ToolCalls is null
                    && (requiredTool != "workspace_write_file" || reply.Content.Contains("```", StringComparison.Ordinal));
                if (requiredTool == "workspace_write_file" && reply.ToolCalls is null && !missingRequiredAction) workspaceWriteAttempted = true;
                await SaveAsync(reply, display: !missingRequiredAction);
                if (missingRequiredAction)
                {
                    if (fileWriteNudges++ < 2 && round + 1 < rounds)
                    {
                        await SaveAsync(new ConversationMessage
                        {
                            Role = "user",
                            Content = requiredTool == "plan_add"
                                ? "Antes de crear este proyecto, registra sus fases concretas con plan_add. Divide el objetivo en etapas verificables y no marques ninguna como completada todavía."
                                : "Tu respuesta anterior solo mostró código; no creó ningún archivo. Usa workspace_write_file con la ruta relativa y el contenido completo para guardarlo en la carpeta del proyecto. No respondas con otro bloque de código."
                        }, display: false);
                        continue;
                    }
                    await SaveAsync(new ConversationMessage
                    {
                        Role = "assistant",
                        Content = requiredTool == "plan_add"
                            ? "No pude iniciar el proyecto por fases porque el modelo no registró el plan."
                            : "No pude guardar los archivos porque el modelo no llamó a la herramienta de escritura. El código mostrado no se aplicó al proyecto."
                    });
                    End("failed");
                    return;
                }
                if (reply.ToolCalls is null && string.IsNullOrWhiteSpace(reply.Content) && emptyNudges++ < 1 && round + 1 < rounds)
                {
                    // El modelo solo razonó (<think>) sin responder ni actuar: se le pide que continúe una vez.
                    await SaveAsync(new ConversationMessage
                    {
                        Role = "user", Content = "Tu turno anterior no tuvo respuesta visible ni acción. Continúa: usa la herramienta necesaria o responde al usuario."
                    }, display: false);
                    continue;
                }
                if (turn.Cut is null || reply.ToolCalls is not null) cutNudges = 0;
                else
                {
                    // Una respuesta a medias no es la respuesta final: sin esto el trabajo se daba por terminado.
                    journal.Record(run, "cut_reply", "La respuesta del modelo llegó incompleta", turn.Cut == "length" ? "límite de tokens" : "conexión cerrada");
                    if (cutNudges++ < 3 && round + 1 < rounds)
                    {
                        update(new RunUpdate("retry", "La respuesta llegó incompleta; pido al modelo que continúe…"));
                        await SaveAsync(new ConversationMessage
                        {
                            Role = "user", Content = "Tu mensaje anterior se cortó antes de terminar" + (turn.Cut == "length" ? " porque alcanzó el límite de longitud" : " porque se cerró la conexión")
                                + ". Si ibas a usar una herramienta, úsala ahora. Si era tu respuesta al usuario, escríbela entera" + (turn.Cut == "length" ? ", más breve" : string.Empty) + ". No des por hecho nada que no hayas hecho."
                        }, display: false);
                        continue;
                    }
                    await SaveAsync(new ConversationMessage { Role = "assistant", Content = "La respuesta del modelo se cortó varias veces y ha quedado incompleta. El trabajo está en pausa: escribe «continúa» para seguir." });
                    End("paused");
                    return;
                }
                if (reply.ToolCalls is null)
                {
                    // El usuario entregó instrucciones nuevas mientras el modelo respondía: se atienden antes de terminar.
                    if (takeSteering?.Invoke() is { Count: > 0 } late && round + 1 < rounds)
                    {
                        steering.AddRange(late);
                        continue;
                    }
                    if (deferredCalls.Count > 0 && deferredNudges++ < 2 && round + 1 < rounds)
                    {
                        var list = string.Join("; ", deferredCalls.Values.Take(6));
                        deferredCalls.Clear();
                        await SaveAsync(new ConversationMessage
                        {
                            Role = "user", Content = $"Quedaron acciones aplazadas que NO se ejecutaron: {list}. Solicítalas ahora, de una en una, o explica por qué ya no hacen falta. No digas que están hechas."
                        }, display: false);
                        continue;
                    }
                    if (run.NeedsVerification && run.VerificationPassed != true && nudges++ < 2 && round + 1 < rounds)
                    {
                        await SaveAsync(new ConversationMessage
                        {
                            Role = "user", Content = "Aún falta una comprobación satisfactoria después del último cambio. Usa la prueba pertinente y corrige los fallos que observes. Si se rechazó la ejecución o no hay una prueba compatible, explica qué quedó pendiente."
                        }, display: false);
                        continue;
                    }
                    if (openPhases.Count > 0 && phaseNudges++ < 2 && round + 1 < rounds)
                    {
                        await SaveAsync(new ConversationMessage
                        {
                            Role = "user", Content = $"El encargo no está terminado: quedan {openPhases.Count} etapas. Sigue ahora con «{openPhases[0]}». Haz esa etapa completa, compruébala y ciérrala con plan_complete; después continúa con la siguiente. Si no se puede hacer, explica por qué."
                        }, display: false);
                        continue;
                    }
                    if (pageCheckDue && pageCheckNudges < 2 && round + 1 < rounds)
                    {
                        pageCheckNudges++;
                        await SaveAsync(new ConversationMessage
                        {
                            Role = "user", Content = "Cambiaste la web y no has comprobado cómo se ve después del último cambio. Levántala con server_start y ejecuta panel_browser con action check: revisa todas las páginas en escritorio y móvil. Añade a tu lista los fallos que encuentre, corrígelos y repite check. Si no se puede abrir en un navegador, explica por qué al usuario."
                        }, display: false);
                        continue;
                    }
                    if (openTasks.Length > 0 && !openTasksNudged && round + 1 < rounds)
                    {
                        // Un solo aviso: o termina lo que falta o deja la lista al día antes de responder.
                        var list = string.Join("; ", openTasks);
                        openTasksNudged = true;
                        await SaveAsync(new ConversationMessage
                        {
                            Role = "user", Content = $"Tu lista de tareas aún tiene pasos sin completar: {list}. Si falta trabajo, continúa. Si ya está hecho, actualiza todo_write y responde al usuario. Si algo no se puede hacer, explícalo."
                        }, display: false);
                        continue;
                    }
                    // Encargos largos y continuaciones: antes de dar por terminado, se compara lo hecho con lo que se pidió.
                    var absent = changedFiles && !briefReviewed ? MissingFromStructure() : [];
                    if (!briefReviewed && settings.SubagentDepth == 0 && round + 1 < rounds && (droppedTasks.Count > 0 || absent.Count > 0
                        || changedFiles && (run.Objective.Length >= 600 || TaskBrief.IsFollowUp(run.Objective))))
                    {
                        briefReviewed = true;
                        await SaveAsync(new ConversationMessage
                        {
                            Role = "user", Content = "Antes de terminar, compara el resultado con las peticiones del usuario, punto por punto y mirando los archivos reales (fs_glob), no de memoria: páginas, archivos, secciones, imágenes y funciones pedidas. "
                                + (droppedTasks.Count > 0 ? $"Dejaste sin hacer: {string.Join("; ", droppedTasks)}. " : string.Empty)
                                + (absent.Count > 0 ? $"De la estructura que dio el usuario no existen en el disco: {string.Join(", ", absent.Take(60))}. " : string.Empty)
                                + "Si falta algo que puedas hacer, hazlo ahora y compruébalo. Si está todo, responde con un resumen breve que diga también qué no se pudo hacer y por qué. No amplíes el trabajo más allá de lo pedido."
                        }, display: false);
                        continue;
                    }
                    End(run.NeedsVerification ? run.VerificationPassed == true ? "verified" : "unverified" : "answered");
                    return;
                }

                string? warning = null;
                bool pauseForRepetition = false, worked = false;
                var viewed = new List<string>();
                // Varias lecturas pueden ir juntas; de las acciones con efectos solo se ejecuta la primera de la ronda, para
                // que el modelo vea su resultado antes de decidir la siguiente.
                var firstEffect = reply.ToolCalls.FirstOrDefault(call => !IsReadOnlyTool(call.Function.Name))?.Id;
                foreach (var call in reply.ToolCalls)
                {
                    token.ThrowIfCancellationRequested();
                    var name = call.Function.Name;
                    if (name is "workspace_write_file" or "workspace_edit_file" or "workspace_multi_edit" or "fs_manage") workspaceWriteAttempted = true;
                    run.PendingTool = name;
                    var target = AgentActivity.TargetOf(call);
                    var heading = AgentActivity.Heading(AgentActivity.LabelOf(new ConversationMessage { ToolName = name }), target);
                    journal.Record(run, "tool_start", heading);
                    var narration = ActivityNarration.Starting(name, target);
                    update(new RunUpdate("tool", narration, ToolName: name, ToolCallId: call.Id, Arguments: call.Function.Arguments));
                    var watch = Stopwatch.StartNew();
                    ToolExecution result;
                    try
                    {
                        var deferred = firstEffect is not null && call.Id != firstEffect && !IsReadOnlyTool(name);
                        if (deferred) deferredCalls[CallKey(call)] = heading;
                        else
                        {
                            // Se considera retomada si coincide la llamada exacta o la misma herramienta sobre el mismo destino.
                            foreach (var key in deferredCalls.Where(entry => entry.Key == CallKey(call) || entry.Value == heading).Select(entry => entry.Key).ToList())
                                deferredCalls.Remove(key);
                        }
                        result = deferred
                            ? new ToolExecution("Acción aplazada (NO ejecutada): en esta ronda ya se ejecutó otra acción con efectos. Revisa su resultado y vuelve a solicitar esta herramienta en una llamada aparte.")
                            : trackProjectPlan && IsCompletingPlanPhase(call) && (projectPhaseChanged ? !projectPhaseVerified : !projectPhaseEvidence)
                            ? new ToolExecution(projectPhaseChanged
                                ? "Error: no se puede completar la fase todavía: sus cambios no tienen una comprobación satisfactoria. Verifícalos con workspace_run_check, una prueba o compilación en terminal_run, server_start o el navegador Playwright; después vuelve a llamar plan_complete."
                                : "Error: no se puede completar la fase todavía: no hay ningún cambio ni comprobación en esta fase. Implementa sus entregables y verifícalos; después vuelve a llamar plan_complete.",
                                Failed: true)
                            : enabled.Contains(name)
                            ? await tools.ExecuteAsync(call, settings, async (title, details) =>
                            {
                                // Acceso total sin confirmaciones: se autoriza solo, salvo lo que Guardrails marca como
                                // peligroso y las acciones que escriben o pulsan en otras aplicaciones del escritorio.
                                if (AutoApproves(settings, title))
                                {
                                    journal.Record(run, "auto_approve", "Autorizado automáticamente (Acceso total)", heading);
                                    return true;
                                }
                                update(new RunUpdate("approval", "Esperando tu autorización · " + heading));
                                var approved = await confirm(title, details);
                                if (approved) update(new RunUpdate("resume", narration, ToolName: name, ToolCallId: call.Id));
                                return approved;
                            }, token)
                            : new ToolExecution(UnknownTool(name, enabled));
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception error)
                    {
                        result = new ToolExecution($"Error en {name}: {error.Message}");
                    }
                    if (name == "plan_add" && !result.Text.StartsWith("Error", StringComparison.OrdinalIgnoreCase))
                        projectPlanCreated = true;
                    if (trackProjectPlan && name is "plan_add" or "plan_complete" or "plan_list" && !result.Failed && result.Text.Contains('['))
                    {
                        var left = TaskBrief.OpenPhases(result.Text);
                        if (name == "plan_complete" && left.Count < openPhases.Count)
                        {
                            stageFinished = left.Count > 0;
                            phaseNudges = 0;
                            // La lista de tareas de la etapa cerrada no debe reclamarse en la siguiente.
                            openTasks = [];
                            trackedTasks = [];
                            pendingSteps = [];
                            // Cada etapa lleva su propia lista.
                            roundsWithoutList = 0;
                        }
                        openPhases = left;
                    }

                    if (name == "todo_write" && !result.Failed)
                    {
                        listDue = false;
                        roundsWithoutList = 0;
                        newRequests.Clear();
                        var dropped = TaskBrief.Dropped(trackedTasks, result.Text).Except(droppedTasks).ToList();
                        if (dropped.Count > 0)
                        {
                            droppedTasks.AddRange(dropped);
                            warning = $"Tu nueva lista de tareas ya no incluye estos pasos que estaban sin terminar: {string.Join("; ", dropped)}. Si siguen formando parte de lo pedido, vuelve a incluirlos ahora con todo_write; si no, continúa.";
                        }
                        var skipped = TaskBrief.Skipped(result.Text).Except(skippedTasks).ToList();
                        if (skipped.Count > 0)
                        {
                            skippedTasks.AddRange(skipped);
                            warning = (warning is null ? string.Empty : warning + "\n") + $"Has dejado atrás estos pasos de tu lista sin empezarlos: {string.Join("; ", skipped)}. Sigue el orden: si ya están hechos, compruébalos y márcalos completed; si no, hazlos ahora, antes del paso actual. Si dependen de un paso posterior, muévelos detrás de él en la lista con todo_write.";
                        }
                        droppedTasks.RemoveAll(step => TaskBrief.Dropped([step], result.Text).Count == 0);
                        var finished = TaskBrief.NewlyDone(lastList, result.Text);
                        // Como mucho dos avisos por paso: puede que ya estuviera bien o que lo arreglara otro cambio.
                        var unproven = workSinceList ? [] : finished.Where(step => !TaskBrief.Covers(step, changedSinceList, changedInRun) && reopenedSteps.GetValueOrDefault(step) is var times && times < 2 && !(times > 0 && verifiedSinceList)).ToList();
                        if (unproven.Count > 0)
                        {
                            foreach (var step in unproven) reopenedSteps[step] = reopenedSteps.GetValueOrDefault(step) + 1;
                            var corrected = TaskBrief.Reopen(result.Text, unproven);
                            result = result with { Text = corrected, Summary = TaskBrief.Progress(corrected) };
                            journal.Record(run, "steps_reopened", "Pasos marcados sin su cambio", string.Join("; ", unproven));
                            warning = (warning is null ? string.Empty : warning + "\n") + $"Has marcado como hechos estos pasos, pero {(changedSinceList.Count == 0 ? "no has cambiado ningún archivo desde tu lista anterior" : $"desde tu lista anterior solo has cambiado {string.Join(", ", changedSinceList.Select(Path.GetFileName).Distinct().Take(8))}, y no son los archivos de esos pasos")}: {string.Join("; ", unproven)}. Los he devuelto a pendientes. Haz ahora el primero editando su archivo y márcalo después. Si ya estaba resuelto, compruébalo (panel_browser check, workspace_run_check o una prueba) y vuelve a marcarlo.";
                        }
                        else if (finished.Count > 0)
                        {
                            workSinceList = verifiedSinceList = false;
                            changedSinceList.Clear();
                        }
                        lastList = result.Text;
                        var stillOpen = TaskBrief.OpenSteps(result.Text);
                        if (stillOpen.Count < trackedTasks.Count) openRounds = -1;
                        trackedTasks = stillOpen;
                        pendingSteps = trackedTasks.ToList();
                        openTasks = trackedTasks.ToArray();
                    }

                    if (IsWork(call, result))
                    {
                        if (result.Touched is { Count: > 0 } touched) foreach (var path in touched) NoteChange(path);
                        else if (result.Changed) NoteChange(result.ChangedPath);
                        else workSinceList = true;
                        worked = true;
                        seenReads.Clear();
                        rereads = 0;
                    }
                    else if (IsReadOnlyTool(name) && name != "todo_write" && !seenReads.Add(CallKey(call))) rereads++;
                    if (name != "server_start" && IsSuccessfulVerification(name, result)) verifiedSinceList = true;
                    if (name == "panel_browser" && !result.Failed && call.Function.Arguments.Contains("\"check\"", StringComparison.Ordinal)) pageCheckDue = false;
                    if (result.Changed && settings.SubagentDepth == 0 && enabled.Contains("panel_browser") && enabled.Contains("server_start") && (result.Touched ?? [result.ChangedPath ?? string.Empty]).Any(path => IsWebPage(path, settings.WorkspacePath))) pageCheckDue = true;
                    if (result.Changed)
                    {
                        changedFiles = true;
                        openRounds = -1;
                        run.NeedsVerification = true;
                        run.VerificationPassed = null;
                        hasUnverifiedChange = true;
                        checkPassedSinceChange = false;
                        if (trackProjectPlan)
                        {
                            projectPhaseChanged = true;
                            projectPhaseVerified = false;
                        }
                    }
                    if (result.Check is { } check)
                    {
                        if (ProjectChecks.NeedsApproval(check.Command))
                        {
                            if (run.LastCheck is null || run.LastCheck == check.Command || !check.Passed || !run.NeedsVerification)
                                run.LastCheck = check.Command;
                        }
                    }
                    if (IsVerificationAttempt(name, result))
                    {
                        checkPassedSinceChange = hasUnverifiedChange && IsSuccessfulVerification(name, result);
                        if (hasUnverifiedChange) run.VerificationPassed = checkPassedSinceChange;
                    }
                    if (trackProjectPlan && IsVerificationAttempt(name, result) && projectPhaseChanged)
                        projectPhaseVerified = checkPassedSinceChange;
                    // Una fase sin cambios de archivos se acredita con cualquier acción real que terminó bien (un comando
                    // de terminal correcto, un servidor que responde, una comprobación o una prueba en el navegador).
                    if (trackProjectPlan && !result.Failed && (IsSuccessfulVerification(name, result)
                        || name == "terminal_run" && result.Summary == "Salida 0"))
                        projectPhaseEvidence = true;
                    if (trackProjectPlan && name == "plan_complete" && IsCompletingPlanPhase(call)
                        && result.Text.Contains("[x]", StringComparison.Ordinal))
                    {
                        projectPhaseChanged = false;
                        projectPhaseVerified = false;
                        projectPhaseEvidence = false;
                    }

                    var output = ToolExecution.DescribeOutput(name, result.Text);
                    var (notice, pause) = repetition.Observe(call, output, result.Changed, round);
                    // Un resultado con resumen es un éxito aunque el contenido leído empiece por "Error".
                    var failed = result.Failed || result.Summary is null && FailureStreak.IsFailure(output);
                    var (failureNotice, failurePause) = failures.Observe(name, output, failed);
                    if (failureNotice is not null)
                    {
                        notice = notice is null ? failureNotice : notice + " " + failureNotice;
                        pause |= failurePause;
                    }
                    // Finish the batch so every requested tool has a response in the provider history.
                    pauseForRepetition |= pause;
                    if (notice is not null)
                    {
                        warning = heading + ". " + notice;
                        journal.Record(run, "repetition", heading, notice);
                    }
                    run.PendingTool = null;
                    try
                    {
                        journal.Record(run, "tool_result", name,
                            result.Check is not null || result.Changed ? output : Limit(output, 2_000),
                            result.Check, watch.ElapsedMilliseconds);
                    }
                    catch { run.PendingTool = name; throw; }
                    var activity = new ConversationMessage
                    {
                        Role = "tool", ToolCallId = call.Id, ToolName = name, Content = output,
                        ToolTarget = target, ToolNotice = notice, ToolSummary = result.Summary,
                        ToolExitCode = result.Check?.ExitCode, ToolChanged = result.Changed,
                        ToolChangedPath = result.ChangedPath, ToolChangedHash = result.ChangedHash
                    };
                    activity.ToolSummary = ActivityNarration.Completed(activity, target);
                    await SaveAsync(activity);
                    if (result.Images is { Count: > 0 } images) viewed.AddRange(images);
                }
                // La API solo admite imágenes en mensajes de usuario: van después de todos los resultados de la ronda.
                if (viewed.Count > 0)
                    await SaveAsync(new ConversationMessage
                    {
                        Role = "user", Images = viewed,
                        Content = "Imágenes devueltas por las herramientas: " + string.Join(", ", viewed.Select(Path.GetFileName))
                    }, display: false);
                if (pauseForRepetition) { End("repeated"); return; }
                // Un solo aviso por petición si el modelo se pone a trabajar sin haberla apuntado en la lista.
                if (listDue && ++roundsWithoutList == 2)
                    warning = (warning is null ? string.Empty : warning + "\n") + (ListNote() is { Length: > 0 } note ? note.TrimEnd()
                        : "Llevas varias acciones sin lista de tareas. Si la petición necesita más de un paso, llama ahora a todo_write con sus pasos y síguelos en orden; si es una consulta simple, continúa sin lista.");
                idleRounds = worked ? 0 : idleRounds + 1;
                if ((idleRounds >= 12 || rereads >= 4) && idleNudges < 5 && openTasks.Length > 0 && TaskBrief.WaitingChange(lastList) is { } waiting)
                {
                    idleNudges++;
                    journal.Record(run, "reading_loop", "Muchas lecturas sin ningún cambio", $"{idleRounds} rondas, {rereads} lecturas repetidas");
                    warning = (warning is null ? string.Empty : warning + "\n") + $"Llevas {idleRounds} rondas sin cambiar nada{(rereads > 0 ? $" y has repetido {rereads} lecturas" : string.Empty)}, y «{waiting}» sigue sin hacer. No vuelvas a leer lo que ya has leído: tu siguiente acción debe ser editar el archivo que lo causa con workspace_edit_file o workspace_multi_edit, aunque sea solo una parte. Si algo te lo impide, dilo.";
                    idleRounds = rereads = openRounds = 0;
                }
                // Solo queda comprobar y no termina de cerrarlo: se le pide una única comprobación y acabar.
                else if (++openRounds >= 14 && openNudges < 3 && openTasks.Length > 0 && TaskBrief.WaitingChange(lastList) is null)
                {
                    openNudges++;
                    journal.Record(run, "checking_loop", "Muchas comprobaciones sin cerrar ningún paso", $"{openRounds} rondas; quedan {openTasks.Length}");
                    warning = (warning is null ? string.Empty : warning + "\n") + $"Llevas {openRounds} rondas comprobando sin cerrar ningún paso ni cambiar nada. Solo falta: {string.Join("; ", openTasks)}. Haz ahora, una sola vez, la comprobación que falte de cada uno; no repitas las que ya salieron bien. Si algo falla, corrígelo; si no, márcalos con todo_write y responde al usuario con el resultado.";
                    openRounds = 0;
                }
                if (warning is not null)
                    await SaveAsync(new ConversationMessage { Role = "user", Content = warning }, display: false);
            }
            End("paused");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            End(cancellationToken.IsCancellationRequested ? "stopped" : "paused");
        }
        catch (Exception error)
        {
            // El motivo solo se veía en pantalla; en el registro permite saber después qué pasó.
            journal.Record(run, "error", "La ejecución falló", error.Message);
            End("failed");
            throw;
        }

        List<string> MissingFromStructure()
        {
            ConversationMessage[] all;
            lock (task.Messages) all = task.Messages.ToArray();
            return TaskBrief.Missing(all, settings.WorkspacePath);
        }

        string StructureNote()
        {
            var missing = MissingFromStructure();
            return missing.Count == 0 ? string.Empty
                : $"El usuario dio una estructura de carpetas y archivos: es obligatoria, con esos mismos nombres y ubicaciones. Comprobado ahora en el disco, todavía faltan {missing.Count}: {string.Join(", ", missing.Take(60))}. Si la tarea es completar el proyecto, inclúyelos en todo_write y créalos con contenido real, no vacíos.\n";
        }

        // Lo que el modelo aún no ha apuntado: pasos que quedaron a medias y peticiones que llegaron mientras trabajaba.
        string ListNote()
        {
            if (!listDue || pendingSteps.Count == 0 && newRequests.Count == 0) return string.Empty;
            return "Lista de tareas pendiente de actualizar: antes de seguir llama a todo_write con la lista completa. "
                + (pendingSteps.Count > 0 ? $"Conserva los pasos sin terminar: {string.Join("; ", pendingSteps)}. " : string.Empty)
                + (newRequests.Count > 0 ? $"Añade la petición nueva, dividida en pasos si hace falta: {string.Join("; ", newRequests)}. "
                    : TaskBrief.RequestStep(run.Objective) is null ? string.Empty : "Añade los pasos de la petición de esta ejecución. ")
                + "Después haz los pasos de uno en uno y márcalos al terminarlos. Si la petición es solo una pregunta, respóndela sin cambiar la lista.\n";
        }

        async Task DeliverSteeringAsync()
        {
            if (takeSteering?.Invoke() is { Count: > 0 } fresh) steering.AddRange(fresh);
            if (steering.Count == 0) return;
            foreach (var message in steering)
            {
                message.Role = "user";
                message.IsSteer = true;
                message.IsInternal = false;
                lock (task.Messages) task.Messages.Add(message);
                journal.Record(run, "steer", "Mensaje del usuario entregado durante la ejecución", Limit(message.Content, 500));
            }
            newRequests.AddRange(steering.Select(message => TaskBrief.RequestStep(message.Content)).OfType<string>());
            if (newRequests.Count > 0) listDue = true;
            steering.Clear();
            task.UpdatedAt = DateTimeOffset.Now;
            nudges = 0;
            await saveMessages();
        }

        async Task SaveAsync(ConversationMessage message, bool display = true)
        {
            message.IsInternal = !display;
            lock (task.Messages) task.Messages.Add(message);
            task.UpdatedAt = DateTimeOffset.Now;
            if (display) update(new RunUpdate("message", message.Content, message));
            await saveMessages();
        }

        async Task<ChatTurnResult> CompleteAsync(bool requireToolCall, string? requiredTool)
        {
            var provider = ModelProviders.Current(settings);
            var budgetRetries = 0;
            int? adaptiveLocalBudget = null;
            // Con el trabajo empezado se espera a que el servidor vuelva (unos dos minutos); en la primera petición, que quizá esté apagado, poco.
            var cutRetries = run.Rounds <= 1 ? 3 : 6;
            for (var attempt = 0; ; attempt++)
            {
                var started = false;
                // Lo que cambia de una ronda a otra va al final de la petición: delante del historial obligaba al servidor a
                // volver a leer toda la conversación en cada paso (con un modelo local, casi un minuto por acción).
                // La estructura se recuerda solo al empezar: repetida en cada paso, el modelo gastaba el turno en discutirla.
                var state = (structureNotes++ < 3 ? StructureNote() : string.Empty)
                    + ListNote()
                    + (openPhases.Count > 0
                        ? $"Trabajas por etapas. Etapa actual: «{openPhases[0]}»; después quedan {openPhases.Count - 1}. Haz solo esta etapa, completa y de verdad: su lista de tareas con todo_write, un archivo por llamada y su comprobación. Lee solo los archivos que necesite. Al terminar llama a plan_complete y pasa a la siguiente sin esperar al usuario.\n"
                        : string.Empty)
                    + (requireToolCall
                        ? requiredTool == "plan_add"
                            ? "El usuario pidió crear un proyecto. Antes de escribir archivos, divide este objetivo en fases concretas y verificables (por ejemplo estructura, configuración, implementación, comprobación) y regístralas con plan_add. Usa entre 4 y 8 fases adaptadas al objetivo; no uses una lista genérica si no aplica. No marques ninguna completa al crear el plan.\n"
                            : "El usuario pidió un cambio en archivos del proyecto. La carpeta de trabajo seleccionada es la raíz: guarda allí con nombres relativos, salvo que el usuario haya indicado una subcarpeta; no inventes carpetas. Debes usar workspace_write_file o workspace_edit_file para guardar el código directamente; no respondas mostrando el código en el chat.\n"
                        : string.Empty)
                    + (run.NeedsVerification && run.VerificationPassed != true
                        ? "Falta una comprobación satisfactoria tras el último cambio. Si hay una prueba previa fallida, repite esa misma comprobación.\n"
                        : string.Empty);
                var taskContext = $"Objetivo de esta ejecución, proporcionado por el usuario:\n{run.Objective}\n"
                    + (TaskBrief.IsFollowUp(run.Objective) ? "Es una continuación: lo que hay que terminar es el encargo que el usuario describió antes en este hilo. Léelo entero, mira qué archivos existen ya y sigue por lo que falte, no solo por el último detalle.\n" : string.Empty)
                    + "Si eliges una herramienta y el propósito del paso no es evidente, acompaña la llamada con una frase breve que conecte la acción con el objetivo. Describe solo el trabajo observable.\n"
                    + "Trabaja en ciclos pequeños: después de cada cambio en archivos o comando que pueda modificar el proyecto, inspecciona el resultado y ejecuta workspace_run_check antes de hacer otro cambio. Si falla, corrige el problema y vuelve a comprobar; no avances basándote en una comprobación fallida.\n"
                    + (trackProjectPlan
                        ? "Este proyecto tiene un plan persistente por fases. Consulta plan_list si necesitas recuperar el estado. Completa una fase con plan_complete únicamente cuando los entregables de esa fase estén escritos en el proyecto y la comprobación pertinente haya pasado; si no hay prueba automatizable, inspecciona los archivos y explica esa limitación. Mantén incompletas las fases pendientes o bloqueadas.\n"
                        : string.Empty)
                    + "Para corregir un proyecto, reproduce el fallo, cambia lo mínimo y vuelve a comprobarlo."
                    + "\n" + LanguageHint.Instruction(language);
                settings.ReplyLanguage = language;
                // LM Studio reports the actual loaded context window. Use it to compact and trim local histories too.
                var budget = !provider.IsLocal && settings.TokenBudgetByProvider.TryGetValue(provider.Id, out var b) ? b : (int?)null;
                if (provider.Id == "lmstudio")
                {
                    // Re-query while unknown: with JIT loading the model only reports its context after the first request.
                    if (localContextLimit is null && localContextQueries < 5)
                    {
                        localContextQueries++;
                        localContextLimit = await ContextBudget.ReadLocalContextLimitAsync(provider, settings.Model, cancellationToken: token);
                    }
                    // Some older LM Studio releases omit api/v0/models metadata; stay within a safe baseline.
                    budget = adaptiveLocalBudget ?? localContextLimit ?? 8_192;
                }
                taskContext += ProjectInstructions.Section(instructions, budget);
                if (settings.AutoCompact)
                {
                    try
                    {
                        var compacted = await ContextCompactor.CompactIfNeededAsync(chat, task, settings, budget, token,
                            () => update(new RunUpdate("compact-start", stageFinished ? "Etapa terminada: preparando la siguiente…" : "Compactando el contexto: resumiendo el trabajo anterior…")),
                            stageFinished && (provider.IsLocal || budget is not null));
                        stageFinished = false;
                        if (compacted is not null)
                        {
                            journal.Record(run, "compact", $"Contexto compactado: {compacted.Messages} mensajes resumidos", compacted.Summary);
                            update(new RunUpdate("compact", $"Contexto compactado · {compacted.Messages} mensajes resumidos", Arguments: compacted.Summary));
                            await saveMessages();
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception error)
                    {
                        // Si el resumen falla, se sigue con el recorte normal del historial.
                        journal.Record(run, "compact_failed", "No se pudo compactar el contexto", error.Message);
                        // Un rechazo por TPM en la petición de resumen también revela el límite del proveedor en la nube.
                        if (!provider.IsLocal && error is HttpRequestException
                            && ContextBudget.TryParseLimit(error.Message, out var compactLimit, out var compactRequested, out _, out _))
                        {
                            var learned = (int)(compactLimit * 0.75);
                            if (budget is { } existing && existing <= learned) learned = existing * 2 / 3;
                            settings.TokenBudgetByProvider[provider.Id] = learned;
                            budget = learned;
                            update(new RunUpdate("budget", $"{provider.Name} limita tu plan a {compactLimit:N0} tokens/min (la petición tenía {compactRequested:N0}). Contexto recortado a ~{learned:N0} tokens.",
                                Arguments: $"{provider.Id}:{learned}"));
                        }
                    }
                }
                var (history, tools) = budget is { } limit
                    ? ContextBudget.Fit(task, definitions, limit, taskContext, state)
                    : (RecentHistory(task), definitions);
                if (state.Length > 0)
                    history = [.. history, new ConversationMessage { Role = "user", IsInternal = true, Content = "Estado actual del trabajo (nota automática de Nexora, no es una petición nueva):\n" + state.TrimEnd() }];
                // Local servers: Fit already reserves room for the reply. Capping max_tokens would cut off the
                // reasoning of distilled models and truncate large workspace_write_file arguments.
                settings.MaxOutputTokens = budget is { } max && !provider.IsLocal ? ContextBudget.MaxOutputFor(max) : null;
                try
                {
                    update(new RunUpdate("waiting", $"Esperando a {provider.Name} · {settings.Model}"));
                    return await chat.CompleteTurnAsync(settings, history, tools, token, delta =>
                    {
                        started = true;
                        update(new RunUpdate("delta", delta));
                    }, onReasoning: reasoning =>
                    {
                        update(new RunUpdate("reasoning", reasoning));
                    }, taskContext: taskContext, requireToolCall: requireToolCall,
                        // No se recorta la lista a workspace_write_file: el modelo debe poder usar server_start, terminal_run,
                        // etc. Sin su esquema llamaba a esas herramientas "de memoria" con argumentos vacíos.
                        onlyWorkspaceWriteTool: false,
                        onlyToolName: requiredTool is "workspace_write_file" ? null : requiredTool);
                }
                catch (HttpRequestException error) when (!started && !provider.IsLocal && budgetRetries < 3
                    && ContextBudget.TryParseLimit(error.Message, out var tpm, out var requested, out var used, out var wait))
                {
                    budgetRetries++;
                    if (requested > tpm || error.StatusCode == HttpStatusCode.RequestEntityTooLarge)
                    {
                        // La petición no cabe nunca en el límite: reducir el contexto y reintentar al momento.
                        var next = (int)(tpm * 0.75);
                        if (budget is { } current && current <= next) next = current * 2 / 3;
                        settings.TokenBudgetByProvider[provider.Id] = next;
                        journal.Record(run, "budget", $"{provider.Name}: límite {tpm} tokens/min, petición {requested}. Presupuesto {next}.");
                        update(new RunUpdate("budget", $"{provider.Name} limita tu plan a {tpm:N0} tokens/min (la petición tenía {requested:N0}). Contexto recortado a ~{next:N0} tokens; reintentando…",
                            Arguments: $"{provider.Id}:{next}"));
                    }
                    else
                    {
                        // Cabe, pero se agotó la cuota del minuto: esperar lo que indica el proveedor.
                        var delay = wait is { } w ? TimeSpan.FromSeconds(Math.Min(65, w.TotalSeconds + 1)) : TimeSpan.FromSeconds(20);
                        update(new RunUpdate("retry", $"Cuota por minuto de {provider.Name} agotada ({used:N0}/{tpm:N0}). Reintento en {delay.TotalSeconds:0} s…"));
                        await Task.Delay(delay, token);
                    }
                }
                // El modelo no admite imágenes: sin retirarlas, todas las peticiones siguientes del hilo fallarían igual.
                catch (HttpRequestException error) when (!started && error.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound
                    or HttpStatusCode.UnsupportedMediaType or HttpStatusCode.UnprocessableEntity && DropViewedImages())
                {
                    journal.Record(run, "retry", "El modelo rechazó las imágenes de las herramientas; se continúa sin ellas.", error.Message);
                    update(new RunUpdate("retry", $"{settings.Model} no aceptó la imagen; continúo sin ella…"));
                }
                // La conexión se cortó sin respuesta (servidor reiniciado, conexión reutilizada ya cerrada): antes se abandonaba el trabajo.
                catch (Exception error) when (!started && attempt < cutRetries && error is HttpRequestException { StatusCode: null } or IOException)
                {
                    var delay = TimeSpan.FromSeconds(new[] { 1, 5, 10, 20, 30, 60 }[Math.Min(attempt, 5)]);
                    journal.Record(run, "retry", $"Se cortó la conexión con {provider.Name} (intento {attempt + 1}/{cutRetries})", error.Message);
                    update(new RunUpdate("retry", $"Se cortó la conexión con {provider.Name}. Reintento {attempt + 1}/{cutRetries} en {delay.TotalSeconds:0} s…"));
                    await Task.Delay(delay, token);
                }
                // Local servers may be reloading the model or freeing VRAM: allow more attempts and longer waits.
                // Nube: los picos de demanda (503 "high demand", 529 "overloaded", 429) suelen durar segundos o pocos minutos,
                // así que se reintenta hasta 5 veces con espera creciente (5, 10, 20, 30, 45 s ≈ 2 minutos en total).
                catch (HttpRequestException error) when (!started && attempt < (provider.IsLocal ? 4 : 5) && error.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout or (HttpStatusCode)529)
                {
                    var delay = provider.IsLocal
                        ? TimeSpan.FromSeconds((attempt + 1) * 5)
                        : TimeSpan.FromSeconds(new[] { 5, 10, 20, 30, 45 }[Math.Min(attempt, 4)]);
                    if (!provider.IsLocal)
                    {
                        var busy = error.StatusCode is HttpStatusCode.ServiceUnavailable or (HttpStatusCode)529 || error.Message.Contains("high demand", StringComparison.OrdinalIgnoreCase);
                        journal.Record(run, "retry", $"El proveedor devolvió HTTP {(int)error.StatusCode!.Value} (intento {attempt + 1}/5).");
                        update(new RunUpdate("retry", busy
                            ? $"{settings.Model} está saturado en {provider.Name} (HTTP {(int)error.StatusCode!.Value}). Reintento {attempt + 1}/5 en {delay.TotalSeconds:0} s…"
                            : $"{provider.Name} devolvió HTTP {(int)error.StatusCode!.Value}. Reintento {attempt + 1}/5 en {delay.TotalSeconds:0} s…"));
                        await Task.Delay(delay, token);
                        continue;
                    }
                    journal.Record(run, "retry", $"El proveedor devolvió HTTP {(int)error.StatusCode.Value}.");
                    var retryMessage = $"El proveedor devolvió HTTP {(int)error.StatusCode.Value}.";
                    if (provider.Id == "lmstudio" && budget is { } context && context > 4_096)
                    {
                        adaptiveLocalBudget = Math.Max(4_096, context * 3 / 4);
                        retryMessage += $" Reduciré el contexto a ~{adaptiveLocalBudget:N0} tokens y reintentaré.";
                    }
                    retryMessage += $" Reintento en {delay.TotalSeconds:0} s…";
                    update(new RunUpdate("retry", retryMessage));
                    await Task.Delay(delay, token);
                }
            }
        }

        bool DropViewedImages()
        {
            lock (task.Messages)
            {
                var withImages = task.Messages.Where(m => m is { Role: "user", IsInternal: true, Images.Count: > 0 }).ToList();
                foreach (var message in withImages)
                {
                    message.Images = null;
                    message.Content += "\n[El modelo no admite imágenes: no se han podido ver. Dilo si afecta al resultado.]";
                }
                return withImages.Count > 0;
            }
        }

        void End(string status)
        {
            run.Status = status;
            journal.Record(run, "status", run.StatusLabel);
            update(new RunUpdate("status", run.StatusLabel));
        }
    }

    /// <summary>
    /// En Acceso total con «sin confirmaciones», las autorizaciones rutinarias (comandos, comprobaciones, servidores,
    /// herramientas MCP, edición de archivos) se conceden solas. Las de control del escritorio tienen su propio ajuste,
    /// desactivado por defecto, y las de Guardrails (comandos destructivos) se piden siempre.
    /// </summary>
    internal static bool AutoApproves(AppState settings, string title) =>
        settings.PermissionMode == "full"
        && !title.StartsWith("guardrail:", StringComparison.Ordinal)
        && (title.Contains("escritorio", StringComparison.OrdinalIgnoreCase) ? settings.DesktopAutoApprove : settings.FullAutoApprove);

    /// <summary>Herramienta inexistente o desactivada: sugiere la que el modelo probablemente quería.</summary>
    internal static string UnknownTool(string name, IReadOnlySet<string> enabled)
    {
        var lower = name.ToLowerInvariant();
        string? suggestion = lower switch
        {
            _ when lower.Contains("mysql") || lower.Contains("sql") || lower.Contains("database") => "lab_sql",
            _ when lower.Contains("server") || lower.Contains("serve") => "server_start",
            _ when lower.Contains("command") || lower.Contains("shell") || lower.Contains("exec") || lower.Contains("terminal") || lower.Contains("run") => "terminal_run",
            _ when lower.Contains("write") || lower.Contains("create") || lower.Contains("save") => "workspace_write_file",
            _ when lower.Contains("todo") || lower.Contains("task") => "todo_write",
            _ when lower.Contains("glob") => "fs_glob",
            _ when lower.Contains("rename") || lower.Contains("move") || lower.Contains("delete") || lower.Contains("mkdir") => "fs_manage",
            _ when lower.Contains("fetch") || lower.Contains("browse") => "web_fetch",
            _ when lower.Contains("web") => "web_search",
            _ when lower.Contains("multi") => "workspace_multi_edit",
            _ when lower.Contains("edit") || lower.Contains("replace") || lower.Contains("patch") => "workspace_edit_file",
            _ when lower.Contains("read") || lower.Contains("open") || lower.Contains("cat") => "workspace_read_file",
            _ when lower.Contains("search") || lower.Contains("grep") || lower.Contains("find") => "fs_regex_search",
            _ when lower.Contains("list") || lower.Contains("tree") || lower.Contains("dir") => "workspace_list_files",
            _ => null
        };
        var hint = suggestion is not null && enabled.Contains(suggestion) ? $" Probablemente querías {suggestion}." : string.Empty;
        var available = string.Join(", ", enabled.Where(n => !n.StartsWith("mcp__", StringComparison.Ordinal)).OrderBy(n => n).Take(30));
        return $"Error: la herramienta «{name}» no existe o no está habilitada.{hint} Herramientas disponibles: {available}.";
    }

    private static bool IsCompletingPlanPhase(ChatToolCall call)
    {
        if (call.Function.Name != "plan_complete") return false;
        using var arguments = System.Text.Json.JsonDocument.Parse(call.Function.Arguments);
        return !arguments.RootElement.TryGetProperty("done", out var done) || done.ValueKind != System.Text.Json.JsonValueKind.False;
    }

    private static bool IsProjectMutationTool(string name) => name is "workspace_write_file" or "workspace_edit_file" or "workspace_multi_edit" or "fs_manage"
        || name == "terminal_run"
        || name.StartsWith("mcp__", StringComparison.Ordinal)
            && (name.Contains("write", StringComparison.OrdinalIgnoreCase)
                || name.Contains("edit", StringComparison.OrdinalIgnoreCase)
                || name.Contains("create", StringComparison.OrdinalIgnoreCase)
                || name.Contains("move", StringComparison.OrdinalIgnoreCase)
                || name.Contains("delete", StringComparison.OrdinalIgnoreCase)
                || name.Contains("patch", StringComparison.OrdinalIgnoreCase));

    private static string CallKey(ChatToolCall call) => call.Function.Name + "\n" + call.Function.Arguments;

    /// <summary>
    /// Solo cuenta como intento de verificación lo que de verdad comprueba: una comprobación permitida, un comando de
    /// prueba/compilación/lint o una petición HTTP en terminal, un servidor iniciado o el navegador. Un "dir" no verifica nada.
    /// </summary>
    private static bool IsVerificationAttempt(string name, ToolExecution result) => result.Check is not null
        || name is "server_start" or "http_request" or "panel_browser" or "android_app"
        || name == "terminal_run" && VerificationCommand().IsMatch(TerminalCommandLine(result.Text))
        || name.StartsWith("mcp__playwright__", StringComparison.OrdinalIgnoreCase);

    private static string TerminalCommandLine(string text) =>
        text.Split('\n').FirstOrDefault(line => line.StartsWith("$ ", StringComparison.Ordinal)) ?? string.Empty;

    [GeneratedRegex(@"\b(?:test|tests|build|lint|check|tsc|eslint|jest|vitest|mocha|pytest|unittest|phpunit|php\s+-l|node\s+--check|compileall|cargo|go\s+(?:build|test|vet)|dotnet\s+(?:build|test)|mvn|gradlew?|assemble\w*|curl|wget|Invoke-WebRequest|iwr|Invoke-RestMethod|irm)\b", RegexOptions.IgnoreCase)]
    private static partial Regex VerificationCommand();

    private static bool IsSuccessfulVerification(string name, ToolExecution result)
    {
        if (result.Failed) return false;
        if (result.Check is { Passed: true } check)
            return !check.Command.StartsWith("git ", StringComparison.Ordinal);
        if (name == "terminal_run") return result.Summary == "Salida 0" && VerificationCommand().IsMatch(TerminalCommandLine(result.Text));
        if (name == "http_request") return result.Summary?.StartsWith("HTTP 2", StringComparison.Ordinal) == true;
        if (name == "panel_browser") return result.Summary?.EndsWith("sin fallos visibles", StringComparison.Ordinal) == true;
        if (name == "android_app") return result.Summary?.StartsWith("APK abierto", StringComparison.Ordinal) == true;
        if (name == "server_start")
            return result.Summary?.StartsWith("http", StringComparison.OrdinalIgnoreCase) == true
                && System.Text.RegularExpressions.Regex.IsMatch(result.Text, @"La página responde HTTP 2\d\d", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                && !result.Text.Contains("⚠", StringComparison.Ordinal)
                && !result.Text.Contains("No se pudo pedir la página", StringComparison.OrdinalIgnoreCase);
        if (name.StartsWith("mcp__playwright__", StringComparison.OrdinalIgnoreCase))
            return result.Text.Contains("Page URL:", StringComparison.OrdinalIgnoreCase)
                && !System.Text.RegularExpressions.Regex.IsMatch(result.Text, @"(?:\b[1-9]\d*\s+(?:errors?|failed)\b|console error|uncaught exception|pageerror)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return false;
    }

    /// <summary>Archivo que cambia lo que se ve en una web con páginas HTML propias.</summary>
    private static bool IsWebPage(string? path, string? workspace)
    {
        var extension = Path.GetExtension(path ?? string.Empty).ToLowerInvariant();
        if (extension is ".html" or ".htm") return true;
        if (extension is not (".css" or ".js") || string.IsNullOrWhiteSpace(workspace)) return false;
        try { return Directory.EnumerateFiles(workspace, "*.html").Any(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Acción que pudo hacer avanzar un paso: cambió archivos o actuó fuera de ellos, y terminó bien.</summary>
    private static bool IsWork(ChatToolCall call, ToolExecution result)
    {
        var name = call.Function.Name;
        if (result.Changed) return true;
        if (result.Failed || IsReadOnlyTool(name) || result.Text.StartsWith("Acción aplazada", StringComparison.Ordinal) || result.Text.StartsWith("Error", StringComparison.Ordinal)
            || result.Text.StartsWith("El usuario rechazó", StringComparison.Ordinal)) return false;
        if (name == "terminal_run") return result.Summary == "Salida 0";
        if (name == "panel_browser") return Regex.IsMatch(call.Function.Arguments, "\"(?:click|fill|press_enter)\"");
        // Comprobar, preguntar, planificar o levantar la web no arregla nada.
        return name is not ("ask_user" or "plan_add" or "plan_complete" or "workspace_run_check" or "http_request")
            && !name.StartsWith("server_", StringComparison.Ordinal) && !name.Contains("__browser_navigate", StringComparison.Ordinal);
    }

    private static bool IsReadOnlyTool(string name) => name is
        "workspace_list_files" or "workspace_read_file" or "workspace_search" or
        "fs_regex_search" or "fs_tree" or "plan_list" or "project_detect" or
        "fs_glob" or "fs_read_many" or "code_outline" or "code_find_symbol" or "git_inspect" or "view_image" or
        "web_search" or "web_fetch" or "todo_write" or "skill_load" or
        "computer_list_windows" or "computer_observe_controls" or "computer_screenshot" or
        "server_logs" or "server_list" or "app_list" or "system_info"
        // Lecturas del navegador Playwright: no cambian la página.
        || name.StartsWith("mcp__", StringComparison.Ordinal) && Regex.IsMatch(name,
            "__browser_(?:snapshot|console_messages|network_requests|take_screenshot|tab_list)$", RegexOptions.IgnoreCase);

    private static bool IsFileCreationRequest(string objective, IEnumerable<ConversationMessage> messages)
    {
        const string intent = @"(?<![\p{L}\p{N}_])(?:crea|crear|cree|crees|creame|cr[eé]ame|escribe|escribir|guarda|guardar|genera|generar|implementa|implementar|desarrolla|desarrollar|construye|construir|haz|hacer|create|write|save|generate|implement|build)(?![\p{L}\p{N}_])";
        var request = new Regex(intent, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return request.IsMatch(objective) || messages.Any(message => message.Role == "user"
            && !message.IsInternal && request.IsMatch(message.Content));
    }

    private static bool IsNewProjectRequest(string objective, IEnumerable<ConversationMessage> messages)
    {
        const string intent = @"(?<![\p{L}\p{N}_])(?:crea(?:r|me)?|construye|construir|genera(?:r)?|inicia(?:r)?|build|create|scaffold)(?![\p{L}\p{N}_]).{0,48}(?:proyecto|aplicaci[oó]n|app|sitio(?:\s+web)?|dashboard|portal)(?![\p{L}\p{N}_])";
        var request = new Regex(intent, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
        return request.IsMatch(objective) || messages.Any(message => message.Role == "user"
            && !message.IsInternal && request.IsMatch(message.Content));
    }

    private static bool HasValidToolArguments(string arguments)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(arguments);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object;
        }
        catch (System.Text.Json.JsonException) { return false; }
    }

    /// <summary>Lo último de la conversación, precedido siempre por lo que pidió el usuario si ya no cabe en ella.</summary>
    internal static IReadOnlyList<ConversationMessage> RecentHistory(TaskConversation task, int maxChars = 96_000, int perMessage = 16_000)
    {
        ConversationMessage[] all;
        lock (task.Messages) all = task.Messages.ToArray();
        var recent = RecentMessages(task, maxChars, perMessage, out var sent);
        var outside = TaskBrief.Size(all.Where(m => !sent.Contains(m)));
        if (outside > 0)
        {
            var reserve = Math.Min(outside, maxChars * 2 / 5);
            recent = RecentMessages(task, maxChars - reserve, perMessage, out sent);
        }
        var pinned = TaskBrief.Pinned(all, sent, maxChars * 2 / 5);
        return pinned.Length == 0 ? recent : recent.Prepend(new ConversationMessage { Role = "user", Content = pinned }).ToArray();
    }

    private static ConversationMessage[] RecentMessages(TaskConversation task, int maxChars, int perMessage, out HashSet<ConversationMessage> sent)
    {
        // Los mensajes ya cubiertos por el resumen de compactación no se reenvían.
        var messages = task.Messages.Skip(Math.Min(task.SummarizedCount, task.Messages.Count)).ToArray();
        var units = new List<IReadOnlyList<ConversationMessage>>();
        for (var i = 0; i < messages.Length; i++)
        {
            var message = messages[i];
            if (message.ToolCalls is { Count: > 0 } calls)
            {
                var j = i + 1;
                var replies = new List<ConversationMessage>();
                while (j < messages.Length && messages[j].Role == "tool") replies.Add(messages[j++]);
                if (replies.Count == calls.Count && calls.All(call => replies.Count(reply => reply.ToolCallId == call.Id) == 1))
                {
                    replies.Insert(0, WithClippedArguments(message, perMessage));
                    units.Add(replies);
                }
                i = j - 1;
            }
            else if (message.Role is "user" or "assistant") units.Add([message]);
        }

        // Si no cabe todo, el principio avanza a saltos y no un mensaje en cada ronda: mientras no se mueve, el servidor
        // reutiliza lo que ya leyó. El último paso se conserva siempre, aunque él solo pase del límite.
        int Size(IReadOnlyList<ConversationMessage> unit) => unit.Sum(message => 40 + Math.Min(perMessage, message.Content.Length)
            + (message.ToolCalls?.Sum(call => call.Function.Arguments.Length) ?? 0));
        var excess = units.Sum(Size) - maxChars;
        var first = 0;
        if (excess > 0)
        {
            var step = Math.Max(1, maxChars / 4);
            var drop = (excess + step - 1) / step * step;
            for (var dropped = 0; first < units.Count - 1 && dropped < drop; first++) dropped += Size(units[first]);
        }
        var retained = units.Skip(first).ToList();
        if (retained.Count > 0 && retained[0][0].Role != "user")
        {
            var lastUser = messages.LastOrDefault(message => message.Role == "user");
            if (lastUser is not null && !retained.Any(group => group.Contains(lastUser)))
                retained.Insert(0, [lastUser]);
        }
        // WithClippedArguments crea copias: para saber qué se envía cuentan los mensajes de usuario y los resultados, que no se copian aquí.
        sent = retained.SelectMany(group => group).ToHashSet();
        var summary = string.IsNullOrWhiteSpace(task.Summary) ? [] : new[]
        {
            new ConversationMessage { Role = "user", Content = "Resumen del trabajo previo en este hilo (contexto compactado; los mensajes originales ya no se envían):\n" + task.Summary }
        };
        return summary.Concat(retained.SelectMany(group => group.Select(message => message.Content.Length <= perMessage
            ? message
            : new ConversationMessage { Role = message.Role, Content = Limit(message.Content, perMessage), Images = message.Images,
                ToolCalls = message.ToolCalls, ToolCallId = message.ToolCallId, ToolName = message.ToolName }))).ToArray();
    }

    private static string Limit(string value, int length) => value.Length <= length ? value : value[..length] + "\n… recortado …";

    /// <summary>
    /// Shortens oversized tool-call arguments in the replayed history (e.g. a whole file sent to workspace_write_file)
    /// while keeping them valid JSON, since chat templates may parse the arguments.
    /// </summary>
    private static ConversationMessage WithClippedArguments(ConversationMessage message, int perMessage)
    {
        var budget = Math.Max(600, perMessage / 2);
        if (message.ToolCalls is not { Count: > 0 } calls || calls.Sum(call => call.Function.Arguments.Length) <= budget)
            return message;
        var perCall = Math.Max(300, budget / calls.Count);
        return new ConversationMessage
        {
            Role = message.Role, Content = message.Content, ToolCallId = message.ToolCallId, ToolName = message.ToolName,
            IsInternal = message.IsInternal, CreatedAt = message.CreatedAt,
            ToolCalls = calls.Select(call => new ChatToolCall
            {
                Id = call.Id, Type = call.Type, ExtraContent = call.ExtraContent,
                Function = new ChatToolFunction { Name = call.Function.Name, Arguments = ClipArguments(call.Function.Arguments, perCall) }
            }).ToList()
        };
    }

    internal static string ClipArguments(string arguments, int maxChars)
    {
        if (arguments.Length <= maxChars) return arguments;
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(arguments) is System.Text.Json.Nodes.JsonObject obj)
            {
                var keep = Math.Max(120, maxChars / Math.Max(1, obj.Count) / 2);
                foreach (var (key, value) in obj.ToList())
                    if (value is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var text) && text.Length > keep)
                        obj[key] = text[..keep] + $"… [{text.Length - keep:N0} caracteres omitidos del historial; la herramienta recibió el valor completo. No copies este resumen en un archivo]";
                var clipped = obj.ToJsonString();
                if (clipped.Length <= maxChars * 2) return clipped;
            }
        }
        catch (System.Text.Json.JsonException) { }
        return System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["_omitido"] = $"Argumentos de {arguments.Length:N0} caracteres omitidos del historial; la herramienta recibió el valor completo."
        });
    }
}

