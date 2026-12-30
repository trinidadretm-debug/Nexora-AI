using System.Net;
using System.Text;
using System.Text.Json;
using NexoraAI.Agent;
using NexoraAI.ComputerUse;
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
        var titled = await Call("todo_write", new { intro = "Voy a corregir\nla suma.", items = new[] { new { text = "Editar", status = "in_progress" } } });
        require(titled.Text.StartsWith("Voy a corregir la suma.") && titled.Text.Contains("▶ Editar"), "todo_write incluye la frase inicial en una sola línea");
        reply = null;
        var skipped = await Call("ask_user", new { question = "¿Color?" });
        require(answered.Text.EndsWith("PostgreSQL") && questions[0] == "¿Base de datos?|PostgreSQL,SQLite" && skipped.Text.Contains("opción más razonable"), "ask_user devuelve la respuesta o deja decidir al agente");
        require(!Names(state).Contains("skill_load"), "skill_load no aparece si no hay guías");
        Put(".claude/skills/pruebas/SKILL.md", "---\nname: pruebas\ndescription: Cómo probar\n---\nEjecuta npm test.");
        require(Names(state).Contains("skill_load") && (await Call("skill_load", new { name = "pruebas" })).Text.Contains("Ejecuta npm test."), "skill_load carga las guías del proyecto");
        await CheckSkillsAsync(dir, state, require, Names, (name, value) => Call(name, value), native);
        var reader2 = Names(Settings("safe"));
        var offline = Settings("full");
        offline.WebEnabled = false;
        var child = Settings("full");
        child.SubagentDepth = 1;
        require(reader2.Contains("code_outline") && !reader2.Contains("fs_manage") && !reader2.Contains("http_request") && !reader2.Contains("workspace_multi_edit")
            && !Names(offline).Any(n => n.StartsWith("web_") || n == "http_request") && !Names(child).Contains("ask_user"), "los permisos y las capacidades filtran las herramientas nuevas");
        var small = ContextBudget.Fit(new TaskConversation(), native.GetToolDefinitions(state), 8_192, "objetivo").Tools.Select(d => d.GetProperty("function").GetProperty("name").GetString()).ToList();
        require(small.Contains("workspace_edit_file") && small.Contains("fs_glob") && small.Contains("todo_write") && !small.Contains("web_search"), "con un contexto pequeño las herramientas de apoyo dejan sitio al historial");

        // ---------- Control del PC (sin tocar el escritorio)
        native.Extensions.Add(new DesktopTools(native.Desktop));
        bool Offers(AppState s) => native.GetToolDefinitions(s).Any(d => d.GetRawText().Contains("computer_mouse"));
        var pc = Settings("full");
        pc.ComputerUseEnabled = true;
        var reader = Settings("safe");
        reader.ComputerUseEnabled = true;
        require(Offers(pc) && !Offers(state) && !Offers(reader) && (await Call("computer_open", new { target = "notepad" })).Failed, "el control del PC solo existe si el usuario lo activa y no en modo lectura");
        string Target(string value) { try { return DesktopTools.ResolveTarget(value, project); } catch (InvalidOperationException error) { return "Error: " + error.Message; } }
        File.WriteAllText(Path.Combine(project, "arranca.bat"), "echo");
        File.WriteAllText(Path.Combine(project, "nota.txt"), "nota");
        require(Target("cmd") == "cmd" && Target("https://example.com") == "https://example.com/" && Target("nota.txt").StartsWith(project)
            && new[] { "javascript:alert(1)", "\\\\srv\\x.exe", "arranca.bat", "notepad & calc", "..\\..\\fuera.txt", "" }.All(bad => Target(bad).StartsWith("Error")), "computer_open acepta programas, archivos y webs, y rechaza scripts, rutas de red y argumentos");
        require((await Call("computer_mouse", new { action = "click", x = 1, y = 1 }, pc)).Text.Contains("computer_screenshot"), "no se puede pulsar sin haber mirado antes la pantalla");
        var combos = DesktopAutomationService.ParseKeys("ctrl+s alt+f4");
        var unknownKey = false;
        try { DesktopAutomationService.ParseKeys("ctrl+nada"); } catch (InvalidOperationException) { unknownKey = true; }
        require(combos.Count == 2 && combos[0].SequenceEqual(new ushort[] { 0x11, 0x53 }) && combos[1].SequenceEqual(new ushort[] { 0x12, 0x73 }) && unknownKey, "las combinaciones de teclas se interpretan bien");
        require(!AgentEngine.AutoApproves(pc, "Confirmar ratón en el escritorio") && AgentEngine.AutoApproves(pc, "Ejecutar comando"), "el escritorio pide confirmación aunque el resto vaya sin ella");
        pc.DesktopAutoApprove = true;
        require(AgentEngine.AutoApproves(pc, "Confirmar ratón en el escritorio") && !AgentEngine.AutoApproves(pc, "guardrail:x"), "el escritorio sin confirmaciones conserva Guardrails");
        require(DefaultBrowser.PathOf("\"C:\\A b\\brave.exe\" --x %1") == "C:\\A b\\brave.exe" && DefaultBrowser.LaunchOptions("C:\\x\\msedge.exe")?.Channel == "msedge"
            && DefaultBrowser.LaunchOptions("C:\\x\\brave.exe")?.Path == "C:\\x\\brave.exe" && DefaultBrowser.LaunchOptions("C:\\x\\firefox.exe") is null && DefaultBrowser.LaunchOptions(null) is null, "Playwright usa el navegador predeterminado compatible");
        const string pixel = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";
        var pictures = McpManager.SaveImages([("image/png", pixel), ("image/svg+xml", pixel), ("image/png", "no es base64")]);
        require(pictures.Count == 1 && File.ReadAllBytes(pictures[0]).SequenceEqual(Convert.FromBase64String(pixel)), "las capturas del navegador se guardan para que el modelo las vea");
        File.Delete(pictures[0]);
        if (Environment.GetEnvironmentVariable("NEXORA_LIVE_DESKTOP_TEST") == "1") await LiveDesktopAsync(dir, native, pc, require);

        // ---------- Navegador integrado, instalación y descargas
        var browser = new BrowserTools();
        native.Extensions.AddRange([browser, new InstallTools(), new SystemTools()]);
        require(!native.GetToolDefinitions(state).Any(d => d.GetRawText().Contains("panel_browser")), "sin panel no se ofrece el navegador integrado");
        var panel = new FakePage();
        browser.Page = panel;
        asked.Clear();
        var localPage = await Call("panel_browser", new { action = "open", url = "http://localhost:3000/" });
        var localClick = await Call("panel_browser", new { action = "click", @ref = 1 });
        require(localPage.Text.Contains("[1] button «Enviar»") && localPage.Text.Contains("x is not defined") && localClick.Text.StartsWith("Hecho") && asked.Count == 0, "el navegador integrado prueba la web local sin pedir permisos");
        panel.Audit = """{"title":"Inicio","painted":true,"problems":["Texto invisible (opacity 0) dentro de div.hero"],"pages":["http://localhost:3000/","http://localhost:3000/contacto.html"]}""";
        var seenPage = await Call("panel_browser", new { action = "open", url = "http://localhost:3000/" });
        var site = await Call("panel_browser", new { action = "check", url = "http://localhost:3000/" });
        require(seenPage.Text.StartsWith("Revisión visual") && seenPage.Text.Contains("Texto invisible") && site.Text.Contains("de 2 páginas") && site.Text.Contains("[/, contacto.html] Texto invisible")
            && (await Call("panel_browser", new { action = "check", url = "https://example.com/" })).Failed, "revisa cómo se ven todas las páginas de la web local y agrupa los fallos repetidos");
        panel.Audit = """{"title":"Inicio","painted":true,"problems":[],"pages":["http://localhost:3000/index.html","http://localhost:3000/contacto.html"]}""";
        var once = await Call("panel_browser", new { action = "check", url = "http://localhost:3000/" });
        browser.Page = new FakePage { Audit = panel.Audit };
        var noSite = await Call("panel_browser", new { action = "check" });
        browser.LocalSite = folder => folder == state.WorkspacePath ? "http://localhost:9423/" : null;
        var running = await Call("panel_browser", new { action = "check" });
        browser.LocalSite = null;
        browser.Page = panel;
        require(once.Text.Contains("de 2 páginas") && noSite.Failed && noSite.Text.Contains("server_start") && !running.Failed && running.Text.Contains("sin fallos"), "check revisa la web que ya está en marcha sin abrirla antes y no cuenta dos veces la portada");
        Put("web-css/index.html", "<footer class='pie-nota'></footer>"); Put("web-css/css/pie.css", ".pie-nota{color:#fff}.otra{}"); Put("web-css/css/base.css", ".pie-notable{}");
        var explained = PageAudit.Explain("Pie con clases que no existen en el CSS: pie-nota, inventada. Usa la misma estructura.", Path.Combine(project, "web-css"));
        require(explained.Contains("css/pie.css sí define pie-nota, pero la página no carga ese archivo") && !explained.Contains("base.css") && PageAudit.Explain("Zona vacía: footer no muestra nada.", project) == "Zona vacía: footer no muestra nada.", "la revisión visual dice qué CSS falta por enlazar");
        panel.Audit = null;
        await Call("panel_browser", new { action = "open", url = "https://example.com/" });
        panel.Password = true;
        var passwordFill = await Call("panel_browser", new { action = "fill", @ref = 1, text = "x" });
        panel.Password = false;
        await Call("panel_browser", new { action = "click", @ref = 1 });
        require(asked.Select(a => a.Title).SequenceEqual(["Consultar Internet", "Actuar en una página web"]) && passwordFill.Text.Contains("contraseña"), "en webs externas pide permiso para abrir y para actuar, y no rellena contraseñas");
        var askedBefore = asked.Count;
        require((await Call("panel_browser", new { action = "open", url = "file:///c:/x" })).Failed && (await Call("app_install", new { action = "install", id = "a & calc" })).Failed
            && (await Call("file_download", new { url = "http://example.com/a.zip", path = "a.zip" })).Failed && (await Call("file_download", new { url = "https://example.com/a", path = "../a" })).Failed
            && (await Call("file_download", new { url = "https://example.com/a", path = "nota.txt" })).Failed && asked.Count == askedBefore, "rechaza direcciones, ids y destinos no válidos antes de preguntar");
        require((await Call("file_download", new { url = "https://localhost/a", path = "privado.bin" })).Text.Contains("red privada") && !File.Exists(Path.Combine(project, "privado.bin")), "las descargas no alcanzan la red privada");
        approve = false;
        require((await Call("app_install", new { action = "install", id = "jqlang.jq" })).Text.Contains("rechazó"), "no se instala nada sin permiso");
        approve = true;
        require(InstallTools.Clean("   - \r   \\ \r  ██▒▒  1 MB / 2 MB\r\nInstalado correctamente") == "Instalado correctamente", "la salida de winget se limpia de barras de progreso");

        // ---------- Aplicaciones instaladas y estado del PC
        asked.Clear();
        approve = false;
        require((await Call("app_list", new { action = "search" })).Text.Contains("rechazó"), "no se comparte la lista de aplicaciones sin permiso");
        approve = true;
        var installed = await Call("app_list", new { action = "search", sort = "size" });
        var system = await Call("system_info", new { });
        require(!installed.Failed && installed.Text.Contains("aplicaciones (nombre") && !system.Failed && system.Text.Contains("Windows:") && system.Text.Contains("libres de") && system.Text.Contains("Memoria: ") && !system.Text.Contains("Memoria: 0 ") && asked.Count == 2, "consulta las aplicaciones y el sistema con un solo permiso por sesión");
        // Se analiza una aplicación real cualquiera del equipo; la elegida depende de cada PC.
        var sample = SystemTools.Find(string.Empty).Where(a => a.Folder is not null && a.Program is not null && a.Size < 500_000_000).MinBy(a => a.Size);
        if (sample is not null)
        {
            var analyzed = await Call("app_list", new { action = "analyze", query = sample.Name });
            require(analyzed.Text.Contains("## " + sample.Name) && analyzed.Text.Contains("Firma digital:") && !analyzed.Text.Contains("no se pudo comprobar"), "analiza a fondo una aplicación instalada");
        }
        require((await Call("app_list", new { action = "analyze" })).Failed && (await Call("app_list", new { action = "borrar", query = "xx" })).Failed
            && (await Call("app_list", new { action = "search", query = "zz-no-existe-zz" })).Text.StartsWith("No hay ninguna"), "app_list rechaza acciones desconocidas y dice si no hay coincidencias");
        require(!Names(new AppState { TerminalEnabled = false }).Contains("app_list"), "sin terminal no se ofrecen los datos del equipo");

        // ---------- Android: lectura de la pantalla y texto que llega a la consola del dispositivo
        var phone = AndroidTool.Parse("""
            basura<?xml version='1.0' encoding='UTF-8' standalone='yes' ?><hierarchy rotation="0"><node class="android.widget.FrameLayout" text="" bounds="[0,0][1080,2400]">
            <node class="android.widget.TextView" text="Total: 0" bounds="[0,100][200,200]" /><node class="android.widget.EditText" text="secreto" password="true" clickable="true" bounds="[0,200][200,300]" />
            <node class="android.view.View" text="" clickable="true" bounds="[100,300][300,500]"><node class="android.widget.TextView" text="Sumar" bounds="[150,350][250,450]" /></node></node></hierarchy>UI hierchary dumped to: /dev/tty
            """);
        require(phone.Count == 3 && phone[0] is { Kind: "texto", Text: "Total: 0" } && phone[1].Text == "campo de contraseña" && phone[2] is { Text: "Sumar", X: 200, Y: 400 }, "la pantalla de Android se lee sin contraseñas y con el centro de cada botón");
        require(AndroidTool.Quote("a b'; rm $X") == "'a%sb'\\'';%srm%s$X'", "el texto escrito en Android no se interpreta como órdenes");
        if (AndroidSdk.Adb is not null)
            require((await new AndroidTool().ExecuteAsync(new() { Id = "x", Function = new() { Name = "android_app", Arguments = JsonSerializer.Serialize(new { action = "install", apk = "nota.txt" }) } }, state, (_, _) => Task.FromResult(true), CancellationToken.None)).Failed, "Android solo instala archivos .apk del proyecto");

        // ---------- Imágenes generadas en este equipo
        foreach (var kind in new[] { "llamadesk", "openai", "a1111" })
        {
            var imagePort = FreePort();
            using var generator = new HttpListener();
            generator.Prefixes.Add($"http://127.0.0.1:{imagePort}/");
            generator.Start();
            var received = new List<string>();
            _ = Task.Run(async () =>
            {
                while (generator.IsListening)
                {
                    HttpListenerContext context;
                    try { context = await generator.GetContextAsync(); } catch (Exception) { return; }
                    using var bodyReader = new StreamReader(context.Request.InputStream);
                    var body = await bodyReader.ReadToEndAsync();
                    var path = context.Request.Url!.AbsolutePath;
                    lock (received) received.Add(path + " " + body);
                    var (code, answer) = (kind, path) switch
                    {
                        ("llamadesk", "/mcp") => (200, body.Contains("tools/list") ? """{"result":{"tools":[{"name":"crear_imagen"}]}}""" : $$$"""{"result":{"content":[{"type":"text","text":"ok"},{"type":"image","data":"{{{pixel}}}","mimeType":"image/png"}]}}"""),
                        ("openai", "/v1/images/generations") => body == "{}" ? (400, "{}") : (200, $$$"""{"data":[{"b64_json":"{{{pixel}}}"}]}"""),
                        ("a1111", "/sdapi/v1/options") => (200, """{"sd_model_checkpoint":"x"}"""),
                        ("a1111", "/sdapi/v1/txt2img") => (200, $$$"""{"images":["{{{pixel}}}"]}"""),
                        _ => (404, "{}")
                    };
                    context.Response.StatusCode = code;
                    context.Response.ContentType = "application/json";
                    context.Response.Close(Encoding.UTF8.GetBytes(answer), false);
                }
            });
            var imageTool = new ImageTools { Fallbacks = [] };
            var local = Settings("full");
            local.BaseUrl = $"http://localhost:{imagePort}/v1";
            Task<ToolExecution> Paint(object paintArgs) => imageTool.ExecuteAsync(new() { Id = "x", Function = new() { Name = "image_generate", Arguments = JsonSerializer.Serialize(paintArgs) } }, local, (_, _) => Task.FromResult(true), CancellationToken.None);
            var painted = await Paint(new { prompt = "a red fox", path = $"img/{kind}.jpg", width = 700 });
            var saved = Path.Combine(project, "img", kind + ".png");
            require(imageTool.GetDefinitions(local).Any() && !painted.Failed && File.Exists(saved) && painted.Images![0] == saved && received.Any(r => r.Contains("a red fox") && r.Contains("640"))
                && (await Paint(new { prompt = "x", path = $"img/{kind}.png" })).Failed && (await Paint(new { prompt = "x", path = "../fuera.png" })).Failed, $"image_generate crea y guarda imágenes con {kind}");
        }
        require(!new ImageTools { Fallbacks = [] }.GetDefinitions(state).Any(), "sin generador local no se ofrece crear imágenes");
        if (Environment.GetEnvironmentVariable("NEXORA_LIVE_IMAGE_TEST") is { Length: > 0 } output)
        {
            var real = Settings("full");
            real.BaseUrl = "http://localhost:11434/v1";
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var picture = await new ImageTools().ExecuteAsync(new() { Id = "x", Function = new() { Name = "image_generate", Arguments = """{"prompt":"Flat vector illustration of a friendly red fox working on a laptop, dark teal background, soft light","path":"img/zorro.png","width":512,"height":512}""" } }, real, (_, _) => Task.FromResult(true), CancellationToken.None);
            require(!picture.Failed, $"LlamaDesk genera una imagen real en {watch.Elapsed.TotalSeconds:0} s: {picture.Text}");
            File.Copy(picture.Images![0], output, true);
        }

        // ---------- Motor: lista de tareas
        static string Turn(object message) => JsonSerializer.Serialize(new { choices = new[] { new { message } } });
        static string Tasks(string status) => Turn(new { content = "", tool_calls = new[] { new { id = Guid.NewGuid().ToString("N"), type = "function", function = new { name = "todo_write",
            arguments = JsonSerializer.Serialize(new { intro = "Voy a revisarlo.", items = new[] { new { text = "Revisar", status } } }) } } } });
        var script = new FixtureModel(new Queue<string>([Tasks("in_progress"), Turn(new { content = "Listo." }), Tasks("pending"), Turn(new { content = "Revisado." })]));
        var work = new TaskConversation { WorkspacePath = project };
        work.Messages.Add(new() { Content = "Revisa el proyecto." });
        var workRun = new AgentRun(work.Id, work.Messages[0].Content, RunProfile.From(state));
        await new AgentEngine(new ChatCompletionClient(new HttpClient(script)), native, journal).ExecuteAsync(workRun, work, state, false,
            (_, _) => Task.FromResult(true), () => Task.CompletedTask, _ => { }, CancellationToken.None);
        require(workRun.Status == "answered" && script.RequestBodies.Count == 4 && script.RequestBodies[0].Contains("todo_write con una frase inicial") && work.Messages.Count(m => m.IsInternal && m.Content.Contains("pasos sin completar: Revisar")) == 1,
            "el agente recibe la forma de trabajar y recibe un solo aviso si deja pasos abiertos");

        // ---------- Motor: el encargo original no se pierde en hilos largos ni al cerrar y abrir la aplicación
        var longThread = new TaskConversation { WorkspacePath = project, Summary = "Se creó index.html.", SummarizedCount = 300 };
        var order = "Crea la web completa.\n" + string.Concat(Enumerable.Range(1, 400).Select(i => $"- Requisito número {i} del sitio\n")) + "Páginas: index.html, hogar.html y ENTREGA-FINAL.zip";
        longThread.Messages.Add(new() { Content = order });
        longThread.Messages.Add(new() { Role = "tool", ToolName = "todo_write", ToolCallId = "t", Content = "Voy a crear la web.\n☑ Crear index.html\n▶ Corregir estilos de tarjetas\n☐ Crear las páginas que faltan\n" });
        for (var i = 0; i < 400; i++) longThread.Messages.Add(new() { Role = "assistant", Content = $"Paso {i}" });
        longThread.Messages.Add(new() { Content = "faltan páginas como hogar.html" });
        for (var i = 0; i < 60; i++) longThread.Messages.Add(new() { Role = "assistant", Content = $"Detalle {i} " + new string('x', 300) });
        longThread.Messages.Add(new() { Content = "continúa" });
        var reopened = JsonSerializer.Deserialize<TaskConversation>(JsonSerializer.Serialize(longThread))!;
        var kept = AgentEngine.RecentHistory(reopened);
        require(kept[0].Content.Contains(order) && kept.Count(m => m.Content.Contains("faltan páginas como hogar.html")) == 1 && kept[0].Content.Contains("☐ Crear las páginas que faltan") && kept[^1].Content == "continúa",
            "tras cerrar y abrir, «continúa» conserva el encargo literal, las peticiones siguientes y las tareas pendientes");
        var tight = AgentEngine.RecentHistory(reopened, 12_000, 3_000);
        require(tight[0].Content.Contains("Crea la web completa") && tight[0].Content.Contains("ENTREGA-FINAL.zip") && tight.Sum(m => m.Content.Length) < 14_000 && tight[^1].Content == "continúa", "con poco contexto el encargo se recorta por el centro y el historial sigue cabiendo");
        var shortThread = new TaskConversation { Messages = [new() { Content = "Hola" }, new() { Role = "assistant", Content = "Hola." }, new() { Content = "Suma 2 y 2" }] };
        require(AgentEngine.RecentHistory(shortThread).Count == 3, "en conversaciones cortas no se repite nada");

        static string Tool(string name, object args) => Turn(new { content = "", tool_calls = new[] { new { id = Guid.NewGuid().ToString("N"), type = "function", function = new { name, arguments = JsonSerializer.Serialize(args) } } } });
        // ---------- Motor: cada petición empieza igual que la anterior, para que el servidor reutilice lo que ya leyó
        var cacheDir = Path.Combine(project, "reutilizar");
        Directory.CreateDirectory(cacheDir);
        for (var i = 0; i < 6; i++) File.WriteAllText(Path.Combine(cacheDir, $"nota{i}.txt"), string.Concat(Enumerable.Range(0, 30).Select(n => $"Línea {n} de la nota {i} con algo de texto\n")));
        var steps = new List<string>();
        for (var i = 0; i < 70; i++)
            steps.Add(i % 7 == 3
                ? Tool("workspace_write_file", new { path = $"salida{i}.txt", content = $"resultado {i}" })
                : Tool("workspace_read_file", new { path = $"nota{i % 6}.txt", offset = i % 25 + 1 }));
        for (var i = 0; i < 12; i++) steps.Add(Turn(new { content = "Terminado." }));
        var cacheModel = new FixtureModel(new Queue<string>(steps));
        var cacheState = new AppState { WorkspacePath = cacheDir, PermissionMode = "full", ProviderId = "ollama", Model = "auto", AutoCompact = false, McpEnabled = false };
        var cacheTask = new TaskConversation { WorkspacePath = cacheDir };
        cacheTask.Messages.Add(new() { Content = "Revisa las notas y apunta el resultado." });
        await new AgentEngine(new ChatCompletionClient(new HttpClient(cacheModel)), native, journal).ExecuteAsync(
            new AgentRun(cacheTask.Id, cacheTask.Messages[0].Content, RunProfile.From(cacheState)), cacheTask, cacheState, false,
            (_, _) => Task.FromResult(true), () => Task.CompletedTask, _ => { }, CancellationToken.None);
        long resent = 0, conversation = 0;
        for (var i = 1; i < cacheModel.RequestBodies.Count; i++)
        {
            using var previousRequest = JsonDocument.Parse(cacheModel.RequestBodies[i - 1]);
            using var nextRequest = JsonDocument.Parse(cacheModel.RequestBodies[i]);
            var old = previousRequest.RootElement.GetProperty("messages").EnumerateArray().Select(m => m.GetRawText()).ToArray();
            var now = nextRequest.RootElement.GetProperty("messages").EnumerateArray().Select(m => m.GetRawText()).ToArray();
            var same = 0;
            while (same < old.Length && same < now.Length && old[same] == now[same]) same++;
            conversation += now.Skip(1).Sum(m => (long)m.Length);
            resent += now.Skip(Math.Max(1, same)).Sum(m => (long)m.Length);
        }
        Console.WriteLine($"REUTILIZACIÓN: {cacheModel.RequestBodies.Count} peticiones; conversación releída {100.0 * resent / conversation:0.0} %");
        require(cacheModel.RequestBodies.Count > 60 && resent * 10 < conversation, "en un trabajo largo cada paso relee menos del 10 % de la conversación");

        var forgetful = new FixtureModel(new Queue<string>([
            Tool("todo_write", new { items = new[] { new { text = "Corregir estilos de las tarjetas", status = "in_progress" } } }),
            Tool("workspace_write_file", new { path = "tarjetas.css", content = ".tarjeta{color:red}" }),
            Tool("todo_write", new { items = new[] { new { text = "Corregir estilos de las tarjetas", status = "completed" } } }),
            Turn(new { content = "Listo." }), Turn(new { content = "Listo." }), Turn(new { content = "Listo." }), Turn(new { content = "Falta hogar.html." })]));
        var resumedRun = new AgentRun(reopened.Id, "continúa", RunProfile.From(state));
        await new AgentEngine(new ChatCompletionClient(new HttpClient(forgetful)), native, journal).ExecuteAsync(resumedRun, reopened, state, false,
            (_, _) => Task.FromResult(true), () => Task.CompletedTask, _ => { }, CancellationToken.None);
        require(forgetful.RequestBodies[0].Contains("ENTREGA-FINAL.zip") && forgetful.RequestBodies[0].Contains("Es una continuaci"), "el modelo recibe el encargo completo al continuar");
        require(reopened.Messages.Count(m => m.IsInternal && m.Content.Contains("ya no incluye estos pasos") && m.Content.Contains("Crear las páginas que faltan")) == 1, "avisa una vez si el modelo borra de su lista un paso sin terminar");
        require(reopened.Messages.Count(m => m.IsInternal && m.Content.StartsWith("Antes de terminar, compara")) == 1 && reopened.Messages[^1].Content == "Falta hogar.html.", "antes de terminar compara lo hecho con lo pedido");
        require(TaskBrief.IsFollowUp("falta completar el promot dado. analizar y completar todo") && !TaskBrief.IsFollowUp("Suma 2 y 2") && TaskBrief.Dropped(["Crear las páginas que faltan"], "▶ Creando páginas que faltan").Count == 0, "reconoce las continuaciones y los pasos redactados de otra forma");
        var half = new ConversationMessage { Role = "tool", ToolName = "todo_write", Content = "Sigo\n☑ a\n▶ b" };
        require(TaskBrief.Inherited(half, "continua") == half.Content && TaskBrief.Inherited(half, "Cambia el logo\nque sea azul") == half.Content + "\n☐ Cambia el logo" && TaskBrief.Inherited(null, "continua") is null
            && TaskBrief.Inherited(new() { Content = "☑ a\n☑ b" }, "continua") is null, "al continuar se conserva la tarjeta de tareas que quedó a medias");
        // Una petición nueva, o enviada a mitad del trabajo, se suma a la lista sin perder lo pendiente.
        var listThread = new TaskConversation { WorkspacePath = project, Messages = [new() { Content = "Crea la web" }, new() { Role = "assistant", ToolCalls = [new() { Id = "h", Function = new() { Name = "todo_write", Arguments = "{}" } }] }, new() { Role = "tool", ToolName = "todo_write", ToolCallId = "h", Content = "Sigo\n☑ Revisar\n▶ Dibujar portada" }, new() { Content = "Cambia el logo" }] };
        var lister = new FixtureModel(new Queue<string>([
            Tool("workspace_list_files", new { directory = "." }),
            Tool("workspace_read_file", new { path = "tarjetas.css" }),
            Tool("todo_write", new { items = new[] { new { text = "Dibujar portada", status = "completed" }, new { text = "Cambiar el logo", status = "completed" }, new { text = "Revisar el pie", status = "completed" } } }),
            Turn(new { content = "Listo." }), Turn(new { content = "Listo." })]));
        var steerPolls = 0;
        await new AgentEngine(new ChatCompletionClient(new HttpClient(lister)), native, journal).ExecuteAsync(new AgentRun(listThread.Id, "Cambia el logo", RunProfile.From(state)), listThread, state, false,
            (_, _) => Task.FromResult(true), () => Task.CompletedTask, _ => { }, CancellationToken.None, () => ++steerPolls == 2 ? [new ConversationMessage { Content = "Revisa el pie" }] : []);
        require(lister.RequestBodies[0].Contains("Conserva los pasos sin terminar: Dibujar portada") && !lister.RequestBodies[0].Contains("Revisa el pie")
            && lister.RequestBodies[1].Contains("petici\\u00F3n nueva, dividida en pasos si hace falta: Revisa el pie") | lister.RequestBodies[1].Contains("petición nueva, dividida en pasos si hace falta: Revisa el pie"), "cada petición nueva se añade a la lista de tareas junto a lo pendiente");
        require(listThread.Messages.Count(m => m.IsInternal && m.Content.Contains("Lista de tareas pendiente de actualizar")) == 1 && !lister.RequestBodies[3].Contains("Añade la petición nueva"), "avisa una vez si el modelo trabaja sin apuntar la petición");
        // Los saltos «\r» son los que envía el cuadro de texto de Windows.
        var tree = "así:\rmi-web/\r│\r├── index.html\r├── hogar.html   # tienda\r│\r├── assets/\r│   ├── css/\r│   │   └── style.css\r│   ├── images\r│   │   └── logo.svg\r│   └── fonts/\r│\r└── README.md";
        var structure = TaskBrief.Structure([new() { Content = tree }, new() { Content = "continúa -- por favor" }]);
        require(structure.Root == "mi-web" && string.Join("|", structure.Paths) == "index.html|hogar.html|assets/|assets/css/|assets/css/style.css|assets/images/|assets/images/logo.svg|assets/fonts/|README.md", "entiende el árbol de carpetas que escribe el usuario");
        Put("sitio/index.html", "<h1>x</h1>"); Put("sitio/assets/css/style.css", "a{}");
        List<string> Later(params string[] said) => TaskBrief.Missing([new() { Content = tree }, .. said.Select(text => new ConversationMessage { Content = text })], Path.Combine(project, "sitio"));
        require(Later("La web ya está hecha: no la reconstruyas ni crees páginas nuevas.", "Reanudar").Count == 0 && Later("No crees páginas nuevas.").Count == 0
            && Later("Reanudar").Count == 5 && Later("No crees páginas nuevas.", "faltan páginas como hogar.html").Count == 5 && Later("Cambia el logo, no se ve").Count == 5,
            "la estructura deja de reclamarse si el usuario dice que no se creen más páginas");
        require(string.Join("|", TaskBrief.Missing([new() { Content = tree }], Path.Combine(project, "sitio"))) == "hogar.html|assets/images/|assets/images/logo.svg|assets/fonts/|README.md", "sabe qué falta de esa estructura en el disco");
        var structured = new TaskConversation { WorkspacePath = project, Messages = [new() { Content = tree }] };
        var builder = new FixtureModel(new Queue<string>([Tool("workspace_write_file", new { path = "index.html", content = "<h1>Hola</h1>" }), Turn(new { content = "Listo." }), Turn(new { content = "Listo." }), Turn(new { content = "Listo." }), Turn(new { content = "Listo." })]));
        await new AgentEngine(new ChatCompletionClient(new HttpClient(builder)), native, journal).ExecuteAsync(new AgentRun(structured.Id, tree, RunProfile.From(state)), structured, state, false,
            (_, _) => Task.FromResult(true), () => Task.CompletedTask, _ => { }, CancellationToken.None);
        require(builder.RequestBodies[0].Contains("hogar.html, assets/") && structured.Messages.Count(m => m.IsInternal && m.Content.Contains("no existen en el disco: hogar.html")) == 1, "recuerda en cada paso lo que falta de la estructura y no termina sin revisarla");
        // ---------- Narrador: una voz en línea que falla descansa, y Azure recibe una petición válida
        var clock = DateTimeOffset.Now;
        var rest = new OnlineVoiceRest(() => clock);
        rest.Failed("gemini", new HttpRequestException("cuota", null, System.Net.HttpStatusCode.TooManyRequests));
        rest.Failed("azure", new TimeoutException());
        var bothRest = rest.IsResting("gemini") && rest.IsResting("azure") && !rest.IsResting("google");
        clock = clock.AddMinutes(6);
        var networkBack = rest.IsResting("gemini") && !rest.IsResting("azure");
        rest.Clear();
        require(bothRest && networkBack && !rest.IsResting("gemini"), "una voz en línea que falla no se reintenta en cada frase");
        var voiceServer = new VoiceServer();
        var spoken = await AzureSpeech.SynthesizeAsync("Tú & yo <hola>\u0001", "clave-prueba", "East US", "es-MX-DaliaNeural", new HttpClient(voiceServer));
        var badRegion = false;
        try { await AzureSpeech.SynthesizeAsync("hola", "clave-prueba", "malo.example/x", AzureSpeech.DefaultVoice, new HttpClient(voiceServer)); }
        catch (InvalidOperationException) { badRegion = true; }
        require(spoken.Length == 100 && badRegion && voiceServer.Requests.Count == 1 && voiceServer.Requests[0].Url == "https://eastus.tts.speech.microsoft.com/cognitiveservices/v1"
            && System.Xml.Linq.XDocument.Parse(voiceServer.Requests[0].Body).Root!.Value == "Tú & yo <hola>" && voiceServer.Requests[0].Body.Contains("es-MX-DaliaNeural"), "la voz de Azure (Jorge y Dalia) envía texto válido y solo a Microsoft");
        // ---------- Voces locales: una descarga alterada no se instala
        var voicesRefused = 0;
        foreach (var voice in LocalSpeech.Voices)
        {
            try { await LocalSpeech.InstallAsync(voice, http: new HttpClient(new FakeDownload())); }
            catch (InvalidDataException) { voicesRefused++; }
        }
        require(voicesRefused == 2 && !LocalSpeech.Voices.Any(LocalSpeech.IsInstalled) && !Directory.EnumerateFiles(LocalSpeech.Root, "*", SearchOption.AllDirectories).Any(), "una descarga de voz que no coincide con la original se descarta");
        var dictationRefused = false;
        try { await LocalSpeech.InstallAsync(LocalSpeech.Dictation, http: new HttpClient(new FakeDownload())); } catch (InvalidDataException) { dictationRefused = true; }
        require(dictationRefused && !LocalSpeech.IsInstalled(LocalSpeech.Dictation), "una descarga del dictado que no coincide con la original se descarta");
        // ---------- Dictado: separa frases por pausas aunque haya ruido de fondo o el micrófono esté bajo
        List<float[]> Split(float voice, float noise, params (double Seconds, bool Speech)[] parts)
        {
            var random = new Random(7);
            var audio = parts.SelectMany(part => Enumerable.Range(0, (int)(part.Seconds * SpeechToText.SampleRate)).Select(i =>
                (float)(noise * (random.NextDouble() * 2 - 1) + (part.Speech ? voice * Math.Sin(i * 0.08) * (0.6 + 0.4 * Math.Sin(i * 0.0015)) : 0)))).ToArray();
            var splitter = new PhraseSplitter();
            var phrases = audio.Chunk(1_600).SelectMany(chunk => splitter.Add(chunk)).ToList();
            if (splitter.Finish() is { } last) phrases.Add(last);
            return phrases;
        }
        (double, bool)[] talk = [(1, false), (2, true), (1.5, false), (0.6, true), (0.4, false), (1, true), (1.2, false), (1, true)];
        require(Split(0.3f, 0.002f, talk).Count == 3 && Split(0.012f, 0.0005f, talk).Count == 3 && Split(0.3f, 0.03f, talk).Count == 3
            && Split(0, 0.002f, (5, false)).Count == 0 && Split(0, 0, (5, false)).Count == 0 && Split(0.3f, 0.002f, (1, false), (0.05, true), (2, false)).Count == 0
            && Split(0.3f, 0.002f, (1, false), (60, true)) is { Count: 3 } endless && endless.All(p => p.Length <= 28 * SpeechToText.SampleRate), "el dictado separa las frases por pausas y descarta ruidos y silencios");
        require(SpeechToText.Name().Replace("Mexora, continúa. Next hora, para. Mixora", "Nexora") == "Nexora, continúa. Nexora, para. Nexora" && !SpeechToText.Name().IsMatch("La próxima hora mejora"), "el dictado escribe bien el nombre de Nexora");
        // Ruido que sube y baja sin parar: antes no se detectaba la pausa y todo quedaba en una sola frase.
        var uneven = new PhraseSplitter();
        var gust = new Random(3);
        var windy = Enumerable.Range(0, 8 * SpeechToText.SampleRate).Select(i => (float)(0.02 * (gust.NextDouble() * 2 - 1) * (0.15 + 1.5 * Math.Pow(Math.Sin(i * 0.0004), 2))
            + (i is > 20_000 and < 60_000 ? 0.1 * Math.Sin(i * 0.08) : 0))).ToArray();
        require(windy.Chunk(1_600).SelectMany(chunk => uneven.Add(chunk)).Any(p => p.Length is > 40_000 and < 75_000), "el dictado detecta la pausa aunque el ruido de fondo suba y baje");
        // ---------- Un resumen del historial copiado por el modelo no se guarda como archivo
        var wholePage = "<!DOCTYPE html>\n<title>Privacidad</title>\n" + string.Concat(Enumerable.Repeat("<p>Texto de la política.</p>\n", 300)) + "</html>";
        string Copied(string path) => JsonDocument.Parse(AgentEngine.ClipArguments(JsonSerializer.Serialize(new { path, content = wholePage }), 2_000)).RootElement.GetProperty("content").GetString()!;
        var cutWrite = await Call("workspace_write_file", new { path = "privacidad.html", content = Copied("privacidad.html") });
        var notCreated = !File.Exists(Path.Combine(project, "privacidad.html"));
        await Call("workspace_write_file", new { path = "privacidad.html", content = wholePage });
        var cutOver = await Call("workspace_write_file", new { path = "privacidad.html", content = Copied("privacidad.html") });
        var cutEdit = await Call("workspace_edit_file", new { path = "privacidad.html", old_text = "</html>", new_text = Copied("x") });
        require(cutWrite.Text.Contains("NO se guardó privacidad.html") && notCreated && cutOver.Text.StartsWith("Error") && cutEdit.Text.StartsWith("Error") && Get("privacidad.html") == wholePage,
            "un archivo con contenido recortado del historial no se guarda");
        Put("cortada.html", Copied("cortada.html"));
        var cutRead = await Call("workspace_read_file", new { path = "cortada.html" });
        var marker = Get("cortada.html")[Get("cortada.html").IndexOf('…')..];
        await Call("workspace_edit_file", new { path = "cortada.html", old_text = marker, new_text = "</html>" });
        require(cutRead.Text.Contains("INCOMPLETO en el disco") && Get("cortada.html").EndsWith("</html>") && !Get("cortada.html").Contains("omitidos"), "un archivo ya cortado se señala al leerlo y se puede reparar");
        var heredoc = await new AgentToolService(native.Desktop).ExecuteAsync(new() { Function = new() { Name = "terminal_run", Arguments = JsonSerializer.Serialize(new { command = "echo " + marker + " > x.html" }) } }, state, (_, _) => Task.FromResult(true), CancellationToken.None);
        await Call("workspace_write_file", new { path = "aviso.md", content = "Nexora muestra «caracteres omitidos del historial» al resumir." });
        require(heredoc.Text.Contains("NO ejecutada") && File.Exists(Path.Combine(project, "aviso.md")), "la consola tampoco escribe contenido recortado, y mencionar la frase no molesta");
        // ---------- Motor: los pasos se hacen en orden
        object[] Jumped(string first) => [new { text = "Corregir modo claro", status = first }, new { text = "Crear páginas", status = "in_progress" }, new { text = "Entregar", status = "pending" }];
        var jumping = new TaskConversation { WorkspacePath = project, Messages = [new() { Content = "Haz la lista" }] };
        var jumpTools = new AgentToolService(native.Desktop);
        jumpTools.Extensions.Add(new SessionTools());
        await new AgentEngine(new ChatCompletionClient(new HttpClient(new FixtureModel(new Queue<string>([Tool("todo_write", new { items = Jumped("pending") }), Tool("todo_write", new { items = Jumped("pending") }),
            Tool("todo_write", new { items = Jumped("completed") }), .. Enumerable.Repeat(Turn(new { content = "Listo." }), 6)])))), jumpTools, journal).ExecuteAsync(new AgentRun(jumping.Id, "Haz la lista", RunProfile.From(state)), jumping, state, false,
            (_, _) => Task.FromResult(true), () => Task.CompletedTask, _ => { }, CancellationToken.None);
        var jumpNotes = jumping.Messages.Where(m => m.IsInternal && m.Content.Contains("Has dejado atrás")).ToList();
        require(jumpNotes.Count == 1 && jumpNotes[0].Content.Contains("sin empezarlos: Corregir modo claro.") && TaskBrief.Skipped("☑ a\n▶ b\n☐ c").Count == 0, "avisa una vez si el modelo se salta un paso de su lista");
        // ---------- Motor: un paso no cuenta como hecho si no cambió nada
        object[] Fixes(string first, string second, string third) => [new { text = "Corregir botones sin CSS", status = first }, new { text = "Quitar enlaces rotos", status = second }, new { text = "Revisar el resultado", status = third }];
        async Task<(TaskConversation Thread, FixtureModel Model)> Work(string request, params string[] turns)
        {
            var thread = new TaskConversation { WorkspacePath = project, Messages = [new() { Content = request }] };
            var model = new FixtureModel(new Queue<string>([.. turns, .. Enumerable.Repeat(Turn(new { content = "Listo." }), 6)]));
            await new AgentEngine(new ChatCompletionClient(new HttpClient(model)), jumpTools, journal).ExecuteAsync(new AgentRun(thread.Id, request, RunProfile.From(state)), thread, state, false,
                (_, _) => Task.FromResult(true), () => Task.CompletedTask, _ => { }, CancellationToken.None);
            return (thread, model);
        }
        var (claimed, _) = await Work("Arregla la web",
            Tool("todo_write", new { items = Fixes("in_progress", "pending", "pending") }),
            Tool("todo_write", new { items = Fixes("completed", "completed", "in_progress") }),
            Tool("workspace_write_file", new { path = "botones.css", content = ".btn{color:#fff}" }),
            Tool("todo_write", new { items = Fixes("completed", "completed", "completed") }));
        var claimedLists = claimed.Messages.Where(m => m.ToolName == "todo_write").ToList();
        require(claimedLists[1].Content.Contains("☐ Corregir botones sin CSS") && claimedLists[1].Content.Contains("☐ Quitar enlaces rotos") && claimedLists[1].Content.Contains("▶ Revisar el resultado")
            && claimed.Messages.Count(m => m.IsInternal && m.Content.Contains("no has cambiado ningún archivo") && m.Content.Contains("Corregir botones sin CSS; Quitar enlaces rotos")) == 1, "un arreglo marcado sin cambiar ningún archivo vuelve a pendiente y se avisa");
        require(claimedLists[2].Content.Split('☑').Length == 4, "tras cambiar el archivo, los pasos se aceptan como hechos");
        var (insisted, _) = await Work("Arregla la web", Tool("todo_write", new { items = Fixes("in_progress", "pending", "pending") }),
            Tool("todo_write", new { items = Fixes("completed", "pending", "pending") }), Tool("todo_write", new { intro = "Ya estaba.", items = Fixes("completed", "pending", "pending") }), Tool("todo_write", new { intro = "Ya estaba bien.", items = Fixes("completed", "pending", "pending") }));
        require(insisted.Messages.Where(m => m.ToolName == "todo_write").Select(m => m.Content.Contains("☑ Corregir botones")).SequenceEqual([false, false, false, true]), "un paso que ya estaba bien no bloquea la lista: se avisa dos veces como mucho");
        require(TaskBrief.NewlyDone("☑ Corregir footer\n▶ Corregir footer index\n☐ Revisar", "☑ Corregir footer\n▶ Corregir footer index\n☑ Revisar").Count == 0
            && TaskBrief.NewlyDone("▶ Corregir el pie de página", "☑ Corregido el pie de página").Count == 1 && TaskBrief.NewlyDone(null, "☑ Corregir a").Count == 0 && !TaskBrief.IsChangeStep("Repetir check hasta cero fallos"), "solo se comprueban los pasos de cambio que estaban abiertos");
        // Caso real: marcó la cabecera de cuatro páginas tras cambiar solo un CSS.
        object[] Header(string header, string footer) => [new { text = "Copiar cabecera y pie de contacto a 4 páginas", status = header }, new { text = "Corregir contraste de botones", status = footer }];
        var (partial, _) = await Work("Arregla la web", Tool("todo_write", new { items = Header("in_progress", "pending") }),
            Tool("workspace_write_file", new { path = "estilo.css", content = ".pie{color:#fff}" }), Tool("todo_write", new { items = Header("completed", "completed") }));
        var partialList = partial.Messages.Last(m => m.ToolName == "todo_write").Content;
        require(partialList.Contains("☐ Copiar cabecera") && partialList.Contains("☑ Corregir contraste") && partial.Messages.Count(m => m.IsInternal && m.Content.Contains("solo has cambiado estilo.css")) == 1, "cambiar solo un CSS no da por hecha la cabecera de cuatro páginas");
        string[] four = ["a.html", "b.html", "c.html", "d.html"];
        require(TaskBrief.Covers("Copiar cabecera a 4 páginas", ["d.html"], four) && !TaskBrief.Covers("Copiar cabecera a 4 páginas", ["b.html"], ["a.html", "b.html"]) && TaskBrief.Covers("Rellenar footer en 4 páginas", ["js/components.js"], ["js/components.js"])
            && !TaskBrief.Covers("Corregir robots.txt", ["index.html"], ["index.html"]) && TaskBrief.Covers("Corregir sitemap en robots.txt", [@"web\robots.txt"], [@"web\robots.txt"]) && TaskBrief.Covers("Corregir contraste en 4 páginas", ["a.css"], ["a.css"])
            && TaskBrief.Covers("Cargar animations.js en contacto", ["contacto.html"], ["contacto.html"]), "cada paso se contrasta con los archivos que le tocan");
        require(TaskBrief.WaitingChange("☑ a\n☐ Corregir contraste\n▶ Rellenar footer vacío") == "Rellenar footer vacío" && TaskBrief.WaitingChange("▶ Repetir check\n☐ Corregir contraste") == "Corregir contraste" && TaskBrief.WaitingChange("▶ Revisar la web") is null, "el aviso señala el paso en curso");
        require(new[] { "Reauda", "reanudar", "Reanuda", "retoma", "continua" }.All(text => TaskBrief.RequestStep(text) is null) && TaskBrief.RequestStep("Cambia el logo") is not null, "«reanudar» sigue con la lista sin añadirse como paso");
        // ---------- Motor: un corte de conexión se reintenta y no abandona el trabajo
        var dropped = new TaskConversation { WorkspacePath = project, Messages = [new() { Content = "Explica la web" }] };
        var droppedRun = new AgentRun(dropped.Id, "Explica la web", RunProfile.From(state));
        var flaky = new FlakyModel(1, new HttpRequestException("Error while copying content to a stream.", new IOException("cortada")), Turn(new { content = "Listo." }));
        await new AgentEngine(new ChatCompletionClient(new HttpClient(flaky)), jumpTools, journal).ExecuteAsync(droppedRun, dropped, state, false,
            (_, _) => Task.FromResult(true), () => Task.CompletedTask, _ => { }, CancellationToken.None);
        require(droppedRun.Status == "answered" && flaky.Calls == 2 && dropped.Messages[^1].Content == "Listo.", "si se corta la conexión con el modelo se reintenta");
        // ---------- Motor: una respuesta a medias no es la respuesta final
        static string Piece(string text) => "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } }) + "\n\n";
        static string Finish(string reason) => "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta = new { }, finish_reason = reason } } }) + "\n\ndata: [DONE]\n\n";
        static string HalfCall(string? arguments, string end) => "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta = new { tool_calls = new[] { new { index = 0, id = "c1", function = new { name = "todo_write", arguments } } } } } } }) + "\n\n" + end;
        async Task<(AgentRun Run, TaskConversation Thread, int Calls)> Streaming(params (string Body, bool Broken)[] replies)
        {
            var thread = new TaskConversation { WorkspacePath = project, Messages = [new() { Content = "Explica la web" }] };
            var streamRun = new AgentRun(thread.Id, "Explica la web", RunProfile.From(state));
            var server = new StreamModel(replies);
            await new AgentEngine(new ChatCompletionClient(new HttpClient(server)), jumpTools, journal).ExecuteAsync(streamRun, thread, state, false,
                (_, _) => Task.FromResult(true), () => Task.CompletedTask, _ => { }, CancellationToken.None);
            return (streamRun, thread, server.Calls);
        }
        var whole = (Piece("Respuesta entera.") + Finish("stop"), false);
        foreach (var (what, first) in new[] { ("se corta la conexión", (Piece("La web tiene"), true)), ("el servidor cierra sin terminar", (Piece("La web tiene"), false)), ("se alcanza el límite de tokens", (Piece("La web tiene") + Finish("length"), false)) })
        {
            var cutTurn = await Streaming(first, whole);
            require(cutTurn.Run.Status == "answered" && cutTurn.Calls == 2 && cutTurn.Thread.Messages[^1].Content == "Respuesta entera." && cutTurn.Thread.Messages.Any(m => m.Content == "La web tiene")
                && cutTurn.Thread.Messages.Count(m => m.IsInternal && m.Content.Contains("se cortó antes de terminar")) == 1, $"si {what} a mitad de la respuesta, el modelo la termina");
        }
        var alwaysCut = await Streaming((Piece("La web tiene") + Finish("length"), false));
        require(alwaysCut.Run.Status == "paused" && alwaysCut.Calls == 4 && alwaysCut.Thread.Messages[^1].Content.Contains("incompleta"), "si siempre se corta, se pausa y se dice; no se da por terminado");
        foreach (var unfinished in new[] { HalfCall("{\"items\":[{", ""), HalfCall("", "") })
        {
            var halfCall = await Streaming((unfinished, false), whole);
            require(halfCall.Run.Status == "answered" && halfCall.Calls == 2 && !halfCall.Thread.Messages.Any(m => m.Role == "tool"), "una herramienta que llegó a medias no se ejecuta y se vuelve a pedir");
        }
        var plain = await Streaming(whole);
        require(plain.Run.Status == "answered" && plain.Calls == 1, "una respuesta completa no se repite");
        // ---------- Un comando que cambia archivos también obliga a comprobar
        Put("consola/pagina.html", "<p>uno</p>");
        var consoleTools = new AgentToolService(native.Desktop);
        consoleTools.Extensions.Add(new TerminalTool());
        async Task<ToolExecution> RunConsole(string command) => await consoleTools.ExecuteAsync(new() { Function = new() { Name = "terminal_run", Arguments = JsonSerializer.Serialize(new { command, shell = "cmd" }) } }, state, (_, _) => Task.FromResult(true), CancellationToken.None);
        var touchedByConsole = await RunConsole("echo ^<p^>dos^</p^>> consola\\pagina.html");
        var untouched = await RunConsole("dir consola");
        require(touchedByConsole.Changed && touchedByConsole.Touched!.Single().Replace('\\', '/') == "consola/pagina.html" && !untouched.Changed, "un comando que modifica archivos cuenta como cambio; uno que solo mira, no");
        // ---------- Conversaciones largas: menos escrituras y sin restos de lo borrado
        var writes = 0;
        var longTalk = new TaskConversation();
        using (var saver = new NexoraAI.Data.ThreadSaver(_ => { writes++; return 5_000_000; }, waitMilliseconds: 300))
        {
            for (var i = 0; i < 20; i++) saver.Save(longTalk);
            require(writes == 1, "en un hilo largo los guardados seguidos se agrupan");
            await Task.Delay(700);
            require(writes == 2, "los cambios agrupados se guardan solos a los pocos segundos");
            saver.Save(longTalk); saver.Save(longTalk);
        }
        require(writes is 3 or 4, "al terminar no queda nada sin guardar");
        writes = 0;
        using (var saver = new NexoraAI.Data.ThreadSaver(_ => { writes++; return 1_000; })) for (var i = 0; i < 5; i++) saver.Save(longTalk);
        require(writes == 5, "un hilo corto se guarda en cada mensaje");
        var store = Path.Combine(dir, "base-compacta");
        var database = new NexoraAI.Data.AppDatabase(store);
        var survivor = new TaskConversation { Id = "queda", Messages = [new() { Content = "se conserva" }] };
        database.SaveThread("p", survivor);
        database.SaveThread("p", new TaskConversation { Id = "fuera", Messages = [.. Enumerable.Range(0, 800).Select(_ => new ConversationMessage { Content = "TEXTOBORRADO" + new string('x', 3_000) })] });
        var bulky = new FileInfo(Path.Combine(store, "nexora.db")).Length;
        database.DeleteThread("fuera");
        var slim = Directory.GetFiles(store, "nexora.db*").Sum(file => new FileInfo(file).Length);
        require(bulky > 1_000_000 && slim < 200_000 && !Directory.GetFiles(store, "nexora.db*").Any(file => System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(file)).Contains("TEXTOBORRADO")) && database.LoadThread("queda")!.Messages[0].Content == "se conserva",
            "borrar una conversación libera el espacio, no deja restos y conserva las demás");
        // ---------- Aviso de versión nueva
        static string Release(string tag, string url) => JsonSerializer.Serialize(new { tag_name = tag, assets = new[] { new { browser_download_url = url } } });
        const string setup = "https://github.com/trinidadretm-debug/Nexora-AI/releases/download/v1.10.0/NexoraAI-Setup-1.10.0-x64.exe";
        require(AppUpdate.Parse(Release("v1.10.0", setup), "1.9.9") is { Version: "1.10.0", Download: setup } && AppUpdate.Parse(Release("v1.10.0", setup), "1.10.0") is null && AppUpdate.Parse(Release("v1.5.0", setup), "1.10.0") is null
            && AppUpdate.Parse(Release("v2.0.0", "https://otro.test/NexoraAI-x64.exe"), "1.0.0")!.Download == "https://github.com/trinidadretm-debug/Nexora-AI/releases/tag/v2.0.0" && AppUpdate.Parse("{}", "1.0.0") is null, "avisa solo de versiones más nuevas y solo ofrece descargas de este repositorio");
        // ---------- Razonamiento en modelos locales
        async Task<List<string>> Asked(string level, bool rejects)
        {
            var picky = new PickyModel(rejects, Turn(new { content = "ok" }));
            var client = new ChatCompletionClient(new HttpClient(picky));
            var local = new AppState { ProviderId = "ollama", Model = "local", Reasoning = level };
            for (var i = 0; i < 2; i++) require((await client.CompleteTurnAsync(local, [new() { Content = "hola" }], null, CancellationToken.None)).Content == "ok", "el modelo local responde con razonamiento " + level);
            return picky.Bodies;
        }
        var lowEffort = await Asked("low", false);
        var declined = await Asked("low", true);
        var deepEffort = await Asked("deep", false);
        require(lowEffort.Count == 2 && lowEffort.All(body => body.Contains("\"reasoning_effort\":\"low\"")) && !deepEffort.Any(body => body.Contains("reasoning_effort")), "«bajo» llega al modelo local; los demás niveles usan el suyo");
        require(declined.Count == 3 && declined[0].Contains("reasoning_effort") && !declined[1].Contains("reasoning_effort") && !declined[2].Contains("reasoning_effort"), "si la plantilla no lo admite, se repite sin él y no se vuelve a enviar");
        // ---------- Reanudar solo tras cerrarse a mitad del trabajo
        var cut = new InterruptedRun { ThreadId = "h", Model = "auto", Messages = 10, Attempts = 2 };
        require(cut.NextAttempt(40) == 1 && cut.NextAttempt(12) == 3 && new InterruptedRun { Messages = 10, Attempts = 3 }.NextAttempt(12) > InterruptedRun.MaxAttempts,
            "si el trabajo avanza se retoma siempre; si se cierra en el mismo punto, se deja de intentar");
        var savedState = System.Text.Json.JsonSerializer.Deserialize<AppState>(System.Text.Json.JsonSerializer.Serialize(new AppState { Running = cut, WaitingPrompts = [new() { Text = "después", Files = ["a.txt"] }] }))!;
        require(savedState.Running is { ThreadId: "h", Attempts: 2 } && savedState.WaitingPrompts.Single() is { Text: "después" } waiting && waiting.Files.Single() == "a.txt", "el trabajo en curso y la cola se guardan");
        var cutThread = new TaskConversation { WorkspacePath = project, Messages = [new() { Content = "Explica la web" }, new() { Content = "Reanudar" }] };
        var cutRun = new AgentRun(cutThread.Id, "Reanudar", RunProfile.From(state)) { PendingTool = "workspace_edit_file" };
        await new AgentEngine(new ChatCompletionClient(new HttpClient(new FlakyModel(0, new IOException(), Turn(new { content = "Hecho." })))), jumpTools, journal).ExecuteAsync(cutRun, cutThread, state, true,
            (_, _) => Task.FromResult(true), () => Task.CompletedTask, _ => { }, CancellationToken.None);
        require(cutThread.Messages[2] is { IsInternal: true } told && told.Content.Contains("servidores") && told.Content.Contains("workspace_edit_file"), "al retomar, el modelo sabe qué quedó a medias y que sus servidores se cerraron");
        // ---------- Motor: leer sin parar no es avanzar
        var (idleThread, _) = await Work("Arregla la web", [Tool("todo_write", new { items = Fixes("in_progress", "pending", "pending") }), .. Enumerable.Range(0, 12).Select(i => Tool("workspace_search", new { query = "botón " + i }))]);
        var (asker, _) = await Work("Explica la web", [.. Enumerable.Range(0, 14).Select(i => Tool("workspace_search", new { query = "botón " + i }))]);
        require(idleThread.Messages.Count(m => m.IsInternal && m.Content.Contains("rondas sin cambiar nada") && m.Content.Contains("«Corregir botones sin CSS» sigue sin hacer")) == 1
            && !asker.Messages.Any(m => m.Content.Contains("rondas sin cambiar nada")), "si solo lee y hay un arreglo pendiente se le pide que edite; en una consulta no");
        // ---------- Motor: comprobar sin parar tampoco
        var (checkingThread, _) = await Work("Revisa la web", [Tool("todo_write", new { items = new[] { new { text = "Verificar carrusel", status = "in_progress" }, new { text = "panel_browser check final", status = "pending" } } }), .. Enumerable.Range(0, 15).Select(i => Tool("workspace_search", new { query = "carrusel " + i }))]);
        require(checkingThread.Messages.Count(m => m.IsInternal && m.Content.Contains("rondas comprobando sin cerrar") && m.Content.Contains("panel_browser check final")) == 1
            && !checkingThread.Messages.Any(m => m.Content.Contains("rondas sin cambiar nada")), "si solo queda comprobar se le pide cerrar los pasos, no editar archivos");
        // ---------- Motor: borrar una captura temporal no obliga a repetir la revisión
        jumpTools.Extensions.Add(new CodeTools());
        Put(".playwright-mcp/hero-foto.png", "x");
        Put("captura-suelta.png", "x");
        Put("portada-usada.png", "x");
        Put("usa-portada.css", ".portada{background:url(portada-usada.png)}");
        async Task<(bool Changed, bool Asked)> Removing(string path)
        {
            var (thread, _) = await Work("Limpia la carpeta", Tool("fs_manage", new { action = "delete", path }));
            var done = thread.Messages.Single(m => m.ToolName == "fs_manage");
            require(done.Content.StartsWith("Hecho:") && !File.Exists(Path.Combine(project, path)), "se borra " + path);
            return (done.ToolChanged, thread.Messages.Any(m => m.IsInternal && m.Content.Contains("falta una comprobación satisfactoria")));
        }
        require(await Removing(".playwright-mcp/hero-foto.png") == (false, false) && await Removing("captura-suelta.png") == (false, false),
            "borrar una captura temporal no pide repetir la comprobación");
        require(await Removing("portada-usada.png") == (true, true) && await Removing("usa-portada.css") == (true, true), "borrar un archivo que la web usa sí la pide");
        // ---------- Motor: encargos grandes por etapas
        Put("etapas/app.js", "const etapa = 1;");
        require(TaskBrief.IsLarge("Desarrolla una página web completa." + new string('a', 2_600)) && TaskBrief.IsLarge("mi-web/\n" + string.Concat(Enumerable.Range(1, 9).Select(i => $"├── pagina{i}.html\n")))
            && !TaskBrief.IsLarge("Crea una función que sume") && !TaskBrief.IsLarge(new string('x', 5_000)), "reconoce los encargos grandes");
        // Proveedor local sin límite conocido: el resumen normal salta a los 60.000 caracteres y, al cerrar una etapa, a los 15.000.
        var stageState = new AppState { WorkspacePath = project, PermissionMode = "full", ProviderId = "ollama", Model = "local", GuardrailsEnabled = false };
        var stageTools = new AgentToolService(native.Desktop);
        stageTools.Extensions.AddRange([new StagePlan(), new SessionTools()]);
        var bigOrder = "Desarrolla una web completa con portada y contacto. " + new string('z', 3_000) + " FIN-DEL-ENCARGO";
        var stages = new TaskConversation { WorkspacePath = project, Messages = [new() { Content = bigOrder }] };
        var stageModel = new FixtureModel(new Queue<string>([
            Tool("plan_add", new { items = new[] { "Portada", "Contacto" } }),
            Tool("workspace_write_file", new { path = "etapas/portada.html", content = "<h1>Portada</h1>" + string.Concat(Enumerable.Repeat("texto ", 4_000)) }),
            Tool("terminal_run", new { command = "echo x" }), .. Enumerable.Repeat(Turn(new { content = "Portada lista." }), 20)]));
        await new AgentEngine(new ChatCompletionClient(new HttpClient(stageModel)), stageTools, journal).ExecuteAsync(new AgentRun(stages.Id, bigOrder, RunProfile.From(stageState)), stages, stageState, false,
            (_, _) => Task.FromResult(true), () => Task.CompletedTask, _ => { }, CancellationToken.None);
        if (Environment.GetEnvironmentVariable("NEXORA_TRACE") == "1")
            foreach (var m in stages.Messages) Console.WriteLine($"  {m.Role}{(m.IsInternal ? "*" : "")} {m.ToolName} {m.Content[..Math.Min(150, m.Content.Length)].ReplaceLineEndings(" ")}");
        require(stageModel.RequestBodies[1].Contains("Etapa actual: ") && stageModel.RequestBodies[1].Contains("Portada") && stages.Messages.Any(m => m.IsInternal && m.Content.Contains("quedan 2 etapas")), "un encargo grande se divide en etapas y no termina con etapas abiertas");

        // La segunda parte empieza de cero, como tras cerrar Nexora, y cierra las dos etapas.
        var stagesAgain = JsonSerializer.Deserialize<TaskConversation>(JsonSerializer.Serialize(stages))!;
        for (var i = 0; i < 60; i++) stagesAgain.Messages.Add(new() { Role = "assistant", Content = $"Relleno {i} " + new string('y', 150) });
        stagesAgain.Messages.Add(new() { Content = "continúa" });
        var finishing = new FixtureModel(new Queue<string>([
            Tool("workspace_run_check", new { check = "node check" }), Tool("plan_complete", new { id = "1" }), Turn(new { content = "Resumen: la portada está HECHA y falta contacto." }),
            Tool("workspace_run_check", new { check = "node check" }), Tool("plan_complete", new { id = "2" }), .. Enumerable.Repeat(Turn(new { content = "Todo terminado." }), 20)]));
        var finishRun = new AgentRun(stagesAgain.Id, "continúa", RunProfile.From(stageState));
        await new AgentEngine(new ChatCompletionClient(new HttpClient(finishing)), stageTools, journal).ExecuteAsync(finishRun, stagesAgain, stageState, false,
            (_, _) => Task.FromResult(true), () => Task.CompletedTask, _ => { }, CancellationToken.None);
        if (Environment.GetEnvironmentVariable("NEXORA_TRACE") == "1")
            foreach (var m in stagesAgain.Messages.SkipWhile(m => m.Content != "continúa")) Console.WriteLine($"  {m.Role}{(m.IsInternal ? "*" : "")} {m.ToolName} {m.Content[..Math.Min(150, m.Content.Length)].ReplaceLineEndings(" ")}");
        var afterStage = finishing.RequestBodies.ElementAtOrDefault(3) ?? string.Empty;
        require(finishing.RequestBodies[0].Contains("FIN-DEL-ENCARGO") && finishing.RequestBodies[0].Contains("Etapa actual: "), "«continúa» retoma la etapa pendiente con el encargo completo");
        require(stagesAgain.Summary?.StartsWith("Resumen: la portada") == true && afterStage.Contains("FIN-DEL-ENCARGO") && afterStage.Contains("Contacto") && afterStage.Length < finishing.RequestBodies[0].Length, "al cerrar una etapa se despeja el contexto y la siguiente conserva el encargo");
        require(TaskBrief.OpenPhases(TaskBrief.LastPlan(stagesAgain.Messages)!.Content).Count == 0 && stagesAgain.Messages[^1].Content == "Todo terminado.", "termina cuando todas las etapas están cerradas");
        Put("web/js/app.js", "const claveUnica = 1;");
        require((await Call("fs_regex_search", new { pattern = "claveUnica", glob = "web/js/app.js" })).Text.Contains("app.js") && (await Call("fs_regex_search", new { pattern = "claveUnica", glob = "*.{html,js}" })).Text.Contains("app.js")
            && (await Call("fs_regex_search", new { pattern = "claveUnica", directory = "web", glob = "js/*.js" })).Text.Contains("app.js"), "la búsqueda admite filtros con carpetas y varias extensiones");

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
            var file = await Call("file_download", new { url = "https://raw.githubusercontent.com/github/gitignore/main/Node.gitignore", path = "bajado/node.txt" });
            require(!file.Failed && File.Exists(Path.Combine(project, "bajado", "node.txt")), "file_download guarda un archivo real: " + file.Text);
            var packages = await Call("app_install", new { action = "search", query = "jq" });
            require(packages.Text.Contains("jqlang.jq"), "app_install encuentra programas con winget");
            var search = await Call("web_search", new { query = "WinUI 3 documentation" });
            require(!search.Failed && search.Text.Contains("http"), "web_search devuelve resultados reales: " + search.Text[..Math.Min(200, search.Text.Length)]);
        }
    }

    /// <summary>Prueba real: mueve el ratón y escribe en una ventana propia y en una consola durante unos segundos.</summary>
    private static async Task LiveDesktopAsync(string dir, AgentToolService native, AppState state, Action<bool, string> require)
    {
        var result = Path.Combine(dir, "ventana.txt");
        var typed = Path.Combine(dir, "consola.txt");
        var titles = new List<string>();
        Task<ToolExecution> Call(string name, object args) => native.ExecuteAsync(new() { Id = "x", Function = new() { Name = name, Arguments = JsonSerializer.Serialize(args) } }, state,
            (title, _) => { titles.Add(title); return Task.FromResult(!title.StartsWith("guardrail:")); }, CancellationToken.None);
        using var window = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, ["--ventana-prueba", result]) { UseShellExecute = false })!;
        try
        {
            string? id = null;
            for (var i = 0; i < 40 && id is null; i++)
            {
                await Task.Delay(250);
                using var list = JsonDocument.Parse((await Call("computer_list_windows", new { })).Text);
                id = list.RootElement.EnumerateArray().FirstOrDefault(w => w.GetProperty("Title").GetString() == "Prueba Nexora") is { ValueKind: JsonValueKind.Object } found ? found.GetProperty("Id").GetString() : null;
            }
            require(id is not null, "computer_list_windows encuentra la ventana de prueba");
            var shot = await Call("computer_screenshot", new { window_id = id });
            require(shot.Images is { Count: 1 }, "computer_screenshot captura la ventana: " + shot.Text);
            (int X, int Y) Center(System.Drawing.Color color)
            {
                using var image = new System.Drawing.Bitmap(shot.Images![0]);
                long x = 0, y = 0, n = 0;
                for (var j = 0; j < image.Height; j += 2)
                    for (var i = 0; i < image.Width; i += 2)
                        if (image.GetPixel(i, j) is var p && Math.Abs(p.R - color.R) + Math.Abs(p.G - color.G) + Math.Abs(p.B - color.B) < 40) { x += i; y += j; n++; }
                return n == 0 ? (-1, -1) : ((int)(x / n), (int)(y / n));
            }
            var box = Center(System.Drawing.Color.Yellow);
            var button = Center(System.Drawing.Color.Lime);
            require(box.X > 0 && button.X > 0, "la captura muestra el campo y el botón");
            GetCursorPos(out var mine);
            var first = await Call("computer_mouse", new { action = "click", x = box.X, y = box.Y });
            GetCursorPos(out var after);
            require(Math.Abs(mine.X - after.X) <= 1 && Math.Abs(mine.Y - after.Y) <= 1, $"tras el clic, el ratón del usuario vuelve a su sitio ({mine} → {after}; {first.Text})");
            var write = await Call("computer_keyboard", new { text = "sobra" });
            await Call("computer_keyboard", new { keys = "ctrl+a" });
            await Call("computer_keyboard", new { text = "Añade 3 € ✓" });
            // Se apunta al botón sobre una ampliación: comprueba la conversión de coordenadas con zoom.
            var whole = shot;
            shot = await Call("computer_screenshot", new { zoom = new[] { button.X - 60, button.Y - 25, 120, 50 } });
            require(shot.Images is { Count: 1 }, "zoom amplía una zona de la captura: " + shot.Text);
            button = Center(System.Drawing.Color.Lime);
            File.Delete(whole.Images![0]);
            var click = await Call("computer_mouse", new { action = "click", x = button.X, y = button.Y });
            if (Environment.GetEnvironmentVariable("NEXORA_POINTER_SHOT") is { Length: > 0 } picture)
            {
                using var screen = new System.Drawing.Bitmap(System.Windows.Forms.SystemInformation.VirtualScreen.Width, System.Windows.Forms.SystemInformation.VirtualScreen.Height);
                using (var graphics = System.Drawing.Graphics.FromImage(screen)) graphics.CopyFromScreen(System.Windows.Forms.SystemInformation.VirtualScreen.Location, default, screen.Size);
                window.Refresh();
                GetWindowRect(window.MainWindowHandle, out var r);
                using var crop = screen.Clone(new System.Drawing.Rectangle(r.X - System.Windows.Forms.SystemInformation.VirtualScreen.X, r.Y - System.Windows.Forms.SystemInformation.VirtualScreen.Y, r.Width - r.X, r.Height - r.Y), screen.PixelFormat);
                crop.Save(picture);
            }
            for (var i = 0; i < 20 && !File.Exists(result); i++) await Task.Delay(100);
            require(File.Exists(result) && File.ReadAllText(result) == "Añade 3 € ✓", $"el agente pulsa, escribe y acciona un botón en otra aplicación ({write.Text} / {click.Text})");
            File.Delete(shot.Images![0]);
        }
        finally { if (!window.HasExited) window.Kill(); }

        var opened = await Call("computer_open", new { target = "cmd" });
        using var console = JsonDocument.Parse(opened.Text);
        var consoleId = console.RootElement.GetProperty("window_id").GetString();
        await Call("computer_keyboard", new { window_id = consoleId, text = $"echo hola>\"{typed}\"\n" });
        for (var i = 0; i < 30 && !File.Exists(typed); i++) await Task.Delay(100);
        await Call("computer_keyboard", new { window_id = consoleId, text = "rem rd /q " });
        var blocked = await Call("computer_keyboard", new { window_id = consoleId, text = "/s carpeta" });
        await Call("computer_keyboard", new { window_id = consoleId, keys = "esc" });
        await Call("computer_keyboard", new { window_id = consoleId, text = "exit\n" });
        require(File.Exists(typed) && File.ReadAllText(typed).Trim() == "hola", "el agente abre una consola y ejecuta un comando en ella");
        require(blocked.Text.Contains("rechazó") && titles.Any(t => t.StartsWith("guardrail:")), "Guardrails revisa la línea completa aunque se escriba en la consola por partes");
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetCursorPos(out System.Drawing.Point point);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out System.Drawing.Rectangle rect);

    /// <summary>Modelo cuya conexión se corta las primeras veces.</summary>
    private sealed class FlakyModel(int cuts, Exception cut, string reply) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => ++Calls <= cuts ? Task.FromException<HttpResponseMessage>(cut)
            : Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(reply, System.Text.Encoding.UTF8, "application/json") });
    }

    /// <summary>Servidor local que puede rechazar el nivel de razonamiento.</summary>
    private sealed class PickyModel(bool rejects, string reply) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(token));
            return rejects && Bodies[^1].Contains("reasoning_effort")
                ? new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError) { Content = new StringContent("""{"error":{"message":"Unexpected reasoning effort low"}}""") }
                : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(reply, System.Text.Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>Modelo que responde por partes; «Broken» corta la conexión tras lo enviado. La última respuesta se repite.</summary>
    private sealed class StreamModel((string Body, bool Broken)[] replies) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var (body, broken) = replies[Math.Min(Calls++, replies.Length - 1)];
            var bytes = System.Text.Encoding.UTF8.GetBytes(body);
            var content = new StreamContent(broken ? new CutStream(bytes) : new MemoryStream(bytes));
            content.Headers.ContentType = new("text/event-stream");
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
        }

        private sealed class CutStream(byte[] bytes) : MemoryStream(bytes)
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
                await base.ReadAsync(buffer, token) is var read and > 0 ? read : throw new IOException("cortada");
        }
    }

    private sealed class FakePage : IPageBrowser
    {
        private Uri? _address;
        public bool Password { get; set; }
        /// <summary>Resultado de la revisión visual; null si la página no se deja revisar.</summary>
        public string? Audit { get; set; }
        public Task<string?> OpenAsync(Uri address, CancellationToken token) { _address = address; return Task.FromResult<string?>(null); }
        public Task<Uri?> AddressAsync() => Task.FromResult(_address);
        public Task<byte[]> CaptureAsync(CancellationToken token) => Task.FromResult(new byte[] { 1 });
        public Task<string> EvaluateAsync(string script, CancellationToken token) => Task.FromResult(
            Audit is not null && script.Contains("requestAnimationFrame") ? "\"started\"" : Audit is not null && script.StartsWith("(window.__nexoraAudit") ? Audit : script == "document.readyState" ? "\"complete\"" : script.StartsWith("(() =>") ? """{"title":"Prueba","url":"u","text":"Hola","errors":["x is not defined"],"elements":["[1] button «Enviar»"]}"""
            : script.Contains("password:") ? $$"""{"label":"Enviar","password":{{(Password ? "true" : "false")}}}""" : "\"ok\"");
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

    private static async Task CheckSkillsAsync(string dir, AppState state, Action<bool, string> require, Func<AppState, IReadOnlySet<string>> names, Func<string, object, Task<ToolExecution>> call, AgentToolService native)
    {
        require(SkillStore.Describe("---\nname: a\ndescription: >-\n  Primera parte\n  y segunda.\nlicense: MIT\n---\nTexto") == "Primera parte y segunda."
            && SkillStore.Describe("---\ndescription: \"Dice \\\"hola\\\"\"\n---\n") == "Dice \"hola\"" && SkillStore.Describe("# Título\n\nHaz esto.") == "Haz esto.", "las descripciones de SKILL.md se leen en una línea, en bloque o del texto");
        require(SkillStore.Slug("Revisión de PHP ") == "revision-de-php" && SkillStore.Slug("../x") == "x" && SkillStore.Slug("CON") == "con-skill", "el nombre de una habilidad siempre es una carpeta válida");

        var source = Path.Combine(dir, "origen-skills");
        void Put(string path, string text) { var full = Path.Combine(source, path); Directory.CreateDirectory(Path.GetDirectoryName(full)!); File.WriteAllText(full, text); }
        Put("coleccion/informes/SKILL.md", "---\nname: informes\ndescription: Crear informes\n---\nLee docs/estilo.md.");
        Put("coleccion/informes/docs/estilo.md", "Usa títulos cortos.");
        Put("coleccion/otra/SKILL.md", "Traduce los textos.");
        Put("Mi Guía.md", "Responde con ejemplos.");
        void Add(string path) { using var import = SkillStore.Open(path); SkillStore.Install(import); }
        Add(Path.Combine(source, "coleccion"));
        Add(Path.Combine(source, "Mi Guía.md"));
        var own = SkillStore.List(null);
        require(own.Select(s => s.Name).SequenceEqual(["informes", "mi-guia", "otra"]) && own.All(s => s.Own), "se añaden habilidades desde una carpeta o un .md");
        var loaded = await call("skill_load", new { name = "/informes" });
        require(loaded.Text.Contains("docs/estilo.md") && (await call("skill_load", new { name = "informes", file = "docs/estilo.md" })).Text.Contains("títulos cortos"), "el agente lee los archivos que acompañan a la habilidad");
        require((await call("skill_load", new { name = "informes", file = "../otra/SKILL.md" })).Failed, "skill_load no sale de la carpeta de la habilidad");
        state.DisabledSkills = ["informes"];
        require((await call("skill_load", new { name = "informes" })).Failed && names(state).Contains("skill_load"), "una habilidad desactivada no se puede cargar");
        state.DisabledSkills = [];

        var zip = Path.Combine(dir, "habilidad.zip");
        using (var archive = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(archive.CreateEntry("repo-main/skills/informes/SKILL.md").Open());
            writer.Write("---\nname: informes\ndescription: Nueva\n---\nVersión 2");
        }
        using (var import = SkillStore.Open(zip)) { require(import.Existing.Single() == "informes", "avisa antes de reemplazar una habilidad"); SkillStore.Install(import); }
        require((await call("skill_load", new { name = "informes" })).Text.Contains("Versión 2") && SkillStore.Files(SkillStore.List(null)[0]).Count == 0, "un .zip añade o reemplaza la habilidad completa");
        var evil = Path.Combine(dir, "malo.zip");
        using (var archive = System.IO.Compression.ZipFile.Open(evil, System.IO.Compression.ZipArchiveMode.Create)) archive.CreateEntry("../../fuera/SKILL.md").Open().Dispose();
        var rejected = 0;
        foreach (var bad in new[] { evil, Path.Combine(source, "vacia") })
        {
            if (bad != evil) Directory.CreateDirectory(bad);
            try { Add(bad); } catch (InvalidDataException) { rejected++; }
        }
        require(rejected == 2, "se rechazan los zip con rutas externas y las carpetas sin SKILL.md");
        using (var pasted = SkillStore.OpenText("```markdown\r\n---\r\nname: Pegada\r\ndescription: Desde el portapapeles\r\n---\r\n```js\r\nx\r\n```\r\nFin\r\n```", " ")) SkillStore.Install(pasted);
        using (var named = SkillStore.OpenText("Solo instrucciones", "Mi nombre")) SkillStore.Install(named);
        var nameless = false;
        try { SkillStore.OpenText("Solo instrucciones", null).Dispose(); } catch (InvalidDataException) { nameless = true; }
        require(nameless && SkillStore.List(null).Any(s => s.Name == "mi-nombre") && SkillStore.List(null).Single(s => s.Name == "pegada") is { Description: "Desde el portapapeles" } copy
            && File.ReadAllText(copy.Path).StartsWith("---\nname") && File.ReadAllText(copy.Path).EndsWith("```\nFin\n"), "se puede pegar el código de un SKILL.md");
        SkillStore.Save("propia", SkillStore.Compose("propia", "Usar con \"PHP\": siempre", "Paso 1"));
        require(SkillStore.List(null).Single(s => s.Name == "propia").Description == "Usar con \"PHP\": siempre", "una habilidad creada en Nexora conserva su descripción");
        foreach (var skill in SkillStore.List(null)) SkillStore.Remove(skill);
        require(SkillStore.List(null).Count == 0, "quitar deja vacía la lista de habilidades propias");
        // Habilidades incluidas: se comprueban las del repositorio.
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "NexoraAI.csproj"))) folder = folder.Parent;
        var original = SkillStore.BundledFolder;
        SkillStore.BundledFolder = Path.Combine(folder!.FullName, "Assets", "Skills");
        try
        {
            var bundled = SkillStore.List(null);
            var known = native.GetToolDefinitions(new AppState { WorkspacePath = dir, PermissionMode = "full", ComputerUseEnabled = true }).Select(d => d.GetProperty("function").GetProperty("name").GetString()!).ToHashSet();
            // Dependen del equipo, de la interfaz o del motor y no siempre están en la prueba.
            known.UnionWith(["image_generate", "panel_browser", "subagent_run", "ask_user", "plan_add", "plan_complete", "plan_list", "workspace_run_check", "server_start", "server_logs", "lab_start", "lab_sql", "project_detect", "http_request", "app_install", "app_list", "system_info", "android_app", "web_fetch", "web_search"]);
            var every = new AppState { WorkspacePath = dir, PermissionMode = "full", ComputerUseEnabled = true, TerminalEnabled = true, WebEnabled = true };
            foreach (var executor in new IToolExecutor[] { new DesktopTools(null!), new TerminalTool(), new InstallTools() })
                known.UnionWith(executor.GetDefinitions(every).Select(d => d.GetProperty("function").GetProperty("name").GetString()!));
            var unknown = bundled.SelectMany(s => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(s.Path), @"`((?:android|workspace|fs|code|git|web|plan|panel|lab|server|image|app|computer|skill|subagent|project|http|ask|view|terminal|file)_[a-z_]+)`").Select(m => m.Groups[1].Value)).Where(t => !known.Contains(t)).Distinct().ToList();
            require(bundled.Count is >= 25 and <= SessionTools.MaxSkills && bundled.All(s => s.Bundled && !s.Own && s.Description.Length is > 30 and < 300 && SkillStore.Slug(s.Name) == s.Name), $"Nexora incluye {bundled.Count} habilidades con descripción");
            // Solo se le pide buscar fuera a quien puede hacerlo y preguntar.
            async Task<bool> Searches(bool canAsk, bool web)
            {
                var searching = new AppState { WorkspacePath = dir, PermissionMode = "full", TerminalEnabled = true, WebEnabled = web };
                var reply = new RecordingReply("text/event-stream", "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\n\ndata: [DONE]\n\n");
                var tools = new IToolExecutor[] { new SessionTools(canAsk ? (_, _, _) => Task.FromResult<string?>("") : null), new TerminalTool(), new WebTools() }.SelectMany(t => t.GetDefinitions(searching)).ToList();
                await new ChatCompletionClient(new HttpClient(reply)).CompleteTurnAsync(searching, [new() { Content = "hola" }], tools, CancellationToken.None, _ => { });
                return reply.RequestBody.Contains("carga find-skills sin que te lo pidan");
            }
            require(await Searches(true, true) && !await Searches(false, true) && !await Searches(true, false), "el agente busca habilidades por su cuenta solo si tiene internet y puede pedir permiso");
            require(unknown.Count == 0, "las habilidades incluidas solo citan herramientas que existen" + string.Concat(unknown.Select(u => " " + u)));
            var foreign = await call("skill_load", new { name = "fullstack-app-builder" });
            require(foreign.Text.Contains("$ARGUMENTS es lo que el usuario escribió después de /fullstack-app-builder") && foreign.Text.Contains("Bash → terminal_run") && !(await call("skill_load", new { name = "debug" })).Text.Contains("[Nexora]"), "las habilidades de otros agentes se adaptan a Nexora");
            SkillStore.Save("commit", SkillStore.Compose("commit", "Mi forma de hacer commits", "Uno"));
            require(SkillStore.List(null).Single(s => s.Name == "commit") is { Own: true, Description: "Mi forma de hacer commits" } && SkillStore.List(null).Count == bundled.Count, "una habilidad propia sustituye a la incluida");
            SkillStore.Remove(SkillStore.List(null).Single(s => s.Name == "commit"));
            require(SkillStore.List(null).Single(s => s.Name == "commit").Bundled, "al quitar la propia vuelve la incluida");
            var removed = false;
            try { SkillStore.Remove(bundled[0]); } catch (InvalidOperationException) { removed = true; }
            require(removed && Directory.Exists(bundled[0].Folder), "las habilidades incluidas no se pueden borrar");
        }
        finally { SkillStore.BundledFolder = original; }
        require(SkillStore.List(null).Count == 0 && names(state).Contains("skill_load"), "quitar las habilidades propias no toca las del proyecto");
    }
}

