using System.Text;
using System.Text.Json;
using NexoraAI.Services;

namespace NexoraAI.Agent;

/// <summary>
/// project_detect: resume lenguajes, manifiestos, herramientas instaladas, comprobaciones disponibles y cómo
/// arrancar el proyecto, para que el modelo no tenga que adivinar en proyectos de cualquier lenguaje.
/// </summary>
public sealed partial class ProjectInspector : IToolExecutor
{
    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "vendor", "bin", "obj", "dist", "build", "target", ".venv", "venv", "env",
        "__pycache__", ".nexora", ".playwright-mcp", ".idea", ".vs", ".next", ".nuxt", "coverage"
    };

    private static readonly Dictionary<string, string> Languages = new(StringComparer.OrdinalIgnoreCase)
    {
        [".php"] = "PHP", [".js"] = "JavaScript", [".mjs"] = "JavaScript", [".cjs"] = "JavaScript", [".jsx"] = "JavaScript (React)",
        [".ts"] = "TypeScript", [".tsx"] = "TypeScript (React)", [".py"] = "Python", [".go"] = "Go", [".rs"] = "Rust",
        [".java"] = "Java", [".kt"] = "Kotlin", [".cs"] = "C#", [".fs"] = "F#", [".vb"] = "Visual Basic", [".rb"] = "Ruby",
        [".c"] = "C", [".h"] = "C/C++", [".cpp"] = "C++", [".hpp"] = "C++", [".swift"] = "Swift", [".dart"] = "Dart",
        [".html"] = "HTML", [".htm"] = "HTML", [".css"] = "CSS", [".scss"] = "SCSS", [".sql"] = "SQL", [".vue"] = "Vue", [".svelte"] = "Svelte",
        [".ps1"] = "PowerShell", [".sh"] = "Shell", [".lua"] = "Lua", [".r"] = "R"
    };

    private static readonly (string File, string Meaning)[] Manifests =
    [
        ("package.json", "Node.js (npm)"), ("pnpm-lock.yaml", "pnpm"), ("yarn.lock", "Yarn"), ("tsconfig.json", "TypeScript"),
        ("vite.config.js", "Vite"), ("vite.config.ts", "Vite"), ("next.config.js", "Next.js"), ("angular.json", "Angular"),
        ("composer.json", "PHP Composer"), ("artisan", "Laravel"), ("phpunit.xml", "PHPUnit"), ("wp-config.php", "WordPress"),
        ("requirements.txt", "Python (pip)"), ("pyproject.toml", "Python (pyproject)"), ("Pipfile", "Pipenv"), ("manage.py", "Django"),
        ("app.py", "Python app (Flask/FastAPI?)"), ("go.mod", "Go modules"), ("Cargo.toml", "Rust (Cargo)"), ("pom.xml", "Java (Maven)"),
        ("build.gradle", "Gradle"), ("build.gradle.kts", "Gradle (Kotlin)"), ("Gemfile", "Ruby (Bundler)"), ("Dockerfile", "Docker"),
        ("docker-compose.yml", "Docker Compose"), ("CMakeLists.txt", "CMake"), ("Makefile", "Make"), ("pubspec.yaml", "Flutter/Dart"),
        ("database.sql", "Script SQL de base de datos"), (".env", "Variables de entorno (no leer secretos)")
    ];

    private static readonly (string Name, string Exe)[] Runtimes =
    [
        ("php", "php.exe"), ("python", "python.exe"), ("node", "node.exe"), ("npm", "npm.cmd"), ("pnpm", "pnpm.cmd"), ("go", "go.exe"),
        ("cargo", "cargo.exe"), ("java", "java.exe"), ("mvn", "mvn.cmd"), ("gradle", "gradle.bat"), ("composer", "composer.bat"),
        ("dotnet", "dotnet.exe"), ("ruby", "ruby.exe"), ("mysql", "mysql.exe"), ("git", "git.exe")
    ];

    public IEnumerable<JsonElement> GetDefinitions(AppState state)
    {
        if (!state.FileSystemEnabled || !ToolHelpers.HasWorkspace(state.WorkspacePath)) yield break;
        yield return ToolHelpers.Definition("project_detect",
            "Analiza el proyecto: lenguajes, frameworks y manifiestos, herramientas instaladas, comprobaciones disponibles en workspace_run_check, " +
            "scripts de package.json/composer (marca los de relleno) y cómo arrancarlo con server_start. Úsalo al empezar en un proyecto desconocido.",
            new { type = "object", properties = new Dictionary<string, object>(), additionalProperties = false });
    }

    public bool Handles(string toolName) => toolName == "project_detect";

    public Task<ToolExecution> ExecuteAsync(ChatToolCall call, AppState state, Func<string, string, Task<bool>> confirm, CancellationToken cancellationToken) =>
        Task.Run(() => (ToolExecution)Describe(state.WorkspacePath!, cancellationToken), cancellationToken);

    internal static string Describe(string root, CancellationToken token = default)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rootFiles = new HashSet<string>(Directory.EnumerateFiles(root).Select(Path.GetFileName)!, StringComparer.OrdinalIgnoreCase);
        var total = 0;
        var pending = new Stack<(string Dir, int Depth)>([(root, 0)]);
        while (pending.Count > 0 && total < 20_000)
        {
            token.ThrowIfCancellationRequested();
            var (dir, depth) = pending.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    total++;
                    var name = Path.GetFileName(file);
                    if (Manifests.Any(m => m.File.Equals(name, StringComparison.OrdinalIgnoreCase))) found.Add(Path.GetRelativePath(root, file));
                    if (Languages.TryGetValue(Path.GetExtension(file), out var language)) counts[language] = counts.GetValueOrDefault(language) + 1;
                }
                if (depth < 7)
                    foreach (var sub in Directory.EnumerateDirectories(dir))
                        if (!Skipped.Contains(Path.GetFileName(sub))) pending.Push((sub, depth + 1));
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }

        var text = new StringBuilder();
        text.AppendLine($"Proyecto: {root}");
        text.AppendLine(counts.Count == 0
            ? "Lenguajes: no se detectaron archivos de código."
            : "Lenguajes: " + string.Join(", ", counts.OrderByDescending(p => p.Value).Take(8).Select(p => $"{p.Key} ({p.Value})")));
        var manifestLines = found.OrderBy(f => f.Count(c => c is '\\' or '/')).ThenBy(f => f).Take(20)
            .Select(f => $"{f} → {Manifests.First(m => m.File.Equals(Path.GetFileName(f), StringComparison.OrdinalIgnoreCase)).Meaning}").ToList();
        text.AppendLine(manifestLines.Count == 0 ? "Manifiestos: ninguno." : "Manifiestos:\n  " + string.Join("\n  ", manifestLines));

        var installed = Runtimes.Select(r => (r.Name, Path: Locate(r.Exe))).ToList();
        text.AppendLine("Instalado: " + string.Join(", ", installed.Where(r => r.Path is not null).Select(r => r.Name)));
        var missing = installed.Where(r => r.Path is null).Select(r => r.Name).ToList();
        if (missing.Count > 0) text.AppendLine("No instalado: " + string.Join(", ", missing));

        var checks = ProjectChecks.ApplicableFor(root);
        text.AppendLine(checks.Count == 0 ? "workspace_run_check: ninguna comprobación aplicable." : "workspace_run_check disponible: " + string.Join(", ", checks));

        foreach (var (manifest, label) in new[] { ("package.json", "Scripts npm"), ("composer.json", "Scripts composer") })
        {
            if (!rootFiles.Contains(manifest)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, manifest)));
                if (!doc.RootElement.TryGetProperty("scripts", out var scripts) || scripts.ValueKind != JsonValueKind.Object) continue;
                var lines = scripts.EnumerateObject().Take(15).Select(s =>
                {
                    var value = s.Value.ValueKind == JsonValueKind.String ? s.Value.GetString() ?? string.Empty : s.Value.ToString();
                    var filler = value.StartsWith("echo", StringComparison.OrdinalIgnoreCase) && !value.Contains("&&", StringComparison.Ordinal) ||
                                 value.Contains("not configured", StringComparison.OrdinalIgnoreCase) || value.Contains("no configurad", StringComparison.OrdinalIgnoreCase) ||
                                 value.Contains("no test specified", StringComparison.OrdinalIgnoreCase);
                    return $"{s.Name}: {(value.Length > 90 ? value[..90] + "…" : value)}{(filler ? "  ⚠ relleno, no prueba nada" : string.Empty)}";
                }).ToList();
                if (lines.Count > 0) text.AppendLine($"{label}:\n  " + string.Join("\n  ", lines));
            }
            catch (JsonException) { text.AppendLine($"{manifest}: JSON inválido."); }
        }

        var run = RunSuggestions(root, rootFiles, counts).ToList();
        if (run.Count > 0) text.AppendLine("Para levantarlo (server_start):\n  " + string.Join("\n  ", run));
        var database = DatabaseConfig(root);
        if (database is not null || found.Any(f => f.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)) || counts.ContainsKey("SQL"))
        {
            var mysqlUp = IsPortOpen(3306);
            text.AppendLine("Base de datos:");
            if (database is not null) text.AppendLine(database);
            var scripts = found.Where(f => f.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var script in scripts.Take(3))
            {
                var sql = SafeRead(Path.Combine(root, script));
                var createsDb = CreateDatabase().IsMatch(sql);
                text.AppendLine($"  Script {script}: {(createsDb ? "crea/selecciona su propia base" : "NO crea la base (solo tablas): créala antes e impórtalo dentro de ella")}.");
            }
            text.AppendLine(Locate("mysql.exe") is null
                ? "  mysql no está instalado."
                : mysqlUp ? "  MySQL responde en el puerto 3306."
                : "  MySQL NO responde en el puerto 3306: arráncalo con server_start antes de probar la app (ver la descripción de server_start).");
        }
        return text.ToString().TrimEnd();
    }

    /// <summary>Nombre de base, usuario y host que usa la configuración del proyecto (PHP define/array, .env o DSN).</summary>
    private static string? DatabaseConfig(string root)
    {
        var candidates = new[] { ".env", "config.php", "wp-config.php" }.Select(f => Path.Combine(root, f))
            .Concat(new[] { "config", "includes", "app/config", "src" }.Select(d => Path.Combine(root, d)).Where(Directory.Exists)
                .SelectMany(d => Directory.EnumerateFiles(d, "*.php").Take(20)))
            .Where(File.Exists).Take(30).ToList();
        // Archivos que incluye el punto de entrada (index.php): esa es la configuración que de verdad se usa.
        var entry = SafeRead(Path.Combine(root, "index.php"));
        bool Used(string file) => entry.Contains(Path.GetRelativePath(root, file).Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);
        var configs = new List<(bool Used, string Line)>();
        foreach (var file in candidates)
        {
            var content = SafeRead(file);
            var name = DbName().Match(content);
            if (!name.Success) continue;
            var user = DbUser().Match(content);
            var host = DbHost().Match(content);
            var used = Used(file);
            configs.Add((used, $"  {Path.GetRelativePath(root, file)}{(used ? " (la incluye index.php: es la que usa la app)" : string.Empty)}: base «{name.Groups["v"].Value}»" +
                               (user.Success ? $", usuario «{user.Groups["v"].Value}»" : string.Empty) + (host.Success ? $", host «{host.Groups["v"].Value}»" : string.Empty)));
        }
        if (configs.Count == 0) return null;
        var lines = configs.OrderByDescending(c => c.Used).Take(4).Select(c => c.Line).ToList();
        return (configs.Count > 1 ? "  Hay varias configuraciones de base de datos:\n" : string.Empty) + string.Join('\n', lines);
    }

    private static string SafeRead(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Length > 400_000 ? string.Empty : File.ReadAllText(path);
        }
        catch { return string.Empty; }
    }

    private static bool IsPortOpen(int port)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            return client.ConnectAsync("127.0.0.1", port).Wait(400) && client.Connected;
        }
        catch { return false; }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"(?:DB_NAME|DB_DATABASE|DATABASE_NAME)['""]?\s*(?:,|=>|=)\s*['""]?(?<v>[\w\-]+)|dbname=(?<v>[\w\-]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex DbName();

    [System.Text.RegularExpressions.GeneratedRegex(@"(?:DB_USER(?:NAME)?|DATABASE_USER)['""]?\s*(?:,|=>|=)\s*['""]?(?<v>[\w\-]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex DbUser();

    [System.Text.RegularExpressions.GeneratedRegex(@"(?:DB_HOST|DATABASE_HOST)['""]?\s*(?:,|=>|=)\s*['""]?(?<v>[\w\.\-]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex DbHost();

    [System.Text.RegularExpressions.GeneratedRegex(@"^\s*(?:CREATE\s+DATABASE|USE\s+`?\w)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Multiline)]
    private static partial System.Text.RegularExpressions.Regex CreateDatabase();

    private static IEnumerable<string> RunSuggestions(string root, HashSet<string> rootFiles, Dictionary<string, int> counts)
    {
        if (counts.ContainsKey("PHP"))
        {
            var docroot = Directory.Exists(Path.Combine(root, "public")) ? " -t public" : string.Empty;
            yield return rootFiles.Contains("artisan") ? "php artisan serve --port=8000  (Laravel)" : $"php -S localhost:8000{docroot}";
        }
        if (rootFiles.Contains("package.json"))
        {
            string? dev = null;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "package.json")));
                if (doc.RootElement.TryGetProperty("scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Object)
                    dev = new[] { "dev", "start", "serve" }.FirstOrDefault(name => scripts.TryGetProperty(name, out _));
            }
            catch (JsonException) { }
            if (dev is not null) yield return $"npm run {dev}  (necesita node_modules: npm install)";
        }
        if (rootFiles.Contains("manage.py")) yield return "python manage.py runserver 8000  (Django)";
        else if (counts.ContainsKey("Python") && (rootFiles.Contains("app.py") || rootFiles.Contains("main.py")))
            yield return "python app.py  (o: python -m flask run --port 8000 / uvicorn main:app --port 8000)";
        if (rootFiles.Contains("go.mod")) yield return "go run .";
        if (rootFiles.Any(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))) yield return "dotnet run";
        if (!counts.ContainsKey("PHP") && counts.ContainsKey("HTML") && !rootFiles.Contains("package.json"))
            yield return "python -m http.server 8000  (sitio estático)";
    }

    private static string? Locate(string exe)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(';').Concat(TerminalTool.ExtraToolPaths))
        {
            try
            {
                var path = Path.Combine(dir.Trim().Trim('"'), exe);
                if (Path.IsPathFullyQualified(path) && File.Exists(path)) return path;
            }
            catch (ArgumentException) { }
        }
        return null;
    }
}
