using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NexoraAI.Services;

namespace NexoraAI.Agent;

/// <summary>Navegación y gestión del código: glob, lectura múltiple, símbolos, mover/borrar, historial Git e imágenes.</summary>
public sealed class CodeTools : IToolExecutor
{
    private const int MaxOutput = 40_000;

    public IEnumerable<JsonElement> GetDefinitions(AppState state)
    {
        if (!state.FileSystemEnabled || !ToolHelpers.HasWorkspace(state.WorkspacePath)) yield break;
        yield return Tool("fs_glob", "Encuentra archivos por patrón de ruta, los modificados más recientemente primero. Ejemplos: **/*.tsx, src/**/*.{js,ts}, *.config.*",
            new() { ["pattern"] = Text("Patrón glob relativo al proyecto."), ["max_results"] = Number(1, 500) }, "pattern");
        yield return Tool("fs_read_many", "Lee de una vez hasta 10 archivos de texto con números de línea. Úsalo para entender código relacionado en lugar de leerlo archivo por archivo.",
            new() { ["paths"] = new { type = "array", items = new { type = "string" }, minItems = 1, maxItems = 10 } }, "paths");
        yield return Tool("code_outline", "Esquema de clases, funciones y métodos (con su línea) de un archivo o de todos los de una carpeta. Úsalo antes de leer archivos grandes.",
            new() { ["path"] = Text("Archivo o carpeta relativos al proyecto; . para la raíz.") }, "path");
        yield return Tool("code_find_symbol", "Localiza dónde se define y dónde se usa un símbolo (clase, función, variable) en todo el proyecto. Úsalo antes de renombrar o cambiar una firma.",
            new() { ["symbol"] = Text("Nombre exacto del símbolo."), ["directory"] = Text("Carpeta relativa donde buscar; por defecto todo el proyecto.") }, "symbol");
        yield return Tool("git_inspect", "Consulta Git sin modificar nada: status, diff (cambios sin confirmar o contra ref), log, show (un commit) o blame (autoría de un archivo).",
            new()
            {
                ["action"] = new { type = "string", @enum = new[] { "status", "diff", "log", "show", "blame" } },
                ["path"] = Text("Archivo o carpeta para acotar; obligatorio en blame."),
                ["ref"] = Text("Commit, rama o etiqueta, p. ej. HEAD~1 o main."),
                ["staged"] = new { type = "boolean", description = "En diff, solo los cambios preparados." }
            }, "action");
        yield return Tool("view_image", "Muestra al modelo una imagen del proyecto (captura, diseño, icono) para analizarla visualmente. Requiere un modelo con visión.",
            new() { ["path"] = Text("Ruta relativa de la imagen (png, jpg, gif, webp o bmp).") }, "path");
        if (AgentToolService.CanEdit(state.PermissionMode))
            yield return Tool("fs_manage", "Mueve o renombra, copia, crea carpetas o borra (a la Papelera) archivos del proyecto. Úsalo en lugar de comandos de terminal.",
                new()
                {
                    ["action"] = new { type = "string", @enum = new[] { "move", "copy", "mkdir", "delete" } },
                    ["path"] = Text("Ruta relativa de origen, o la carpeta que se crea."),
                    ["destination"] = Text("Ruta relativa de destino, para move y copy.")
                }, "action", "path");
    }

    private static JsonElement Tool(string name, string description, Dictionary<string, object> properties, params string[] required) =>
        ToolHelpers.Definition(name, description, new { type = "object", properties, required, additionalProperties = false });
    private static object Text(string description) => new { type = "string", description };
    private static object Number(int minimum, int maximum) => new { type = "integer", minimum, maximum };

    public bool Handles(string toolName) => toolName is "fs_glob" or "fs_read_many" or "code_outline" or "code_find_symbol"
        or "git_inspect" or "view_image" or "fs_manage";

