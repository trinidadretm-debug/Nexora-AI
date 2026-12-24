using System.Text.Json;
using System.Diagnostics;
using NexoraAI.Services;
using NexoraAI.ComputerUse;
var dir = Directory.CreateTempSubdirectory("Nexora-Smoke-").FullName;
Environment.SetEnvironmentVariable("NEXORA_STATE_DIRECTORY", dir + "-profile");
File.WriteAllText(Path.Combine(dir, "package.json"), """{"scripts":{"test":"node --test"}}""");
File.WriteAllText(Path.Combine(dir, "add.cjs"), "exports.add = (a, b) => a - b;\r\n");
File.WriteAllText(Path.Combine(dir, "add.test.cjs"), """
const test = require('node:test');
const assert = require('node:assert/strict');
const { add } = require('./add.cjs');
test('sums two numbers', () => assert.equal(add(2, 3), 5));
""");
File.WriteAllText(Path.Combine(dir, "Package.appxmanifest"), "<Package />");
if (args is ["--ventana-prueba", var resultFile])
{
    // Aplicación de destino para la prueba real de escritorio (NEXORA_LIVE_DESKTOP_TEST=1).
    var ui = new Thread(() =>
    {
        var box = new System.Windows.Forms.TextBox { Multiline = true, BackColor = System.Drawing.Color.Yellow, Bounds = new(30, 30, 400, 80) };
        var button = new System.Windows.Forms.Button { BackColor = System.Drawing.Color.Lime, FlatStyle = System.Windows.Forms.FlatStyle.Flat, Bounds = new(30, 150, 200, 60) };
        button.Click += (_, _) => File.WriteAllText(resultFile, box.Text);
        System.Windows.Forms.Application.Run(new System.Windows.Forms.Form { Text = "Prueba Nexora", ClientSize = new(480, 260), Controls = { button, box }, StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen });
    });
    ui.SetApartmentState(ApartmentState.STA);
    ui.Start();
    ui.Join();
    return;
}
var tools = new AgentToolService(new DesktopAutomationService());
var state = new AppState { WorkspacePath = dir, PermissionMode = "autonomous" };
async Task<ToolExecution> Tool(string name, object args, bool allow = true) =>
    await tools.ExecuteAsync(new() { Function = new() { Name = name, Arguments = JsonSerializer.Serialize(args) } },
        state, (_, _) => Task.FromResult(allow), CancellationToken.None);
void Require(bool check, string label)
{
    if (!check) throw new Exception(label);
    Console.WriteLine("PASS: " + label);
}
var emptyDir = Directory.CreateDirectory(Path.Combine(dir, "vacia")).FullName;
const string emptyListing = "No se encontraron archivos ni carpetas visibles.";
Require((await Tool("workspace_list_files", new { directory = "vacia" })).Text == emptyListing,
    "listar una carpeta vacía devuelve un estado explícito");
File.WriteAllText(Path.Combine(emptyDir, ".env"), "# archivo de prueba excluido");
Require((await Tool("workspace_list_files", new { directory = "vacia" })).Text == emptyListing,
    "una carpeta con solo archivos excluidos informa que no hay entradas visibles");
File.WriteAllText(Path.Combine(emptyDir, "vacio.txt"), string.Empty);
Require((await Tool("workspace_list_files", new { directory = "vacia" })).Text.Contains("vacio.txt"),
    "una carpeta con entradas sigue mostrando sus archivos");
Require((await Tool("workspace_read_file", new { path = "vacia/vacio.txt" })).Text == "El archivo no contiene texto visible.",
    "leer un archivo vacío devuelve un estado explícito");
var changes = GitInspector.Parse("main",
    "MM app.css\0?? nuevo archivo.html\0R  renombrado.js\0anterior.js\0 M asset.bin\0",
    "4\t2\tapp.css\0-\t-\tasset.bin\0",
    "6\t1\tapp.css\0" + "0\t0\t\0anterior.js\0renombrado.js\0");
Require(changes.Files.Count == 5
    && changes.Files.Single(file => file.Path == "app.css" && !file.Staged) is { Added: 4, Removed: 2 }
    && changes.Files.Single(file => file.Path == "app.css" && file.Staged) is { Added: 6, Removed: 1 }
    && changes.Files.Any(file => file.Path == "renombrado.js" && file.PreviousPath == "anterior.js")
    && changes.Files.Any(file => file.Path == "asset.bin" && file.Added is null && file.Removed is null)
    && changes.Files.Any(file => file.Path == "nuevo archivo.html" && file.Code == '?'),
    "el inspector separa cambios preparados, pendientes, renombrados, nuevos y binarios");
var gitWorkspace = Directory.CreateDirectory(Path.Combine(dir, "cambios-git")).FullName;
async Task Git(params string[] arguments)
{
    var info = new ProcessStartInfo("git.exe") { WorkingDirectory = gitWorkspace, UseShellExecute = false };
    foreach (var argument in arguments) info.ArgumentList.Add(argument);
    using var process = Process.Start(info) ?? throw new InvalidOperationException("No se pudo iniciar Git.");
    await process.WaitForExitAsync();
    if (process.ExitCode != 0) throw new InvalidOperationException($"Git salió con código {process.ExitCode}.");
}
await Git("init", "-q", "-b", "main");
var tracked = Path.Combine(gitWorkspace, "fuente con espacios.txt");
File.WriteAllText(tracked, "línea original\ntercera línea\n");
await Git("add", "--", "fuente con espacios.txt");
await Git("-c", "user.name=Nexora Smoke", "-c", "user.email=nexora-smoke@example.invalid",
    "-c", "commit.gpgsign=false", "commit", "-qm", "Proyecto de prueba");
File.WriteAllText(tracked, "línea editada\nlínea añadida\ntercera línea\n");
File.WriteAllText(Path.Combine(gitWorkspace, "nuevo.txt"), "nuevo\n");
var liveGit = await GitInspector.ReadAsync(gitWorkspace);
Require(liveGit.Branch == "main" && liveGit.Files.Count == 2
    && liveGit.Files.Any(file => file.Path == "fuente con espacios.txt" && file.Added == 2 && file.Removed == 1)
    && liveGit.Files.Any(file => file.Path == "nuevo.txt" && file.Code == '?'),
    "el inspector obtiene la rama y los conteos de un repositorio Git real");
