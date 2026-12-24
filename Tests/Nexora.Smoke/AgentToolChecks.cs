using System.Net;
using System.Text;
using System.Text.Json;
using NexoraAI.Agent;
using NexoraAI.Services;

/// <summary>Herramientas de agente de código: edición múltiple, glob, símbolos, archivos, Git, web, imágenes, tareas y guías.</summary>
internal static class AgentToolChecks
{
    public static async Task RunAsync(string dir, AgentToolService native, RunJournal journal, AppState parent, Action<bool, string> require)
    {
        var project = Directory.CreateDirectory(Path.Combine(dir, "agente-codigo")).FullName;
        void Put(string path, string text)
        {
            var full = Path.Combine(project, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
        string Get(string path) => File.ReadAllText(Path.Combine(project, path));
        AppState Settings(string mode) => new()
        {
            WorkspacePath = project, PermissionMode = mode, ProviderId = parent.ProviderId, ProviderName = parent.ProviderName, BaseUrl = parent.BaseUrl, Model = parent.Model
        };
        var state = Settings("full");
        var asked = new List<(string Title, string Details)>();
        var approve = true;
        var questions = new List<string>();
        string? reply = "PostgreSQL";
        native.Extensions.AddRange([new FileSearchTools(), new CodeTools(), new WebTools(),
            new SessionTools((question, options, _) => { questions.Add(question + "|" + string.Join(",", options)); return Task.FromResult<string?>(reply); })]);
        Task<ToolExecution> Call(string name, object args, AppState? settings = null) => native.ExecuteAsync(
            new() { Id = "x", Function = new() { Name = name, Arguments = JsonSerializer.Serialize(args) } }, settings ?? state,
            (title, details) => { asked.Add((title, details)); return Task.FromResult(approve); }, CancellationToken.None);
        async Task<string> Rejected(string name, object args)
        {
            try { return (await Call(name, args)).Text; } catch (InvalidOperationException error) { return "Error: " + error.Message; }
        }
        HashSet<string> Names(AppState settings) => native.GetToolDefinitions(settings).Select(d => d.GetProperty("function").GetProperty("name").GetString()!).ToHashSet();

        Put("src/tienda.ts", "export class Tienda {\r\n  total(precio: number) {\r\n    return calcular(precio);\r\n  }\r\n}\r\nexport const calcular = (n: number) => n * 2;\r\n");
        Put("src/ui/Boton.tsx", "import { calcular } from '../tienda';\nexport function Boton() { return calcular(1); }\n");
        Put("src/modelo.py", "class Pedido:\n    def total(self):\n        return 1\n");
        Put("src/Servicio.cs", "public sealed class Servicio\n{\n    public async Task<int> ContarAsync(int n) => n;\n}\n");
        Put("node_modules/x/index.ts", "export const calcular = 1;");
        Put(".env", "CLAVE=privada");

        // ---------- Edición
        var multi = await Call("workspace_multi_edit", new { path = "src/tienda.ts", edits = new object[] {
            new { old_text = "calcular", new_text = "duplicar", replace_all = true }, new { old_text = "n * 2", new_text = "n + n" } } });
        require(multi is { Changed: true, ChangedPath: @"src\tienda.ts" } && Get("src/tienda.ts").Contains("return duplicar(precio);\r\n") && Get("src/tienda.ts").Contains("const duplicar = (n: number) => n + n;"),
            "workspace_multi_edit aplica varios cambios, reemplaza todos y conserva los finales de línea");
        var before = Get("src/tienda.ts");
        var broken = await Call("workspace_multi_edit", new { path = "src/tienda.ts", edits = new object[] { new { old_text = "n + n", new_text = "0" }, new { old_text = "no existe en absoluto", new_text = "x" } } });
        require(broken.Text.StartsWith("Error") && broken.Text.Contains("edición 2 de 2") && Get("src/tienda.ts") == before, "si una edición falla no se guarda ninguna");
        await Call("workspace_edit_file", new { path = "src/tienda.ts", old_text = "duplicar", new_text = "calcular", replace_all = true });
        require(!Get("src/tienda.ts").Contains("duplicar"), "workspace_edit_file admite replace_all");

        // ---------- Navegación
        var glob = await Call("fs_glob", new { pattern = "src/**/*.{ts,tsx}" });
        require(glob.Text.Split('\n').Order().SequenceEqual([@"src\tienda.ts", @"src\ui\Boton.tsx"]) && (await Call("fs_glob", new { pattern = "*.py" })).Text == @"src\modelo.py"
            && (await Call("fs_glob", new { pattern = ".env" })).Text.StartsWith("Ningún"), "fs_glob entiende ** y llaves, y omite dependencias y credenciales");
        var many = await Call("fs_read_many", new { paths = new[] { "src/modelo.py", "src/Servicio.cs", "falta.txt", ".env" } });
        require(many.Text.Contains("1: class Pedido") && many.Text.Contains("3:     public async") && many.Text.Contains("no existe") && !many.Text.Contains("privada"), "fs_read_many lee varios archivos y no revela credenciales");
        var outline = await Call("code_outline", new { path = "." });
        require(new[] { "1: export class Tienda", "2:   total(", "6: export const calcular", "2:     def total", "1: public sealed class Servicio", "ContarAsync", "function Boton" }.All(outline.Text.Contains)
            && !outline.Text.Contains("node_modules") && !outline.Text.Contains("return calcular(precio)"), "code_outline reconoce símbolos de TypeScript, Python y C#");
        var symbol = await Call("code_find_symbol", new { symbol = "calcular" });
        require(symbol.Text.Contains("Definiciones (1)") && symbol.Text.Contains("Usos (3)") && symbol.Text.Contains(@"src\tienda.ts:6"), "code_find_symbol separa la definición de los usos: " + symbol.Summary);

        // ---------- Archivos
        var moved = await Call("fs_manage", new { action = "move", path = "src/modelo.py", destination = "src/datos/pedido.py" });
        await Call("fs_manage", new { action = "copy", path = "src/datos/pedido.py", destination = "copia.py" });
        await Call("fs_manage", new { action = "move", path = "copia.py", destination = "Copia.py" });
        require(moved.Changed && File.Exists(Path.Combine(project, "src/datos/pedido.py")) && !File.Exists(Path.Combine(project, "src/modelo.py"))
            && Directory.GetFiles(project).Any(f => Path.GetFileName(f) == "Copia.py"), "fs_manage mueve, copia y cambia solo las mayúsculas");
        var overwrite = await Call("fs_manage", new { action = "move", path = "Copia.py", destination = "src/Servicio.cs" });
        var outside = await Rejected("fs_manage", new { action = "move", path = "Copia.py", destination = "../fuera.py" });
        var secret = await Rejected("fs_manage", new { action = "copy", path = ".env", destination = "env.txt" });
        var root = await Rejected("fs_manage", new { action = "delete", path = "." });
        require(new[] { overwrite.Text, outside, secret, root }.All(text => text.StartsWith("Error")) && Get(".env").Length > 0 && !File.Exists(Path.Combine(project, "env.txt")),
            "fs_manage no sobrescribe, no sale del proyecto, no toca credenciales ni borra la raíz");
        approve = false;
        asked.Clear();
        await Call("fs_manage", new { action = "delete", path = "src/datos" });
        approve = true;
        require(asked.Single().Title.StartsWith("guardrail:") && !AgentEngine.AutoApproves(state, asked[0].Title) && Directory.Exists(Path.Combine(project, "src/datos")),
            "borrar una carpeta pide confirmación incluso en Acceso total");

        // ---------- Git
        foreach (var args in new string[][] { ["init", "-q"], ["config", "user.name", "Nexora Smoke"], ["config", "user.email", "nexora-smoke@example.invalid"], ["config", "commit.gpgsign", "false"], ["add", "-A", "-f"], ["commit", "-qm", "primer commit"] })
            if (await GitService.RunAsync(project, default, args) is { Ok: false } failed) throw new InvalidOperationException(failed.Error);
        Put("Copia.py", "x = 1\n");
        Put(".env", "CLAVE=otra-privada");
        var diff = await Call("git_inspect", new { action = "diff" });
        var log = await Call("git_inspect", new { action = "log" });
        var show = await Call("git_inspect", new { action = "show", @ref = "HEAD" });
        var blame = await Call("git_inspect", new { action = "blame", path = "src/Servicio.cs" });
        var option = await Call("git_inspect", new { action = "log", @ref = "--output=robado.txt" });
        require(diff.Text.Contains("+x = 1") && log.Text.Contains("primer commit") && blame.Text.Contains("Nexora Smoke") && !diff.Text.Contains("privada") && show.Text.Contains("class Servicio") && !show.Text.Contains("privada"),
            "git_inspect muestra diff, log, show y blame sin incluir .env");
        require(option.Failed && !File.Exists(Path.Combine(project, "robado.txt")), "un ref no puede inyectar opciones de Git");

        // ---------- Web
        require(new[] { "10.0.0.1", "127.0.0.1", "192.168.1.1", "169.254.169.254", "172.20.0.1", "100.64.0.1", "::1", "fd00::1", "fe80::1", "::ffff:10.0.0.1", "0.0.0.0" }.All(ip => !WebTools.IsPublic(IPAddress.Parse(ip)))
            && WebTools.IsPublic(IPAddress.Parse("1.1.1.1")) && WebTools.IsPublic(IPAddress.Parse("2606:4700::1111")), "web_fetch distingue direcciones públicas y privadas");
        require((await Call("web_fetch", new { url = "http://localhost:1/" })).Failed && (await Call("web_fetch", new { url = "http://127.0.0.1.nip.io/" })).Failed
            && (await Call("http_request", new { url = "https://example.com/" })).Failed, "web_fetch no entra en la red local y http_request no sale de este equipo");
        var text = WebTools.HtmlToText("<html><head><title>t</title><script>malo()</script></head><body><nav>menú</nav><h2>Guía</h2><p>Hola&nbsp;<b>mundo</b></p><ul><li>uno</li></ul><pre>a = 1\n  b = 2</pre></body></html>");
        require(text.Contains("## Guía") && text.Contains("Hola mundo") && text.Contains("- uno") && text.Contains("a = 1\n  b = 2") && !text.Contains("malo") && !text.Contains("menú"), "la página se convierte en texto legible y conserva el código");
        var results = WebTools.ParseResults("""<a rel="nofollow" class="result__a" href="//duckduckgo.com/l/?uddg=https%3A%2F%2Fexample.com%2Fdoc%3Fa%3D1&amp;rut=x">Mi <b>título</b></a><a class="result__snippet" href="x">Un &amp; resumen</a>""");
        require(results.Single() == ("Mi título", "https://example.com/doc?a=1", "Un & resumen"), "los resultados de búsqueda se interpretan bien");
        using (var listener = new HttpListener())
        {
            var port = FreePort();
            listener.Prefixes.Add($"http://localhost:{port}/");
            listener.Start();
            var serve = Task.Run(async () =>
            {
                for (var i = 0; i < 2; i++)
                {
                    var context = await listener.GetContextAsync();
                    using var reader = new StreamReader(context.Request.InputStream);
                    var answer = Encoding.UTF8.GetBytes($"{context.Request.HttpMethod}|{context.Request.ContentType}|{context.Request.Headers["X-Prueba"]}|{await reader.ReadToEndAsync()}");
                    context.Response.StatusCode = i == 0 ? 201 : 500;
                    await context.Response.OutputStream.WriteAsync(answer);
                    context.Response.Close();
                }
            });
            var created = await Call("http_request", new { url = $"http://localhost:{port}/api", method = "POST", headers = new Dictionary<string, string> { ["X-Prueba"] = "uno" }, body = "{\"a\":1}" });
            var failing = await Call("http_request", new { url = $"http://localhost:{port}/api" });
            await serve.WaitAsync(TimeSpan.FromSeconds(10));
            require(created.Summary == "HTTP 201" && created.Text.Contains("POST|application/json; charset=utf-8|") && created.Text.Contains("|uno|{\"a\":1}") && failing.Summary == "HTTP 500", "http_request prueba una API local con método, cabeceras y JSON");
        }
        var autonomous = Settings("autonomous");
        approve = false;
        asked.Clear();
        var refused = await Call("web_fetch", new { url = "https://example.com/" }, autonomous);
        approve = true;
        require(asked.Single().Details.Contains("https://example.com/") && refused.Text.StartsWith("El usuario rechazó"), "visitar un sitio nuevo pide permiso");

        // ---------- Tareas, preguntas, guías y permisos
        var todo = await Call("todo_write", new { items = new[] { new { text = "Leer", status = "completed" }, new { text = "Editar", status = "in_progress" }, new { text = "Probar", status = "pending" } } });
        require(todo.Text.Contains("☑ Leer") && todo.Text.Contains("▶ Editar") && todo.Summary == "Tareas 1/3 · Editar", "todo_write muestra el avance");
        var answered = await Call("ask_user", new { question = "¿Base de datos?", options = new[] { "PostgreSQL", "SQLite" } });
        reply = null;
        var skipped = await Call("ask_user", new { question = "¿Color?" });
        require(answered.Text.EndsWith("PostgreSQL") && questions[0] == "¿Base de datos?|PostgreSQL,SQLite" && skipped.Text.Contains("opción más razonable"), "ask_user devuelve la respuesta o deja decidir al agente");
        require(!Names(state).Contains("skill_load"), "skill_load no aparece si no hay guías");
        Put(".claude/skills/pruebas/SKILL.md", "---\nname: pruebas\ndescription: Cómo probar\n---\nEjecuta npm test.");
        require(Names(state).Contains("skill_load") && (await Call("skill_load", new { name = "pruebas" })).Text.Contains("Ejecuta npm test."), "skill_load carga las guías del proyecto");
        var reader2 = Names(Settings("safe"));
        var offline = Settings("full");
        offline.WebEnabled = false;
        var child = Settings("full");
        child.SubagentDepth = 1;
        require(reader2.Contains("code_outline") && !reader2.Contains("fs_manage") && !reader2.Contains("http_request") && !reader2.Contains("workspace_multi_edit")
            && !Names(offline).Any(n => n.StartsWith("web_") || n == "http_request") && !Names(child).Contains("ask_user"), "los permisos y las capacidades filtran las herramientas nuevas");
        var small = ContextBudget.Fit(new TaskConversation(), native.GetToolDefinitions(state), 8_192, "objetivo").Tools.Select(d => d.GetProperty("function").GetProperty("name").GetString()).ToList();
        require(small.Contains("workspace_edit_file") && small.Contains("fs_glob") && !small.Contains("web_search"), "con un contexto pequeño las herramientas de apoyo dejan sitio al historial");

        // ---------- Motor: normas del proyecto e imágenes
        Put("AGENTS.md", "Usa siempre tabuladores.");
        File.WriteAllBytes(Path.Combine(project, "captura.png"), Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="));
        async Task<(ScriptedVision Model, TaskConversation Chat, AgentRun Run)> Look(bool vision)
        {
            var model = new ScriptedVision(vision);
            var chat = new TaskConversation { WorkspacePath = project };
            chat.Messages.Add(new() { Content = "Describe la captura del proyecto." });
            var run = new AgentRun(chat.Id, chat.Messages[0].Content, RunProfile.From(state));
            await new AgentEngine(new ChatCompletionClient(new HttpClient(model)), native, journal).ExecuteAsync(run, chat, state, false,
                (_, _) => Task.FromResult(true), () => Task.CompletedTask, _ => { }, CancellationToken.None);
            return (model, chat, run);
        }
        var seen = await Look(true);
        require(seen.Run.Status == "answered" && seen.Model.Bodies[0].Contains("Usa siempre tabuladores.") && seen.Model.Bodies[^1].Contains("data:image/png;base64,"), "el motor aplica AGENTS.md y entrega la imagen al modelo");
        var blind = await Look(false);
        require(blind.Run.Status == "answered" && blind.Model.Rejections == 1 && !blind.Model.Bodies[^1].Contains("data:image") && !blind.Chat.Messages.Any(m => m.Images is { Count: > 0 }), "si el modelo no admite imágenes, la ejecución continúa sin ellas");

        if (Environment.GetEnvironmentVariable("NEXORA_LIVE_WEB_TEST") == "1")
        {
            var page = await Call("web_fetch", new { url = "https://example.com/" });
            require(page.Text.Contains("Example Domain"), "web_fetch lee una página real: " + page.Summary);
            var search = await Call("web_search", new { query = "WinUI 3 documentation" });
            require(!search.Failed && search.Text.Contains("http"), "web_search devuelve resultados reales: " + search.Text[..Math.Min(200, search.Text.Length)]);
        }
    }

    private static int FreePort()
    {
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    /// <summary>Pide view_image y después responde; si no tiene visión, rechaza cualquier petición con imágenes.</summary>
    private sealed class ScriptedVision(bool vision) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        public int Rejections { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = await request.Content!.ReadAsStringAsync(token);
            if (!vision && body.Contains("data:image"))
            {
                Rejections++;
                return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":{\"message\":\"image input is not supported\"}}", Encoding.UTF8, "application/json") };
            }
            Bodies.Add(body);
            object message = Bodies.Count == 1
                ? new { content = "", tool_calls = new[] { new { id = "v1", type = "function", function = new { name = "view_image", arguments = "{\"path\":\"captura.png\"}" } } } }
                : new { content = "Es un píxel." };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { choices = new[] { new { message } } }), Encoding.UTF8, "application/json") };
        }
    }
}