    public async Task<ToolExecution> ExecuteAsync(ChatToolCall call, AppState state, Func<string, string, Task<bool>> confirm, CancellationToken cancellationToken)
    {
        using var args = ToolHelpers.ParseArguments(call.Function.Arguments);
        var root = args.RootElement;
        var workspace = state.WorkspacePath;
        return call.Function.Name switch
        {
            "fs_glob" => await Task.Run(() => Glob(workspace, root, cancellationToken), cancellationToken),
            "fs_read_many" => await ReadManyAsync(workspace, root, cancellationToken),
            "code_outline" => await Task.Run(() => Outline(workspace, root, cancellationToken), cancellationToken),
            "code_find_symbol" => await Task.Run(() => FindSymbol(workspace, root, cancellationToken), cancellationToken),
            "git_inspect" => await GitAsync(workspace, root, cancellationToken),
            "view_image" => ViewImage(workspace, root),
            _ => await ManageAsync(state, root, confirm)
        };
    }

    private static ToolExecution Fail(string message) => new("Error: " + message, Failed: true);

    /// <summary>Ruta del proyecto que el agente puede tocar: ni credenciales ni carpetas internas o de dependencias.</summary>
    private static string Allowed(string workspace, string? relative)
    {
        var full = ToolHelpers.Resolve(workspace, relative);
        if (ToolHelpers.IsSecretPath(workspace, full)) throw new InvalidOperationException("la ruta está protegida porque puede contener credenciales.");
        var parts = Path.GetRelativePath(workspace, full).Split(Path.DirectorySeparatorChar);
        if (parts.FirstOrDefault(ToolHelpers.IgnoredDirectories.Contains) is { } ignored)
            throw new InvalidOperationException($"«{ignored}» está excluida de las herramientas del agente.");
        return full;
    }

    // ------------------------------------------------------------------ Búsqueda y lectura