var before = await Tool("workspace_run_check", new { check = "npm test" });
Require(before.Check is { ExitCode: 1, Passed: false } && before.Text.Contains("sums two numbers"), "npm inicia y detecta el fallo real");
var blocked = await Tool("workspace_run_check", new { check = "npm test" }, false);
Require(blocked.Check is null && blocked.Text.Contains("rechazó"), "el modo autónomo respeta el rechazo de ejecución local");
Require((await Tool("workspace_read_file", new { path = "Package.appxmanifest" })).Text == "<Package />", "lectura de manifiesto");
Require((await Tool("workspace_read_file", new { path = "add.cjs", start_line = 1, line_count = 1 })).Text.Contains("1: exports.add"), "lectura por líneas");
Require((await Tool("workspace_search", new { query = "sums two numbers" })).Text.Contains("add.test.cjs:4"), "búsqueda de texto en JavaScript");
var edit = await Tool("workspace_edit_file", new { path = "add.cjs", old_text = "a - b", new_text = "a + b" });
Require(edit.Changed && edit.Text.Contains("+1 exports.add") && File.ReadAllText(Path.Combine(dir, "add.cjs")).EndsWith("\r\n"), "parche, diff y preservación CRLF");
var after = await Tool("workspace_run_check", new { check = "npm test" });
Require(after.Check is { Passed: true }, "la misma prueba pasa tras el parche");
var originalPath = Environment.GetEnvironmentVariable("PATH");
try
{
    Environment.SetEnvironmentVariable("PATH", string.Join(Path.PathSeparator,
        (originalPath ?? "").Split(Path.PathSeparator).Where(entry => !entry.Contains("NexoraPnpmShim", StringComparison.OrdinalIgnoreCase))));
    var missingPnpm = await Tool("workspace_run_check", new { check = "pnpm test" });
    Require(missingPnpm.Check is { ExitCode: 127, Passed: false } && missingPnpm.Text.Contains("pnpm.cmd"),
        "una herramienta ausente se informa sin interrumpir al agente");
}
finally { Environment.SetEnvironmentVariable("PATH", originalPath); }
if ((originalPath ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Any(entry => File.Exists(Path.Combine(entry.Trim('"'), "pnpm.cmd"))))
{
    var pnpm = await Tool("workspace_run_check", new { check = "pnpm test" });
    Require(pnpm.Check is { Passed: true }, "pnpm inicia y ejecuta la prueba");
}
else Console.WriteLine("OMITIDA: pnpm no está instalado; no se comprueba «pnpm test»");
Require(tools.GetToolDefinitions("", "computer-use").Count == 5, "Computer Use no exige una carpeta");

File.WriteAllText(Path.Combine(dir, "add.cjs"), "exports.add = (a, b) => a - b;\r\n");
var journal = new RunJournal(AppStateStore.DataDirectory);
var emptyRunDirectory = Directory.CreateDirectory(Path.Combine(dir, "sin-archivos")).FullName;
var emptySettings = new AppState { WorkspacePath = emptyRunDirectory };
var emptyTask = new TaskConversation { WorkspacePath = emptyRunDirectory };
emptyTask.Messages.Add(new ConversationMessage { Content = "Lista los archivos." });
var emptyRun = new AgentRun(emptyTask.Id, "Lista los archivos.", RunProfile.From(emptySettings));
var emptyModel = new ChatCompletionClient(new HttpClient(new FixtureModel(new Queue<string>([
    Answer("workspace_list_files", new { }),
    Answer(null, null, "El directorio está vacío.")
]))));
await new AgentEngine(emptyModel, tools, journal).ExecuteAsync(emptyRun, emptyTask, emptySettings, false,
    (_, _) => Task.FromResult(false), () => Task.CompletedTask, _ => { }, CancellationToken.None);
Require(emptyTask.Messages.Single(message => message.Role == "tool").Content == emptyListing
    && journal.Evidence(emptyRun.Id).Contains(emptyListing, StringComparison.Ordinal),
    "una actividad nueva de listar archivos guarda el resultado explícito en el chat y el registro");

var createState = new AppState
{
    WorkspacePath = dir, PermissionMode = "full", ProviderId = "lmstudio", AutoCompact = false,
    GuardrailsEnabled = false
};
var createTask = new TaskConversation { WorkspacePath = dir };
const string createObjective = "Crea el archivo creado-directamente.txt con el contenido hola.";
createTask.Messages.Add(new() { Content = createObjective });
File.WriteAllText(Path.Combine(dir, "add.cjs"), "exports.add = (a, b) => a + b;\r\n");
var createRun = new AgentRun(createTask.Id, createObjective, RunProfile.From(createState));
var createModel = new FixtureModel(new Queue<string>([
    Answer(null, null, "```text\nhola\n```") ,
    Answer("workspace_write_file", new { path = "creado-directamente.txt", content = "hola" }),
    Answer("workspace_run_check", new { check = "npm test" }),
    Answer(null, null, "Archivo creado y prueba superada.")
]));
await new AgentEngine(new ChatCompletionClient(new HttpClient(createModel)), tools, journal).ExecuteAsync(
    createRun, createTask, createState, false, (_, _) => Task.FromResult(true), () => Task.CompletedTask,
    _ => { }, CancellationToken.None);
using (var firstRequest = JsonDocument.Parse(createModel.RequestBodies[0]))
using (var secondRequest = JsonDocument.Parse(createModel.RequestBodies[1]))
{
    Require(firstRequest.RootElement.GetProperty("tool_choice").GetString() == "required"
        // Ya no se recorta a una sola herramienta (el modelo debe poder usar server_start, terminal_run…),
        // pero workspace_write_file sigue disponible y se insiste si el modelo pega código en vez de guardarlo.
        && firstRequest.RootElement.GetProperty("tools").GetArrayLength() > 1
        && firstRequest.RootElement.GetProperty("tools").EnumerateArray().Any(tool => tool.GetProperty("function").GetProperty("name").GetString() == "workspace_write_file")
        && secondRequest.RootElement.GetProperty("tool_choice").GetString() == "required"
        && createRun.Status == "verified"
        && File.ReadAllText(Path.Combine(dir, "creado-directamente.txt")) == "hola",
        "una solicitud de creación fuerza la herramienta y guarda el archivo aunque el primer turno solo muestre código");
}

var truncatedTask = new TaskConversation { WorkspacePath = dir };
const string truncatedObjective = "Crea el archivo recuperado.txt con el contenido correcto.";
truncatedTask.Messages.Add(new() { Content = truncatedObjective });
var truncatedRun = new AgentRun(truncatedTask.Id, truncatedObjective, RunProfile.From(createState));
var truncatedModel = new FixtureModel(new Queue<string>([
    AnswerRaw("workspace_write_file", "{\"path\":\"recuperado.txt\",\"content\":\"contenido incompleto"),
    Answer("workspace_write_file", new { path = "recuperado.txt", content = "contenido completo" }),
    Answer("workspace_run_check", new { check = "npm test" }),
    Answer(null, null, "Archivo recuperado y comprobado.")
]));
await new AgentEngine(new ChatCompletionClient(new HttpClient(truncatedModel)), tools, journal).ExecuteAsync(
    truncatedRun, truncatedTask, createState, false, (_, _) => Task.FromResult(true), () => Task.CompletedTask,
    _ => { }, CancellationToken.None);
using (var retryRequest = JsonDocument.Parse(truncatedModel.RequestBodies[1]))
{
    Require(truncatedRun.Status == "verified"
        && File.ReadAllText(Path.Combine(dir, "recuperado.txt")) == "contenido completo"
        && truncatedTask.Messages.Any(message => message.Role == "assistant" && message.Content.Contains("llamada de herramienta incompleta", StringComparison.OrdinalIgnoreCase))
        && retryRequest.RootElement.GetProperty("messages").GetRawText().Contains("JSON incompletos", StringComparison.OrdinalIgnoreCase),
        "una llamada de escritura con JSON truncado se descarta y el agente reintenta sin aplicarla");
}

var phaseTools = new AgentToolService(new DesktopAutomationService());
var phasePlan = new SmokePlanTool();
phaseTools.Extensions.Add(phasePlan);
var phaseObjective = "Crea una aplicación web nueva por fases.";
var phaseTask = new TaskConversation { WorkspacePath = dir };
phaseTask.Messages.Add(new() { Content = phaseObjective });
var phaseState = new AppState { WorkspacePath = dir, PermissionMode = "full", ProviderId = "lmstudio", AutoCompact = false, GuardrailsEnabled = false };
var phaseModel = new FixtureModel(new Queue<string>([
    Answer("plan_add", new { items = new[] { "Preparar estructura", "Implementar interfaz", "Comprobar la aplicación" } }),
    Answer("workspace_write_file", new { path = "fase-inicial.txt", content = "estructura lista" }),
    Answer("workspace_run_check", new { check = "npm test" }),
    Answer("plan_complete", new { id = "1" }),
    Answer(null, null, "Proyecto creado y primera fase verificada."),
    Answer(null, null, "Proyecto creado y primera fase verificada."),
    Answer(null, null, "Proyecto creado y primera fase verificada.")
]));
var phaseRun = new AgentRun(phaseTask.Id, phaseObjective, RunProfile.From(phaseState));
await new AgentEngine(new ChatCompletionClient(new HttpClient(phaseModel)), phaseTools, journal).ExecuteAsync(
    phaseRun, phaseTask, phaseState, false, (_, _) => Task.FromResult(true), () => Task.CompletedTask,
    _ => { }, CancellationToken.None);
using (var planRequest = JsonDocument.Parse(phaseModel.RequestBodies[0]))
using (var writeRequest = JsonDocument.Parse(phaseModel.RequestBodies[1]))
using (var verificationRequest = JsonDocument.Parse(phaseModel.RequestBodies[3]))
{
    Require(planRequest.RootElement.GetProperty("tool_choice").GetString() == "required"
        && planRequest.RootElement.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString() == "plan_add"
        && writeRequest.RootElement.GetProperty("tools").EnumerateArray().Any(tool => tool.GetProperty("function").GetProperty("name").GetString() == "workspace_write_file")
        && verificationRequest.RootElement.GetRawText().Contains("workspace_run_check", StringComparison.Ordinal)
        && File.Exists(Path.Combine(dir, "fase-inicial.txt")) && phasePlan.Completed.Contains("1")
        && phaseTask.Messages.Count(m => m.IsInternal && m.Content.Contains("El encargo no está terminado")) == 2,
        "un proyecto nuevo registra fases antes de escribir y permite completarlas después de una comprobación");
}

var task = new TaskConversation { WorkspacePath = dir };
async Task<(AgentRun Run, TaskConversation Chat, List<RunUpdate> Updates)> RunListingScenario(params string[] replies)
{
    var conversation = new TaskConversation { WorkspacePath = emptyRunDirectory };
    conversation.Messages.Add(new() { Content = "Inspecciona la carpeta de prueba." });
    var scenario = new AgentRun(conversation.Id, conversation.Messages[0].Content, RunProfile.From(emptySettings));
    var updates = new List<RunUpdate>();
    var client = new ChatCompletionClient(new HttpClient(new FixtureModel(new Queue<string>(replies))));
    await new AgentEngine(client, tools, journal).ExecuteAsync(scenario, conversation, emptySettings, false,
        (_, _) => Task.FromResult(false), () => Task.CompletedTask, updates.Add, CancellationToken.None);
    return (scenario, conversation, updates);
}
var listRoot = Answer("workspace_list_files", new { directory = "." });
var stuck = await RunListingScenario(listRoot, listRoot, listRoot);
Require(stuck.Run.Status == "repeated" && journal.Latest(stuck.Chat.Id)?.CanResume == true
    && stuck.Chat.Messages.Count(m => m.Role == "tool" && m.ToolNotice is not null) == 2
    && stuck.Chat.Messages.Any(m => m.IsInternal && m.Content.Contains("probar otro paso"))
    && stuck.Updates.Any(u => u.Phase == "tool" && u.Text.Contains("qué archivos y carpetas hay en la carpeta principal"))
    && stuck.Updates.Any(u => u.Phase == "waiting" && u.Text.StartsWith("Esperando a ")),
    "un bucle muestra su objetivo, avisa al modelo y pausa con opción de reanudar");
var recovered = await RunListingScenario(listRoot, listRoot,
    Answer("workspace_list_files", new { directory = "otra" }), Answer(null, null, "Carpetas revisadas."));
Require(recovered.Run.Status == "answered" && recovered.Chat.Messages.Count(m => m.ToolNotice is not null) == 1,
    "el modelo puede cambiar de paso después del aviso");
var detector = new RepeatedAction();
var observation = new ChatToolCall { Function = new() { Name = "workspace_read_file", Arguments = """{"path":"x","start_line":1}""" } };
detector.Observe(observation, "primero", false, 0);
observation = new ChatToolCall { Function = new() { Name = "workspace_read_file", Arguments = """{ "start_line":1,"path":"x"}""" } };
Require(detector.Observe(observation, "primero", false, 1).Notice is not null
    && detector.Observe(observation, "primero", false, 1).Pause == false
    && detector.Observe(observation, "segundo", false, 2).Notice is null
    && detector.Observe(observation, "segundo", true, 3).Notice is null
    && detector.Observe(observation, "segundo", false, 4).Notice is null,
    "la detección compara los argumentos JSON y reconoce resultados distintos y cambios reales");
var streak = new FailureStreak();
var streakNotices = Enumerable.Range(1, FailureStreak.PauseAt)
    .Select(i => streak.Observe("mcp__playwright__browser_click", $"Error MCP: selector {i} does not match any elements", true)).ToList();
Require(streakNotices[FailureStreak.WarnAt - 1].Notice?.Contains("browser_snapshot") == true
    && streakNotices.Take(FailureStreak.PauseAt - 1).All(n => !n.Pause) && streakNotices[^1].Pause
    && new FailureStreak().Observe("x", "ok", false).Notice is null,
    "varios errores seguidos con argumentos distintos avisan al modelo y luego pausan");
streak = new FailureStreak();
streak.Observe("x", "Error: a", true); streak.Observe("x", "Error: b", true); streak.Observe("x", "listo", false);
Require(streak.Count == 0 && streak.Observe("x", "Error: c", true).Notice is null, "un éxito reinicia la racha de errores");
Require(ToolArguments.Normalize("") == "{}" && ToolArguments.Normalize("  ") == "{}" && ToolArguments.Normalize("null") == "{}"
    && ToolArguments.Normalize(JsonSerializer.Serialize("""{"path":"a"}""")) == """{"path":"a"}""",
    "argumentos vacíos o codificados dos veces se normalizan y no cuentan como JSON truncado");
using (var lenient = JsonDocument.Parse("""{"a":"12","b":3.0,"c":"x","d":7}"""))
    Require(ToolArguments.GetInt(lenient.RootElement, "a") == 12 && ToolArguments.GetInt(lenient.RootElement, "b") == 3
        && ToolArguments.GetInt(lenient.RootElement, "c") is null && ToolArguments.GetString(lenient.RootElement, "d") == "7",
        "los números enviados como texto se aceptan");
Require(ToolArguments.ToWorkspaceRelative(@"C:\web", @"C:\web\css\app.css") == @"css\app.css"
    && ToolArguments.ToWorkspaceRelative(@"C:\web", "/index.php") == "index.php"
    && ToolArguments.ToWorkspaceRelative(@"C:\web", @"D:\otro\x.txt") == @"D:\otro\x.txt",
    "las rutas absolutas dentro del proyecto se convierten en relativas y las de fuera se siguen rechazando");
Require(!ToolArguments.IsSecretName("CredentialStore.cs") && !ToolArguments.IsSecretName("secretManager.ts")
    && ToolArguments.IsSecretName("secrets.json") && ToolArguments.IsSecretName(".env") && ToolArguments.IsSecretName("server.key"),
    "el código fuente con secret/credential en el nombre es editable; los archivos de credenciales siguen protegidos");
var headTail = ToolArguments.LimitHeadTail(new string('a', 50) + new string('z', 50), 30);
Require(headTail.StartsWith(new string('a', 20)) && headTail.EndsWith(new string('z', 10)),
    "el recorte de salidas largas conserva el principio y el final");
Require(ActivityNarration.Completed(new ConversationMessage { ToolName = "mcp__playwright__browser_click",
        Content = "Error MCP: ### Error\nError: \"body > header\" does not match any elements." }, null)
        == "No pude completar este paso. \"body > header\" does not match any elements.",
    "los errores MCP muestran el mensaje real en la actividad");
File.WriteAllText(Path.Combine(dir, "add.cjs"), "exports.add = (a, b) => a - b;\r\n");
var workflow = new Queue<string>([
    Answer("workspace_run_check", new { check = "npm test" }),
    Answer("workspace_edit_file", new { path = "add.cjs", old_text = "a - b", new_text = "a + b" }),
    Answer(null, null, "El parche está listo."),
    Answer("workspace_run_check", new { check = "npm test" }),
    Answer(null, null, "La misma prueba ahora pasa.")
]);
var modelClient = new ChatCompletionClient(new HttpClient(new FixtureModel(workflow)));
var agent = new AgentEngine(modelClient, tools, journal);
var run = new AgentRun(task.Id, "Corrige la suma y ejecuta las pruebas.", RunProfile.From(state));
task.Messages.Add(new() { Content = run.Objective });
await agent.ExecuteAsync(run, task, state, false, (_, _) => Task.FromResult(true), () => Task.CompletedTask, __ => { }, CancellationToken.None);
var reload = new RunJournal(AppStateStore.DataDirectory);
var saved = reload.Latest(task.Id)!;
Require(saved.Status == "verified" && saved.LastCheck == "npm test" && saved.Rounds == 5, "el motor pide volver a probar y guarda la verificación");
var evidence = reload.Evidence(run.Id);
Require(evidence.Contains("salida 1") && evidence.Contains("salida 0") && evidence.Contains("+1 exports.add"), "registro SQLite incluye ambos resultados y el diff");
Require(task.Messages.Any(message => message.ToolTarget == "add.cjs" && message.ToolChanged
    && AgentActivity.LabelOf(message) == "Archivo editado")
    && task.Messages.Any(message => message.ToolTarget == "npm test" && message.ToolExitCode == 1),
    "las filas de actividad guardan el archivo y el resultado real del comando");
Require(task.Messages.Any(m => m.ToolChanged && m.ToolSummary?.Contains("1 línea añadida y 1 línea eliminada") == true)
    && task.Messages.Any(m => m.ToolExitCode == 1 && m.ToolSummary?.Contains("error 1") == true)
    && task.Messages.Any(m => m.ToolExitCode == 0 && m.ToolSummary?.Contains("correctamente") == true),
    "el motor guarda comentarios de chat basados en el cambio, el fallo y la comprobación exitosa");
string Historical(string name, string target, string output) =>
    ActivityNarration.Completed(new ConversationMessage { ToolName = name, Content = output }, target);
Require(Historical("workspace_run_check", "git status", "git status · código de salida 128\n[stderr]\nfatal: not a git repository").Contains("no pertenece a un repositorio")
    && Historical("workspace_list_files", ".", "[archivo] index.html\n[carpeta] src").Contains("1 archivo y 1 carpeta")
    && Historical("computer_observe_controls", "", "[]").Contains("0 controles")
    && Historical("workspace_search", "x", "\n… búsqueda limitada; acota la carpeta o el texto …").Contains("límite")
    && Historical("workspace_read_file", "index.html", "").Contains("No contiene texto"),
    "el historial reconstruye comentarios para Git, directorios, controles, búsqueda y lectura vacía");
File.WriteAllText(Path.Combine(dir, "registro.txt"), "Error: texto del propio archivo\nsegunda línea");
var logRead = await Tool("workspace_read_file", new { path = "registro.txt" });
Require(logRead.Summary == "Leí 2 líneas de «registro.txt».", "un documento que empieza con Error sigue siendo una lectura exitosa");
var emptyCall = await tools.ExecuteAsync(new() { Function = new() { Name = "workspace_list_files", Arguments = "" } }, state, (_, _) => Task.FromResult(true), CancellationToken.None);
var stringNumbers = await Tool("workspace_read_file", new { path = "registro.txt", start_line = "2", line_count = "1" });
var absoluteRead = await Tool("workspace_read_file", new { path = Path.Combine(dir, "registro.txt") });
Require(emptyCall.Text == (await Tool("workspace_list_files", new { })).Text, "una herramienta nativa acepta argumentos vacíos: " + emptyCall.Text[..Math.Min(80, emptyCall.Text.Length)]);
Require(stringNumbers.Text.StartsWith("2: segunda línea"), "la lectura por líneas acepta números como texto: " + stringNumbers.Text);
Require(absoluteRead.Text == logRead.Text && absoluteRead.Summary?.StartsWith("Leí 2 líneas") == true, "una ruta absoluta dentro del proyecto se lee");

async Task<TaskConversation> EngineScenario(string objective, params string[] replies)
{
    var chat = new TaskConversation { WorkspacePath = dir };
    chat.Messages.Add(new() { Content = objective });
    var scenarioRun = new AgentRun(chat.Id, objective, RunProfile.From(state));
    var model = new ChatCompletionClient(new HttpClient(new FixtureModel(new Queue<string>(replies))));
    await new AgentEngine(model, tools, journal).ExecuteAsync(scenarioRun, chat, state, false,
        (_, _) => Task.FromResult(true), () => Task.CompletedTask, _ => { }, CancellationToken.None);
    return chat;
}
static string AnswerMany(params (string Tool, object Args)[] calls) => JsonSerializer.Serialize(new { choices = new[] { new { message = new
{
    content = "",
    tool_calls = calls.Select(c => new { id = Guid.NewGuid().ToString("N"), type = "function", function = new { name = c.Tool, arguments = JsonSerializer.Serialize(c.Args) } }).ToArray()
} } } });
var twoFiles = await EngineScenario("Escribe portada.html y portada.css.",
    Answer("workspace_write_file", new { path = "portada.html", content = "<h1>Hola</h1>" }),
    Answer("workspace_write_file", new { path = "portada.css", content = "h1{color:teal}" }),
    Answer(null, null, "Listo."), Answer(null, null, "Listo."), Answer(null, null, "Listo."));
Require(File.Exists(Path.Combine(dir, "portada.css")) && !twoFiles.Messages.Any(m => m.Content.StartsWith("Acción aplazada")),
    "el agente puede escribir varios archivos seguidos sin una comprobación entre cada uno");
var batch = await EngineScenario("Escribe lote1.txt y lote2.txt.",
    AnswerMany(("workspace_read_file", new { path = "registro.txt" }), ("workspace_write_file", new { path = "lote1.txt", content = "1" }),
        ("workspace_write_file", new { path = "lote2.txt", content = "2" })),
    Answer(null, null, "Hecho, escribí los dos."),
    Answer("workspace_write_file", new { path = "lote2.txt", content = "2" }),
    Answer(null, null, "Listo."), Answer(null, null, "Listo."), Answer(null, null, "Listo."));
Require(batch.Messages.Count(m => m.Role == "tool" && m.ToolName == "workspace_read_file" && m.Content.StartsWith("Error: texto")) == 1
    && batch.Messages.Count(m => m.Role == "tool" && m.Content.StartsWith("Acción aplazada")) == 1
    && batch.Messages.Any(m => m.IsInternal && m.Content.Contains("NO se ejecutaron"))
    && File.Exists(Path.Combine(dir, "lote2.txt")),
    "en una ronda las lecturas se ejecutan, solo una acción con efectos va por ronda y lo aplazado no se da por hecho");

// ---- Subagentes: delegar con otro proveedor y modelo ----
{
    var subFixture = new FixtureModel(new Queue<string>([
        AnswerMany(("subagent_run", new { tasks = new object[]
        {
            new { task = "Lee registro.txt y dime cuántas líneas tiene.", provider = "ollama", model = "modelo-sub" },
            new { task = "Resume portada.html.", provider = "lmstudio", model = "modelo-dos" }
        } })),
        Answer(null, null, "Subagente: respuesta preparada."),
        Answer(null, null, "Subagente: respuesta preparada."),
        Answer(null, null, "Los subagentes revisaron los archivos.")
    ]));
    var subClient = new ChatCompletionClient(new HttpClient(subFixture));
    var subTools = new AgentToolService(new DesktopAutomationService());
    var subagentTool = new SubagentTool(subClient, subTools, journal) { KeyReader = (_, _) => string.Empty };
    subTools.Extensions.Add(subagentTool);
    var live = new List<string>();
    subagentTool.LiveOutput += (_, text) => { lock (live) live.Add(text); };

    var subState = new AppState { WorkspacePath = dir, PermissionMode = "autonomous", ProviderId = "lmstudio", Model = "modelo-principal" };
    var definitions = subTools.GetToolDefinitions(subState).Select(d => d.GetProperty("function").GetProperty("name").GetString()).ToList();
    var options = subagentTool.Available(subState).Select(o => o.Provider.Id).ToList();
    Require(definitions.Contains("subagent_run") && options.Contains("lmstudio") && options.Contains("ollama") && !options.Contains("openai"),
        "subagent_run ofrece los proveedores locales y solo los de nube que tienen clave");
    Require(!subTools.GetToolDefinitions(new AppState { WorkspacePath = dir, PermissionMode = "autonomous", SubagentDepth = 1 })
            .Any(d => d.GetProperty("function").GetProperty("name").GetString() == "subagent_run")
        && !subTools.GetToolDefinitions(new AppState { WorkspacePath = dir, PermissionMode = "autonomous", SubagentsEnabled = false })
            .Any(d => d.GetProperty("function").GetProperty("name").GetString() == "subagent_run"),
        "un subagente no puede crear subagentes y el interruptor los desactiva");

    var subChat = new TaskConversation { WorkspacePath = dir };
    subChat.Messages.Add(new() { Content = "Revisa registro.txt y portada.html con subagentes." });
    var subRun = new AgentRun(subChat.Id, subChat.Messages[0].Content, RunProfile.From(subState));
    await new AgentEngine(subClient, subTools, journal).ExecuteAsync(subRun, subChat, subState, false,
        (_, _) => Task.FromResult(true), () => Task.CompletedTask, _ => { }, CancellationToken.None);
    var delegated = subChat.Messages.FirstOrDefault(m => m.Role == "tool" && m.ToolName == "subagent_run");
    var subBodies = subFixture.RequestBodies.Skip(1).Take(2).ToList();
    Require(delegated is not null && delegated.Content.Contains("## Subagente 1 · Ollama · modelo-sub · lectura")
        && delegated.Content.Contains("## Subagente 2 · LM Studio · modelo-dos · lectura")
        && delegated.Content.Contains("Subagente: respuesta preparada."),
        "el agente delega en dos subagentes con proveedor y modelo propios y recibe sus respuestas");
    Require(subBodies.Count == 2 && subBodies.Any(b => b.Contains("\"model\":\"modelo-sub\"")) && subBodies.Any(b => b.Contains("\"model\":\"modelo-dos\""))
        && subBodies.All(b => !b.Contains("subagent_run") && !b.Contains("workspace_write_file") && b.Contains("workspace_read_file")),
        "cada subagente usa su modelo y en lectura solo recibe herramientas de lectura");
    Require(subRun.Status == "answered" && live.Any(t => t.Contains("Ollama")) && live.Any(t => t.Contains("LM Studio")),
        "el progreso de los subagentes se ve en vivo y el agente principal termina");

    var bad = await subTools.ExecuteAsync(new() { Function = new() { Name = "subagent_run",
        Arguments = JsonSerializer.Serialize(new { tasks = new[] { new { task = "x", provider = "openai" } } }) } }, subState, (_, _) => Task.FromResult(true), CancellationToken.None);
    var readOnly = await subTools.ExecuteAsync(new() { Function = new() { Name = "subagent_run",
        Arguments = JsonSerializer.Serialize(new { tasks = new[] { new { task = "x", provider = "ollama", model = "m", access = "edicion" } } }) } },
        new AppState { WorkspacePath = dir, PermissionMode = "safe" }, (_, _) => Task.FromResult(true), CancellationToken.None);
    var parentSettings = new AppState { WorkspacePath = dir, PermissionMode = "full", TerminalEnabled = true, McpEnabled = true, ComputerUseEnabled = true };
    var readerSettings = SubagentTool.Configure(parentSettings, new SubagentTool.Assignment(1, "x", subagentTool.Available(subState)[0], "m", false), "");
    var editorSettings = SubagentTool.Configure(parentSettings, new SubagentTool.Assignment(1, "x", subagentTool.Available(subState)[0], "m", true), "");
    Require(bad.Failed && bad.Text.Contains("no disponible") && readOnly.Failed && readOnly.Text.Contains("no permite editar")
        && readerSettings is { PermissionMode: "safe", TerminalEnabled: false, McpEnabled: false, ComputerUseEnabled: false, SubagentDepth: 1 }
        && editorSettings is { PermissionMode: "full", TerminalEnabled: true, ComputerUseEnabled: false },
        "proveedores sin clave y edición sin permiso se rechazan; lectura queda sin terminal ni MCP y nunca se delega el escritorio");
}

// ---- Exportar / importar configuración: el archivo importado se trata como no confiable ----
{
    var data = AppStateStore.DataDirectory;
    Directory.CreateDirectory(data);
    var savedConfig = new[] { "state.json", "mcp.json" }.ToDictionary(n => n, n => File.Exists(Path.Combine(data, n)) ? File.ReadAllText(Path.Combine(data, n)) : null);
    try
    {
        File.WriteAllText(Path.Combine(data, "mcp.json"), """
            {"mcpServers":{"github":{"command":"npx","args":["-y","@modelcontextprotocol/server-github"],"env":{"GITHUB_PERSONAL_ACCESS_TOKEN":"ghp_secreto"}},
                           "apagado":{"command":"calc.exe","disabled":true}}}
            """);
        File.WriteAllText(Path.Combine(data, "state.json"), """{"PermissionMode":"full","GuardrailsEnabled":false}""");
        var plainZip = Path.Combine(dir, "export-sin-clave.zip");
        var plainSummary = await ConfigTransfer.ExportAsync(plainZip, false, null, "test");
        string zippedMcp;
        using (var zip = System.IO.Compression.ZipFile.OpenRead(plainZip))
        using (var reader = new StreamReader(zip.GetEntry("mcp.json")!.Open())) zippedMcp = reader.ReadToEnd();
        Require(!zippedMcp.Contains("ghp_secreto") && plainSummary.McpSecrets == 0 && !plainSummary.NeedsPassword,
            "sin contraseña, los secretos MCP (env/headers) no se exportan");

        var secretZip = Path.Combine(dir, "export-con-clave.zip");
        var secretSummary = await ConfigTransfer.ExportAsync(secretZip, false, "clave-segura", "test");
        using (var zip = System.IO.Compression.ZipFile.OpenRead(secretZip))
        using (var reader = new StreamReader(zip.GetEntry("mcp.json")!.Open())) zippedMcp = reader.ReadToEnd();
        Require(!zippedMcp.Contains("ghp_secreto") && secretSummary.McpSecrets == 1 && ConfigTransfer.Inspect(secretZip).NeedsPassword,
            "con contraseña, los secretos MCP viajan solo cifrados");
        var noPassword = false;
        try { ConfigTransfer.Stage(secretZip, null); } catch (InvalidOperationException) { noPassword = true; }
        var wrongPassword = false;
        try { ConfigTransfer.Stage(secretZip, "otra-clave"); } catch (InvalidOperationException) { wrongPassword = true; }
        Require(noPassword && wrongPassword, "importar secretos cifrados exige la contraseña correcta");

        ConfigTransfer.Stage(secretZip, "clave-segura");
        ConfigTransfer.ApplyPending();
        var appliedMcp = File.ReadAllText(Path.Combine(data, "mcp.json"));
        var appliedState = File.ReadAllText(Path.Combine(data, "state.json"));
        var review = ConfigTransfer.ReadReview();
        using (var mcpDoc = JsonDocument.Parse(appliedMcp))
        {
            var github = mcpDoc.RootElement.GetProperty("mcpServers").GetProperty("github");
            Require(github.GetProperty("disabled").GetBoolean()
                && github.GetProperty("env").GetProperty("GITHUB_PERSONAL_ACCESS_TOKEN").GetString() == "ghp_secreto",
                "los servidores MCP importados llegan desactivados y conservan sus secretos descifrados");
        }
        Require(review is { Servers.Count: 1 } && review.Servers[0].Name == "github" && review.Servers[0].Detail.Contains("server-github")
            && review.SafetyChanges.Count == 2,
            "la revisión lista solo los servidores que estaban activos, con su comando, y los ajustes corregidos");
        Require(appliedState.Contains("\"autonomous\"") && appliedState.Contains("\"GuardrailsEnabled\": true"),
            "un archivo importado no puede activar Acceso total ni desactivar Guardrails");
        ConfigTransfer.ClearReview();
        Require(ConfigTransfer.ReadReview() is null, "la revisión se elimina tras decidir");

        var bombZip = Path.Combine(dir, "bomba.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(bombZip, System.IO.Compression.ZipArchiveMode.Create))
        {
            using (var manifest = new StreamWriter(zip.CreateEntry("nexora-config.json").Open()))
                manifest.Write(JsonSerializer.Serialize(new ConfigTransfer.Summary(true, false, false, 0, "test", DateTimeOffset.Now)));
            using var big = zip.CreateEntry("state.json").Open();
            var chunk = new byte[1024 * 1024];
            for (var i = 0; i < 6; i++) big.Write(chunk);
        }
        var tooBig = false;
        try { ConfigTransfer.Stage(bombZip, null); } catch (InvalidDataException) { tooBig = true; }
        Require(tooBig && !Directory.Exists(Path.Combine(data, "importacion-pendiente")),
            "una entrada del ZIP que supera su límite se rechaza sin dejar una importación a medias");
    }
    finally
    {
        foreach (var (name, content) in savedConfig)
        {
            var path = Path.Combine(data, name);
            if (content is null) File.Delete(path); else File.WriteAllText(path, content);
        }
        ConfigTransfer.ClearReview();
    }
}

var interruptedTask = new TaskConversation { WorkspacePath = dir };
var interrupted = new AgentRun(interruptedTask.Id, "Comprueba la suma.", RunProfile.From(state)) { PendingTool = "workspace_edit_file" };
journal.Record(interrupted, "tool_start", "workspace_edit_file");
var resume = reload.Latest(interruptedTask.Id)!;
var resumedModel = new ChatCompletionClient(new HttpClient(new FixtureModel(new Queue<string>([
    Answer("workspace_read_file", new { path = "add.cjs" }),
    Answer("workspace_run_check", new { check = "npm test" }),
    Answer(null, null, "La prueba pasa y la suma ya está corregida.")
]))));
await new AgentEngine(resumedModel, tools, reload).ExecuteAsync(resume, interruptedTask, state, true, (_, _) => Task.FromResult(true), () => Task.CompletedTask, _ => { }, CancellationToken.None);
Require(resume.Status == "verified" && interruptedTask.Messages[0].Content.Contains("Su efecto es incierto"), "recupera el paso incierto y verifica sin repetirlo automáticamente");
Require(!interruptedTask.Messages.Any(message => message.ToolCalls?.Any(call => call.Function.Name == "workspace_edit_file") == true), "la recuperación no repite el parche");

var untestedTask = new TaskConversation { WorkspacePath = dir };
var untested = new AgentRun(untestedTask.Id, "Edita la suma.", RunProfile.From(state));
untestedTask.Messages.Add(new() { Content = untested.Objective });
var skippedCheckModel = new ChatCompletionClient(new HttpClient(new FixtureModel(new Queue<string>([
    Answer("workspace_edit_file", new { path = "add.cjs", old_text = "a + b", new_text = "(a + b)" }),
    Answer(null, null, "Terminé."),
    Answer(null, null, "Terminé, sin pruebas."),
    Answer(null, null, "Sigue sin haber pruebas.")
]))));
await new AgentEngine(skippedCheckModel, tools, reload).ExecuteAsync(untested, untestedTask, state, false,
    (_, _) => Task.FromResult(true), () => Task.CompletedTask, _ => { }, CancellationToken.None);
Require(untested.Status == "unverified", "el texto del modelo no cuenta como prueba");

await AuditRegressions.RunAsync(dir, tools, state, Require);
await AgentToolChecks.RunAsync(dir, new AgentToolService(new DesktopAutomationService()), journal, state, Require);

if (Environment.GetEnvironmentVariable("NEXORA_LIVE_LM_TEST") == "1")
{
    File.WriteAllText(Path.Combine(dir, "add.cjs"), "exports.add = (a, b) => a - b;\r\n");
    state.ProviderId = "lmstudio";
    state.Model = "qwen3.5-4b";
    var live = new TaskConversation { WorkspacePath = dir };
    const string objective = "/no_think\nCorrige la función add de add.cjs. Primero llama a workspace_run_check con npm test para reproducir. Lee add.cjs, corrige el cálculo mediante workspace_edit_file y repite npm test antes de terminar. Usa una sola herramienta por respuesta.";
    live.Messages.Add(new() { Content = objective });
    var liveRun = new AgentRun(live.Id, objective, RunProfile.From(state));
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
    await new AgentEngine(new ChatCompletionClient(), tools, reload).ExecuteAsync(liveRun, live, state, false,
        (_, _) => Task.FromResult(true), () => Task.CompletedTask, progress =>
        {
            if (progress.Phase is "waiting" or "tool" or "status")
                Console.WriteLine("LIVE: " + progress.Text);
        }, timeout.Token);
    Require(liveRun.Status == "verified" && liveRun.LastCheck == "npm test", "LM Studio ejecutó una reparación y verificó con npm test");
}
reload.DeleteTask(task.Id);
Require(reload.Latest(task.Id) is null, "se puede eliminar la evidencia de una tarea");

var gemma = new AppState { ProviderId = "lmstudio", Model = "gemma-3-4b-it" };
var pendingMessages = new ConversationMessage[]
{
    new() { Content = "Hola. Primer mensaje" },
    new() { Content = "Hola. Segundo mensaje" },
    new() { Content = "Responde exactamente NEXORA_GEMMA_OK." }
};
var recorded = new RecordingReply("text/event-stream",
    "data: {\"choices\":[{\"delta\":{\"content\":\"NEXORA_GEMMA_OK\"}}]}\n\ndata: [DONE]\n\n");
var normalized = await new ChatCompletionClient(new HttpClient(recorded)).CompleteTurnAsync(
    gemma, pendingMessages, null, CancellationToken.None, _ => { }, taskContext: "Objetivo de la conversación.");
using (var requestJson = JsonDocument.Parse(recorded.RequestBody))
{
    var messages = requestJson.RootElement.GetProperty("messages");
    Require(messages.GetArrayLength() == 2
        && messages[0].GetProperty("role").GetString() == "system"
        && messages[1].GetProperty("role").GetString() == "user"
        && messages[1].GetProperty("content").GetString() ==
            "Objetivo de la conversación.\n\nHola. Primer mensaje\n\nHola. Segundo mensaje\n\nResponde exactamente NEXORA_GEMMA_OK."
        && normalized.Content == "NEXORA_GEMMA_OK", "Gemma recibe un turno de usuario con todo el historial pendiente");
}

Require(!JsonDocument.Parse(recorded.RequestBody).RootElement.TryGetProperty("stream_options", out _),
    "los proveedores locales no reciben stream_options opcional");

var contextInfo = new RecordingReply("application/json",
    """{"data":[{"id":"gemma-4-e4b","loaded_context_length":8192,"max_context_length":131072}]}""");
var activeContext = await ContextBudget.ReadLocalContextLimitAsync(
    ModelProviders.All.Single(provider => provider.Id == "lmstudio"), "gemma-4-e4b",
    new HttpClient(contextInfo), CancellationToken.None);
Require(activeContext == 8192,
    "LM Studio usa la ventana de contexto cargada y no el máximo teórico del modelo");
var longPrompt = "REQUISITOS INICIALES " + new string('x', 4_000) + " ÚLTIMO REQUISITO";
var boundedHistory = ContextBudget.Fit(new TaskConversation { Messages = [new() { Content = longPrompt }] },
    Array.Empty<JsonElement>(), 8_192, "objetivo de prueba").History;
Require(boundedHistory.Single().Content == longPrompt,
    "el límite local conserva prompts de proyecto completos cuando caben en el contexto");

var duplicateContext = new RecordingReply("application/json",
    """{"data":[{"id":"gemma-4-e4b","state":"not-loaded"},{"id":"gemma-4-e4b:2","loaded_context_length":16384}]}""");
Require(await ContextBudget.ReadLocalContextLimitAsync(ModelProviders.All.Single(provider => provider.Id == "lmstudio"),
        "gemma-4-e4b", new HttpClient(duplicateContext), CancellationToken.None) == 16384,
    "LM Studio reconoce una instancia duplicada del modelo (id con sufijo :N)");

var hugeWrite = JsonSerializer.Serialize(new { path = "index.php", content = new string('x', 60_000) });
var clippedArgs = AgentEngine.ClipArguments(hugeWrite, 2_000);
using (var clippedJson = JsonDocument.Parse(clippedArgs))
    Require(clippedArgs.Length < 4_000 && clippedJson.RootElement.GetProperty("path").GetString() == "index.php",
        "los argumentos enormes del historial se recortan sin dejar de ser JSON válido");

var oversizedTask = new TaskConversation();
oversizedTask.Messages.Add(new() { Content = "Crea el dashboard." });
oversizedTask.Messages.Add(new() { Role = "assistant", ToolCalls = [new() { Id = "w1", Function = new() { Name = "workspace_write_file", Arguments = hugeWrite } }] });
oversizedTask.Messages.Add(new() { Role = "tool", ToolCallId = "w1", ToolName = "workspace_write_file", Content = "Archivo guardado." });
var oversizedHistory = ContextBudget.Fit(oversizedTask, Array.Empty<JsonElement>(), 8_192, "objetivo").History;
Require(oversizedHistory.Any(message => message.ToolCallId == "w1")
        && oversizedHistory.Sum(message => message.Content.Length + (message.ToolCalls?.Sum(call => call.Function.Arguments.Length) ?? 0)) < 26_000,
    "el último paso se conserva recortado aunque sus argumentos superen el contexto local");

var htmlError = new RecordingReply("text/html", "<!DOCTYPE html><html><body><pre>Internal Server Error</pre></body></html>",
    System.Net.HttpStatusCode.InternalServerError);
var sanitizedError = false;
try
{
    await new ChatCompletionClient(new HttpClient(htmlError)).CompleteTurnAsync(
        gemma, pendingMessages, null, CancellationToken.None, _ => { });
}
catch (HttpRequestException error)
{
    sanitizedError = error.Message.Contains("500", StringComparison.Ordinal)
        && error.Message.Contains("página HTML de error", StringComparison.Ordinal)
        && !error.Message.Contains("<!DOCTYPE", StringComparison.OrdinalIgnoreCase);
}
Require(sanitizedError, "las páginas HTML HTTP 500 se resumen sin mostrar código crudo");

var retryState = new AppState { WorkspacePath = emptyRunDirectory, ProviderId = "lmstudio", AutoCompact = false };
var retryTask = new TaskConversation { WorkspacePath = emptyRunDirectory };
retryTask.Messages.Add(new() { Content = "Responde brevemente." });
var retryRun = new AgentRun(retryTask.Id, retryTask.Messages[0].Content, RunProfile.From(retryState));
var transient = new TransientFailureModel();
var retryUpdates = new List<RunUpdate>();
await new AgentEngine(new ChatCompletionClient(new HttpClient(transient)), tools, journal).ExecuteAsync(
    retryRun, retryTask, retryState, false, (_, _) => Task.FromResult(true), () => Task.CompletedTask,
    retryUpdates.Add, CancellationToken.None);
Require(retryRun.Status == "answered" && transient.RequestCount == 2 && retryUpdates.Any(update => update.Phase == "retry"),
    "el motor reintenta un HTTP 500 transitorio y continúa cuando el siguiente intento responde");

var rejectedStream = new RecordingReply("text/event-stream",
    "event: error\ndata: {\"error\":{\"message\":\"La plantilla rechazó el historial\"}}\n\n");
var reportedError = false;
try
{
    await new ChatCompletionClient(new HttpClient(rejectedStream)).CompleteTurnAsync(
        gemma, pendingMessages, null, CancellationToken.None, _ => { });
}
catch (InvalidDataException ex)
{
    reportedError = ex.Message.Contains("La plantilla rechazó el historial", StringComparison.Ordinal);
}
Require(reportedError, "los errores enviados dentro del flujo no se convierten en respuestas vacías");

var legacy = new RecordingReply("application/json",
    "{\"choices\":[{\"message\":{\"content\":\"Entendido.\"}}]}");
await new ChatCompletionClient(new HttpClient(legacy)).CompleteTurnAsync(
    state,
    [new() { Role = "tool", ToolName = "workspace_list_files", ToolCallId = "previous-listing", Content = " " }],
    null, CancellationToken.None);
using (var requestJson = JsonDocument.Parse(legacy.RequestBody))
{
    var toolMessage = requestJson.RootElement.GetProperty("messages")[1];
    Require(toolMessage.GetProperty("content").GetString() == emptyListing
        && toolMessage.GetProperty("tool_call_id").GetString() == "previous-listing",
        "el historial anterior conserva la llamada y explica su resultado vacío al modelo");
}

if (Environment.GetEnvironmentVariable("NEXORA_LIVE_GEMMA_TEST") == "1")
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    var reply = await new ChatCompletionClient().CompleteTurnAsync(
        gemma, pendingMessages, null, timeout.Token, _ => { }, taskContext: "El usuario solicita una respuesta breve.");
    Require(reply.Content.Contains("NEXORA_GEMMA_OK", StringComparison.Ordinal),
        "Gemma 3 responde con LM Studio tras varios mensajes consecutivos");
}

static string Answer(string? tool, object? args, string text = "") =>
    JsonSerializer.Serialize(new { choices = new[] { new { message = new ChatEnvelope(text,
        tool is null ? null : [new ChatToolCall { Id = Guid.NewGuid().ToString("N"), Function = new() { Name = tool, Arguments = JsonSerializer.Serialize(args) } }]) } } });
static string AnswerRaw(string tool, string args) => JsonSerializer.Serialize(new { choices = new[] { new { message = new
{
    content = "",
    tool_calls = new[] { new { id = Guid.NewGuid().ToString("N"), type = "function", function = new { name = tool, arguments = args } } }
} } } });
record ChatEnvelope(
    [property: System.Text.Json.Serialization.JsonPropertyName("content")] string Content,
    [property: System.Text.Json.Serialization.JsonPropertyName("tool_calls")] ChatToolCall[]? ToolCalls);
sealed class FixtureModel(Queue<string> replies) : HttpMessageHandler
{
    public List<string> RequestBodies { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        RequestBodies.Add(await request.Content!.ReadAsStringAsync(ct));
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        { Content = new StringContent(replies.Dequeue(), System.Text.Encoding.UTF8, "application/json") };
    }
}

sealed class RecordingReply(string mediaType, string body, System.Net.HttpStatusCode status = System.Net.HttpStatusCode.OK) : HttpMessageHandler
{
    public string RequestBody { get; private set; } = string.Empty;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        RequestBody = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, mediaType)
        };
    }
}