/// <summary>Plan por etapas en memoria, con la misma salida que PlanTools.</summary>
internal sealed class StagePlan : IToolExecutor
{
    private readonly List<(string Text, bool Done)> _items = [];

    public IEnumerable<JsonElement> GetDefinitions(AppState state)
    {
        foreach (var name in new[] { "plan_add", "plan_complete" })
            yield return JsonSerializer.SerializeToElement(new { type = "function", function = new { name, description = "Etapas", parameters = new { type = "object", properties = new { } } } });
    }

    public bool Handles(string toolName) => toolName is "plan_add" or "plan_complete";

    public Task<ToolExecution> ExecuteAsync(ChatToolCall call, AppState state, Func<string, string, Task<bool>> confirm, CancellationToken cancellationToken)
    {
        using var args = JsonDocument.Parse(call.Function.Arguments);
        if (call.Function.Name == "plan_add") _items.AddRange(args.RootElement.GetProperty("items").EnumerateArray().Select(i => (i.GetString()!, false)));
        else
        {
            var index = int.Parse(args.RootElement.GetProperty("id").GetString()!) - 1;
            _items[index] = (_items[index].Text, true);
        }
        return Task.FromResult<ToolExecution>(string.Join('\n', _items.Select((item, i) => $"{(item.Done ? "[x]" : "[ ]")} {i + 1} · {item.Text}")));
    }
}

internal sealed class VoiceServer : HttpMessageHandler
{
    public List<(string Url, string Body)> Requests { get; } = [];
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Requests.Add((request.RequestUri!.ToString(), await request.Content!.ReadAsStringAsync(token)));
        return new HttpResponseMessage { Content = new ByteArrayContent(new byte[100]) };
    }
}

internal sealed class FakeDownload : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(new byte[500]) });
}