    internal static Regex GlobPattern(string glob)
    {
        glob = glob.Trim().Replace('\\', '/').TrimStart('/');
        if (glob.StartsWith("./", StringComparison.Ordinal)) glob = glob[2..];
        var anywhere = !glob.Contains('/');
        var pattern = new StringBuilder("^").Append(anywhere ? "(?:.*/)?" : string.Empty);
        var braces = 0;
        for (var i = 0; i < glob.Length; i++)
        {
            switch (glob[i])
            {
                case '*' when i + 1 < glob.Length && glob[i + 1] == '*':
                    i++;
                    if (i + 1 < glob.Length && glob[i + 1] == '/') { i++; pattern.Append("(?:.*/)?"); }
                    else pattern.Append(".*");
                    break;
                case '*': pattern.Append("[^/]*"); break;
                case '?': pattern.Append("[^/]"); break;
                case '{' when glob.IndexOf('}', i) > i: braces++; pattern.Append("(?:"); break;
                case '}' when braces > 0: braces--; pattern.Append(')'); break;
                case ',' when braces > 0: pattern.Append('|'); break;
                default: pattern.Append(Regex.Escape(glob[i].ToString())); break;
            }
        }
        while (braces-- > 0) pattern.Append(')');
        return new Regex(pattern.Append('$').ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    }

    private static string Relative(string workspace, string file) => Path.GetRelativePath(workspace, file);

    private static ToolExecution Glob(string workspace, JsonElement args, CancellationToken token)
    {
        var pattern = ToolHelpers.GetString(args, "pattern");
        if (string.IsNullOrWhiteSpace(pattern)) return Fail("falta pattern.");
        var regex = GlobPattern(pattern);
        var max = Math.Clamp(ToolHelpers.GetInt(args, "max_results") ?? 100, 1, 500);
        var found = new List<(string Path, DateTime Changed)>();
        foreach (var file in FileSearchTools.EnumerateFiles(workspace, workspace))
        {
            token.ThrowIfCancellationRequested();
            var relative = Relative(workspace, file);
            if (regex.IsMatch(relative.Replace('\\', '/'))) found.Add((relative, File.GetLastWriteTimeUtc(file)));
        }
        if (found.Count == 0) return new ToolExecution($"Ningún archivo coincide con {pattern}.", Summary: "0 archivos");
        var shown = found.OrderByDescending(f => f.Changed).Take(max).Select(f => f.Path);
        return new ToolExecution(string.Join('\n', shown) + (found.Count > max ? $"\n… {found.Count - max} más; acota el patrón …" : string.Empty),
            Summary: $"{found.Count} archivos coinciden con {pattern}");
    }

    private static async Task<ToolExecution> ReadManyAsync(string workspace, JsonElement args, CancellationToken token)
    {
        if (!args.TryGetProperty("paths", out var list) || list.ValueKind is not (JsonValueKind.Array or JsonValueKind.String)) return Fail("falta paths (lista de rutas).");
        var paths = (list.ValueKind == JsonValueKind.String ? [list.GetString()!] : list.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.String).Select(p => p.GetString()!))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToList();
        if (paths.Count == 0) return Fail("paths está vacío.");
        var each = MaxOutput / paths.Count;
        var output = new StringBuilder();
        var read = 0;
        foreach (var path in paths)
        {
            output.Append("=== ").Append(path).AppendLine(" ===");
            try
            {
                var full = Allowed(workspace, path);
                if (!File.Exists(full)) { output.AppendLine("Error: el archivo no existe."); continue; }
                if (new FileInfo(full).Length > 5_000_000) { output.AppendLine("Error: archivo demasiado grande; usa workspace_read_file por fragmentos."); continue; }
                var text = await File.ReadAllTextAsync(full, token);
                if (text.AsSpan(0, Math.Min(text.Length, 4096)).Contains('\0')) { output.AppendLine("Error: es un archivo binario."); continue; }
                var start = output.Length;
                var lines = text.Replace("\r\n", "\n").Split('\n');
                var complete = true;
                for (var i = 0; i < lines.Length && complete; i++)
                {
                    if (output.Length - start + lines[i].Length > each)
                    {
                        output.AppendLine($"… recortado en la línea {i + 1} de {lines.Length}; sigue con workspace_read_file y start_line …");
                        complete = false;
                    }
                    else output.Append(i + 1).Append(": ").AppendLine(lines[i]);
                }
                if (complete) OverwriteGuard.Note(full);
                read++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { output.Append("Error: ").AppendLine(error.Message); }
        }
        return new ToolExecution(ClippedContentGuard.Annotate(output.ToString()), Summary: $"Leí {read} de {paths.Count} archivos", Failed: read == 0);
    }

    // ------------------------------------------------------------------ Símbolos

    private static readonly Regex[] CSharpLike = Patterns(
        @"^\s*(?:(?:public|private|protected|internal|static|sealed|abstract|partial|final|readonly|file|open|data|export)\s+)*(?:class|interface|struct|enum|record(?:\s+(?:class|struct))?|object|@interface)\s+(?<name>\w+)",
        @"^\s*(?:(?:public|private|protected|internal|static|async|override|virtual|sealed|abstract|partial|extern|unsafe|new|final|synchronized|suspend|open)\s+)+(?:fun\s+(?<name>\w+)|(?:[\w<>\[\],.?()]+\s+)*?(?<name>\w+)\s*(?:<[^>]+>)?)\s*\(",
        @"^\s*fun\s+(?:<[^>]+>\s*)?(?:\w+\.)?(?<name>\w+)\s*\(");
    private static readonly Regex[] Script = Patterns(
        @"^\s*(?:export\s+)?(?:default\s+)?(?:declare\s+)?(?:abstract\s+)?(?:async\s+)?(?:function\s*\*?|class|interface|type|enum|namespace)\s+(?<name>[\w$]+)",
        @"^\s*(?:export\s+)?(?:const|let|var)\s+(?<name>[\w$]+)\s*(?::[^=]+)?=\s*(?:async\s*)?(?:\(|function\b|[\w$]+\s*=>|(?:React\.)?(?:memo|forwardRef|lazy)\b|define\w+\()",
        @"^\s+(?:(?:public|private|protected|static|async|get|set|readonly|override)\s+)*(?<name>(?!(?:if|for|while|switch|catch|return|function|with)\b)[\w$#]+)\s*\([^;]*\)\s*(?::\s*[^{=]+)?\{\s*$");
    private static readonly Dictionary<string, Regex[]> Languages = new(StringComparer.OrdinalIgnoreCase)
    {
        [".cs"] = CSharpLike, [".java"] = CSharpLike, [".kt"] = CSharpLike,
        [".js"] = Script, [".mjs"] = Script, [".cjs"] = Script, [".jsx"] = Script, [".ts"] = Script, [".tsx"] = Script, [".vue"] = Script, [".svelte"] = Script,
        [".py"] = Patterns(@"^\s*(?:async\s+)?(?:def|class)\s+(?<name>\w+)"),
        [".php"] = Patterns(@"^\s*(?:(?:abstract|final|public|private|protected|static|readonly)\s+)*(?:class|interface|trait|enum|function)\s+&?(?<name>\w+)"),
        [".go"] = Patterns(@"^func\s+(?:\([^)]*\)\s*)?(?<name>\w+)", @"^type\s+(?<name>\w+)"),
        [".rs"] = Patterns(@"^\s*(?:pub(?:\([^)]*\))?\s+)?(?:(?:async|unsafe|const)\s+)*(?:fn|struct|enum|trait|mod|type)\s+(?<name>\w+)", @"^\s*impl(?:<[^>]*>)?\s+(?<name>[^{]+)"),
        [".rb"] = Patterns(@"^\s*(?:def|class|module)\s+(?<name>[\w.:?!]+)"),
        [".swift"] = Patterns(@"^\s*(?:(?:public|private|internal|open|final|static|override|mutating)\s+)*(?:func|class|struct|enum|protocol|extension|actor)\s+(?<name>\w+)"),
        [".dart"] = Patterns(@"^\s*(?:abstract\s+)?(?:class|mixin|enum|extension)\s+(?<name>\w+)", @"^\s*(?:static\s+)?[\w<>?,\s]+\s+(?<name>(?!(?:if|for|while|switch|catch|return)\b)\w+)\s*\([^;]*\)\s*(?:async\s*)?(?:\{|=>)"),
        [".sql"] = Patterns(@"^\s*create\s+(?:or\s+replace\s+)?(?:unique\s+)?(?:table|view|function|procedure|trigger|index)\s+(?:if\s+not\s+exists\s+)?(?<name>[\w.`""\[\]]+)"),
        [".md"] = Patterns(@"^#{1,4}\s+(?<name>.+)$")
    };

    static CodeTools()
    {
        var native = Patterns(@"^\s*(?:typedef\s+)?(?:class|struct|enum(?:\s+class)?|union|namespace)\s+(?<name>\w+)(?!.*;\s*$)",
            @"^(?!\s|#|return\b|else\b)[\w:<>*&,\s~]*?[\s*&](?<name>[\w:~]+)\s*\([^;]*$");
        foreach (var extension in new[] { ".c", ".cc", ".cpp", ".h", ".hpp" }) Languages[extension] = native;
    }

    private static Regex[] Patterns(params string[] patterns) => patterns
        .Select(p => new Regex(p, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))).ToArray();