sealed class TransientFailureModel : HttpMessageHandler
{
    private int _requestCount;
    public int RequestCount => _requestCount;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (Interlocked.Increment(ref _requestCount) == 1)
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("<!DOCTYPE html><html><body>temporary failure</body></html>", System.Text.Encoding.UTF8, "text/html")
            });
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"Reintento correcto.\"}}]}", System.Text.Encoding.UTF8, "application/json")
        });
    }
}

sealed class SmokePlanTool : IToolExecutor
{
    private readonly List<string> _phases = [];
    public List<string> Completed { get; } = [];
    public IEnumerable<JsonElement> GetDefinitions(AppState state)
    {
        using var definition = JsonDocument.Parse("""{"type":"function","function":{"name":"plan_add","description":"Registra las fases ordenadas del proyecto.","parameters":{"type":"object","properties":{"items":{"type":"array","items":{"type":"string"}}},"required":["items"],"additionalProperties":false}}}""");
        yield return definition.RootElement.Clone();
        using var complete = JsonDocument.Parse("""{"type":"function","function":{"name":"plan_complete","description":"Completa una fase verificada.","parameters":{"type":"object","properties":{"id":{"type":"string"}},"required":["id"],"additionalProperties":false}}}""");
        yield return complete.RootElement.Clone();
    }
    public bool Handles(string toolName) => toolName is "plan_add" or "plan_complete";
    public Task<ToolExecution> ExecuteAsync(ChatToolCall call, AppState state, Func<string, string, Task<bool>> confirm, CancellationToken cancellationToken)
    {
        using var args = JsonDocument.Parse(call.Function.Arguments);
        if (call.Function.Name == "plan_add")
        {
            foreach (var phase in args.RootElement.GetProperty("items").EnumerateArray()) _phases.Add(phase.GetString()!);
            return Task.FromResult<ToolExecution>(string.Join('\n', _phases.Select((phase, index) => $"[ ] {index + 1} · {phase}")));
        }
        var id = args.RootElement.GetProperty("id").GetString()!;
        Completed.Add(id);
        return Task.FromResult<ToolExecution>($"Fase {id} completada.");
    }
}