    private sealed record Symbol(string Name, int Line, string Text);

    private static List<Symbol> Symbols(string file, string[] lines)
    {
        var result = new List<Symbol>();
        if (!Languages.TryGetValue(Path.GetExtension(file), out var patterns)) return result;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (line.Length is 0 or > 1_000) continue;
            foreach (var pattern in patterns)
            {
                Match match;
                try { match = pattern.Match(line); } catch (RegexMatchTimeoutException) { continue; }
                if (!match.Success) continue;
                result.Add(new Symbol(match.Groups["name"].Value.Trim(), i + 1, line.Length > 180 ? line[..180] + "…" : line));
                break;
            }
        }
        return result;
    }

    private static string[]? ReadLines(string file)
    {
        try
        {
            if (new FileInfo(file).Length is 0 or > 2_000_000) return null;
            var text = File.ReadAllText(file);
            return text.AsSpan(0, Math.Min(text.Length, 4096)).Contains('\0') ? null : text.Split('\n');
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static ToolExecution Outline(string workspace, JsonElement args, CancellationToken token)
    {
        var target = Allowed(workspace, ToolHelpers.GetString(args, "path") ?? ".");
        var single = File.Exists(target);
        if (!single && !Directory.Exists(target)) return Fail("la ruta no existe.");
        if (single && !Languages.ContainsKey(Path.GetExtension(target)))
            return Fail($"no sé extraer símbolos de {Path.GetExtension(target)}; usa workspace_read_file.");
        var output = new StringBuilder();
        int files = 0, symbols = 0;
        foreach (var file in single ? new[] { target } : (IEnumerable<string>)FileSearchTools.EnumerateFiles(workspace, target).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            // En una carpeta, los títulos de la documentación taparían el código.
            if (!Languages.ContainsKey(Path.GetExtension(file)) || !single && Path.GetExtension(file).Equals(".md", StringComparison.OrdinalIgnoreCase)) continue;
            if (ReadLines(file) is not { } lines || Symbols(file, lines) is not { Count: > 0 } found) continue;
            files++;
            symbols += found.Count;
            output.Append(Relative(workspace, file)).Append(" (").Append(lines.Length).AppendLine(" líneas)");
            foreach (var symbol in found) output.Append("  ").Append(symbol.Line).Append(": ").AppendLine(symbol.Text);
            if (output.Length > MaxOutput) { output.AppendLine("… esquema recortado; pide una carpeta o un archivo concreto …"); break; }
        }
        return new ToolExecution(symbols == 0 ? "No se encontraron símbolos." : output.ToString(), Summary: $"{symbols} símbolos en {files} archivos");
    }

    private static ToolExecution FindSymbol(string workspace, JsonElement args, CancellationToken token)
    {
        var name = ToolHelpers.GetString(args, "symbol")?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 200) return Fail("falta symbol.");
        var directory = Allowed(workspace, ToolHelpers.GetString(args, "directory") ?? ".");
        if (!Directory.Exists(directory)) return Fail("la carpeta no existe.");
        var word = new Regex(@"(?<![\w$])" + Regex.Escape(name) + @"(?![\w$])", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
        List<string> definitions = [], uses = [];
        var total = 0;
        foreach (var file in FileSearchTools.EnumerateFiles(workspace, directory))
        {
            token.ThrowIfCancellationRequested();
            if (ReadLines(file) is not { } lines) continue;
            HashSet<int>? defined = null;
            for (var i = 0; i < lines.Length; i++)
            {
                if (!lines[i].Contains(name, StringComparison.Ordinal) || !word.IsMatch(lines[i])) continue;
                defined ??= Symbols(file, lines).Where(s => s.Name == name).Select(s => s.Line).ToHashSet();
                var text = lines[i].Trim();
                var entry = $"{Relative(workspace, file)}:{i + 1}: {(text.Length > 220 ? text[..220] + "…" : text)}";
                if (defined.Contains(i + 1)) definitions.Add(entry);
                else if (++total <= 150) uses.Add(entry);
            }
        }
        if (definitions.Count + total == 0) return new ToolExecution($"«{name}» no aparece en el proyecto.", Summary: "Sin resultados");
        return new ToolExecution($"Definiciones ({definitions.Count}):\n{(definitions.Count == 0 ? "ninguna reconocida" : string.Join('\n', definitions))}\n\nUsos ({total}):\n{string.Join('\n', uses)}"
            + (total > uses.Count ? $"\n… {total - uses.Count} usos más; acota directory …" : string.Empty),
            Summary: $"{definitions.Count} definiciones y {total} usos de «{name}»");
    }

    // ------------------------------------------------------------------ Git

    private static readonly string[] WithoutSecrets = [".", .. new[] { ".env", ".env.*", "*.pem", "*.pfx", "*.p12", "*.key", ".npmrc", ".netrc", "id_rsa", "id_ed25519" }
        .Select(name => $":(exclude,glob)**/{name}"), .. new[] { ".ssh", ".aws", "secrets", "credentials" }.Select(name => $":(exclude,glob)**/{name}/**")];

    private static async Task<ToolExecution> GitAsync(string workspace, JsonElement args, CancellationToken token)
    {
        var action = ToolHelpers.GetString(args, "action");
        var reference = ToolHelpers.GetString(args, "ref")?.Trim();
        // Sin guion inicial: un "ref" nunca puede convertirse en una opción de Git.
        if (!string.IsNullOrEmpty(reference) && !Regex.IsMatch(reference, @"^[\p{L}\p{N}_@][\p{L}\p{N}_@./~^{}\-]*$")) return Fail("ref no es válido.");
        var path = ToolHelpers.GetString(args, "path");
        var scoped = !string.IsNullOrWhiteSpace(path) && path.Trim() is not ".";
        string[] scope = scoped ? [Path.GetRelativePath(workspace, Allowed(workspace, path)).Replace('\\', '/')] : WithoutSecrets;
        // Los patrones de exclusión necesitan pathspecs normales; una ruta concreta se trata literalmente.
        string[] mode = scoped ? [] : ["--no-literal-pathspecs"];
        string[] target = string.IsNullOrEmpty(reference) ? [] : [reference];
        string[] safe = ["--no-ext-diff", "--no-textconv"];
        string[]? command = action switch
        {
            "status" => ["status", "--short", "--branch", "--", .. scope],
            "diff" => ["diff", .. safe, "--stat", "--patch", .. ToolHelpers.GetBool(args, "staged") ? new[] { "--cached" } : target.Length == 0 ? ["HEAD"] : [], .. target, "--", .. scope],
            "log" => ["log", "-n", "30", "--date=short", "--pretty=format:%h %ad %an · %s", .. target, "--", .. scope],
            "show" => ["show", .. safe, "--stat", "--patch", "--date=short", .. target.Length == 0 ? ["HEAD"] : target, "--", .. scope],
            "blame" when scoped => ["blame", "--date=short", .. target, "--", .. scope],
            _ => null
        };
        if (command is null) return Fail(action == "blame" ? "blame necesita path." : "action debe ser status, diff, log, show o blame.");
        var result = await GitService.RunAsync(workspace, token, [.. mode, "-c", "core.fsmonitor=false", .. command]);
        // Repositorio sin commits: no hay HEAD con el que comparar.
        if (!result.Ok && action == "diff" && target.Length == 0)
            result = await GitService.RunAsync(workspace, token, [.. mode, "-c", "core.fsmonitor=false", "diff", .. safe, "--", .. scope]);
        if (!result.Ok) return Fail(result.Error.Trim());
        var text = result.Output.TrimEnd();
        return new ToolExecution(text.Length == 0 ? "Sin resultados: no hay cambios ni entradas." : ToolArguments.LimitHeadTail(text, MaxOutput),
            Summary: $"git {action}: {(text.Length == 0 ? 0 : text.Split('\n').Length)} líneas");
    }

    // ------------------------------------------------------------------ Imágenes y archivos

    private static ToolExecution ViewImage(string workspace, JsonElement args)
    {
        var path = ToolHelpers.GetString(args, "path");
        if (string.IsNullOrWhiteSpace(path)) return Fail("falta path.");
        var full = Allowed(workspace, path);
        if (!File.Exists(full)) return Fail("la imagen no existe.");
        if (Path.GetExtension(full).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp")) return Fail("formato no compatible; usa png, jpg, gif, webp o bmp.");
        var size = new FileInfo(full).Length;
        if (size > 8_000_000) return Fail("la imagen supera 8 MB.");
        return new ToolExecution($"Imagen {Relative(workspace, full)} ({size / 1024.0:N0} KB) adjuntada en el mensaje siguiente.",
            Summary: $"Imagen «{Relative(workspace, full)}» enviada al modelo", Images: [full]);
    }

    private static async Task<ToolExecution> ManageAsync(AppState state, JsonElement args, Func<string, string, Task<bool>> confirm)
    {
        if (!AgentToolService.CanEdit(state.PermissionMode)) return "Acción bloqueada: elige un modo de autonomía que permita editar archivos.";
        var workspace = state.WorkspacePath;
        var action = ToolHelpers.GetString(args, "action");
        if (action is not ("move" or "copy" or "mkdir" or "delete")) return Fail("action debe ser move, copy, mkdir o delete.");
        var source = Allowed(workspace, ToolHelpers.GetString(args, "path"));
        if (Relative(workspace, source) == ".") return Fail("no se puede actuar sobre la carpeta raíz del proyecto.");
        var isDirectory = Directory.Exists(source);
        if (action != "mkdir" && !isDirectory && !File.Exists(source)) return Fail("la ruta de origen no existe.");
        string? destination = null;
        if (action is "move" or "copy")
        {
            var requested = ToolHelpers.GetString(args, "destination");
            if (string.IsNullOrWhiteSpace(requested)) return Fail("falta destination.");
            destination = Allowed(workspace, requested);
            // "mover a la carpeta X" conserva el nombre del archivo, salvo cuando solo cambian las mayúsculas.
            var sameName = destination.Equals(source, StringComparison.OrdinalIgnoreCase);
            if (Directory.Exists(destination) && !sameName) destination = Allowed(workspace, Path.Combine(Relative(workspace, destination), Path.GetFileName(source)));
            if (destination == source) return Fail("el origen y el destino son la misma ruta.");
            if (!sameName && (File.Exists(destination) || Directory.Exists(destination))) return Fail("el destino ya existe; no se sobrescribe.");
            if (sameName && action == "copy") return Fail("el origen y el destino son la misma ruta.");
            if (isDirectory && action == "copy") return Fail("copy solo admite archivos.");
            if (isDirectory && destination.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return Fail("no se puede mover una carpeta dentro de sí misma.");
        }
        else if (action == "mkdir" && File.Exists(source)) return Fail("ya existe un archivo con ese nombre.");

        var from = Relative(workspace, source);
        var to = destination is null ? null : Relative(workspace, destination);
        var summary = action switch
        {
            "move" => $"Mover {from} → {to}",
            "copy" => $"Copiar {from} → {to}",
            "mkdir" => $"Crear la carpeta {from}",
            _ => $"Enviar a la Papelera {(isDirectory ? "la carpeta" : "el archivo")} {from}"
        };
        if (action == "delete" && isDirectory)
        {
            var count = Directory.EnumerateFiles(source, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).Take(10_001).Count();
            summary += $" con {(count > 10_000 ? "más de 10.000" : count)} archivos";
        }
        // Borrar una carpeta entera se confirma siempre que las barreras estén activas, también en Acceso total.
        var guarded = action == "delete" && isDirectory && state.GuardrailsEnabled;
        if ((guarded || state.PermissionMode == "assisted") && !await confirm(guarded ? "guardrail:Borrar carpeta" : "Gestionar archivos", summary))
            return "El usuario rechazó la operación.";

        var scratch = action == "delete" && !isDirectory && IsScratchCapture(workspace, source);
        switch (action)
        {
            case "mkdir": Directory.CreateDirectory(source); break;
            case "delete":
                if (isDirectory)
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(source, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                else
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(source, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                break;
            default:
                Directory.CreateDirectory(Path.GetDirectoryName(destination!)!);
                if (action == "copy") File.Copy(source, destination!);
                else if (!isDirectory) File.Move(source, destination!);
                else if (!source.Equals(destination, StringComparison.OrdinalIgnoreCase)) Directory.Move(source, destination!);
                else
                {
                    // Windows no renombra una carpeta si solo cambian las mayúsculas.
                    var temporary = source + "." + Guid.NewGuid().ToString("N")[..8];
                    Directory.Move(source, temporary);
                    Directory.Move(temporary, destination!);
                }
                if (File.Exists(destination)) OverwriteGuard.Note(destination!);
                break;
        }
        return scratch
            ? new ToolExecution($"Hecho: {summary}. Era una captura temporal que el proyecto no usa: no hace falta volver a comprobar nada por esto.", Summary: summary)
            : new ToolExecution("Hecho: " + summary, Changed: action != "mkdir", Summary: summary);
    }

    /// <summary>
    /// Captura temporal: algo de la carpeta de Playwright, o una imagen suelta en la raíz que ningún archivo del proyecto nombra.
    /// Borrarla no cambia el proyecto, así que no obliga a repetir las comprobaciones. Ante la duda, cuenta como cambio.
    /// </summary>
    private static bool IsScratchCapture(string workspace, string file)
    {
        var relative = Relative(workspace, file).Replace('\\', '/');
        if (relative.StartsWith(".playwright-mcp/", StringComparison.OrdinalIgnoreCase)) return true;
        if (relative.Contains('/') || Path.GetExtension(file).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".webp")) return false;
        var name = Path.GetFileNameWithoutExtension(file);
        try
        {
            var read = 0;
            foreach (var other in FileSearchTools.EnumerateFiles(workspace, workspace))
            {
                if (Path.GetExtension(other).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".ico" or ".avif" or ".mp4" or ".webm" or ".woff" or ".woff2" or ".ttf" or ".zip" or ".pdf") continue;
                if (++read > 1_500 || new FileInfo(other).Length > 2_000_000 || File.ReadAllText(other).Contains(name, StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}
