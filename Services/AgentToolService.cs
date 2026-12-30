using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NexoraAI.ComputerUse;

namespace NexoraAI.Services;

public sealed record ToolExecution(string Text, bool Changed = false, CheckResult? Check = null, string? Summary = null,
    string? ChangedPath = null, string? ChangedHash = null, bool Failed = false, IReadOnlyList<string>? Images = null,
    IReadOnlyList<string>? Touched = null)
{
    public static implicit operator ToolExecution(string text) => new(text);

    public static string DescribeOutput(string? toolName, string? text)
    {
        if (!string.IsNullOrWhiteSpace(text)) return text;
        return toolName switch
        {
            "workspace_list_files" => "No se encontraron archivos ni carpetas visibles.",
            "workspace_read_file" => "El archivo no contiene texto visible.",
            _ => "La herramienta no devolvió texto."
        };
    }
}

/// <summary>Módulo de herramientas adicional (MCP, terminal, búsqueda, plan…) que el motor expone al modelo.</summary>
public interface IToolExecutor
{
    IEnumerable<JsonElement> GetDefinitions(AppState state);
    bool Handles(string toolName);
    Task<ToolExecution> ExecuteAsync(ChatToolCall call, AppState state, Func<string, string, Task<bool>> confirm, CancellationToken cancellationToken);
}

public sealed class AgentToolService(DesktopAutomationService desktop)
{
    public List<IToolExecutor> Extensions { get; } = [];

    internal static bool CanEdit(string mode) => mode is "assisted" or "autonomous" or "full";

    public IReadOnlyList<JsonElement> GetToolDefinitions(AppState state)
    {
        var mode = state.ComputerUseEnabled && state.PermissionMode is "autonomous" or "full" or "assisted"
            ? state.PermissionMode + "+computer" : state.PermissionMode;
        var native = state.FileSystemEnabled || mode.Contains("computer", StringComparison.Ordinal)
            ? GetToolDefinitions(state.FileSystemEnabled ? state.WorkspacePath : string.Empty, mode)
            : [];
        var all = native.ToList();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var definition in all) names.Add(definition.GetProperty("function").GetProperty("name").GetString()!);
        foreach (var extension in Extensions)
        {
            foreach (var definition in extension.GetDefinitions(state))
            {
                var name = definition.GetProperty("function").GetProperty("name").GetString()!;
                if (names.Add(name)) all.Add(definition);
            }
        }
        return all;
    }
    private const int MaxReadBytes = 2_000_000;
    private const int MaxWriteBytes = 2_000_000;
    private const int MaxEditBytes = 20_000_000;
    private const int MaxSearchEntries = 25_000;
    private const long MaxSearchBytes = 64_000_000;
    private readonly DesktopAutomationService _desktop = desktop;
    internal DesktopAutomationService Desktop => _desktop;
    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", "node_modules", "bin", "obj", "dist", "build", ".nexora",
        ".turbo", ".cache", ".pnpm-store", "coverage", ".angular", ".svelte-kit", ".vercel",
        ".nuxt", ".output", ".parcel-cache", "vendor"
    };
    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".webp", ".avif", ".tif", ".tiff", ".heic",
        ".pdf", ".zip", ".7z", ".rar", ".tar", ".gz", ".bz2", ".xz", ".zst", ".exe", ".dll", ".so", ".dylib",
        ".obj", ".o", ".pdb", ".class", ".jar", ".wasm", ".mp3", ".wav", ".ogg", ".flac", ".mp4", ".mov", ".avi",
        ".db", ".sqlite", ".sqlite3", ".bin", ".psd", ".ai", ".sketch", ".woff", ".woff2", ".ttf", ".otf", ".eot"
    };

    public IReadOnlyList<JsonElement> GetToolDefinitions(string workspace, string permissionMode)
    {
        var hasWorkspace = !string.IsNullOrWhiteSpace(workspace) && Directory.Exists(workspace);
        var definitions = new List<string>();
        if (hasWorkspace)
        {
            definitions.AddRange([
                """{"type":"function","function":{"name":"workspace_list_files","description":"Lista archivos del proyecto y omite credenciales, dependencias y compilaciones. Usa offset y limit para recorrer carpetas grandes por páginas.","parameters":{"type":"object","properties":{"directory":{"type":"string","description":"Ruta relativa a la raiz seleccionada; usa . para la raiz. No inventes subcarpetas."},"offset":{"type":"integer","minimum":0},"limit":{"type":"integer","minimum":1,"maximum":1000}},"additionalProperties":false}}}""",
                """{"type":"function","function":{"name":"workspace_read_file","description":"Lee cualquier archivo de texto. Para archivos grandes usa start_line y line_count por fragmentos.","parameters":{"type":"object","properties":{"path":{"type":"string","description":"Ruta relativa a la raiz del proyecto seleccionado; si no se indica una subcarpeta, guarda directamente en la raiz."},"start_line":{"type":"integer","minimum":1},"line_count":{"type":"integer","minimum":1,"maximum":300}},"required":["path"],"additionalProperties":false}}}""",
                """{"type":"function","function":{"name":"workspace_search","description":"Busca texto literal y devuelve ruta y línea. Los resultados tienen límite.","parameters":{"type":"object","properties":{"query":{"type":"string"},"directory":{"type":"string","description":"Ruta relativa a la raiz seleccionada; usa . para la raiz. No inventes subcarpetas."}},"required":["query"],"additionalProperties":false}}}"""
            ]);
        }
        var computer = permissionMode == "computer-use" || permissionMode.EndsWith("+computer", StringComparison.Ordinal);
        permissionMode = permissionMode.Replace("+computer", string.Empty);
        if (hasWorkspace && CanEdit(permissionMode))
        {
            definitions.Add("""{"type":"function","function":{"name":"workspace_write_file","description":"Crea o reemplaza archivos de texto de cualquier extensión (incluidos SVG, SCSS, JSONC y archivos de configuración); rechaza formatos binarios conocidos, conserva respaldo y devuelve diferencias.","parameters":{"type":"object","properties":{"path":{"type":"string","description":"Ruta relativa a la raiz del proyecto seleccionado; si no se indica una subcarpeta, guarda directamente en la raiz."},"content":{"type":"string"}},"required":["path","content"],"additionalProperties":false}}}""");
            definitions.Add("""{"type":"function","function":{"name":"workspace_edit_file","description":"Reemplaza una coincidencia exacta y única dentro de un archivo existente. Lee primero el fragmento.","parameters":{"type":"object","properties":{"path":{"type":"string","description":"Ruta relativa a la raiz del proyecto seleccionado; si no se indica una subcarpeta, guarda directamente en la raiz."},"old_text":{"type":"string"},"new_text":{"type":"string"},"replace_all":{"type":"boolean","description":"Reemplaza todas las apariciones, p. ej. para renombrar."}},"required":["path","old_text","new_text"],"additionalProperties":false}}}""");
            definitions.Add("""{"type":"function","function":{"name":"workspace_multi_edit","description":"Aplica varios reemplazos a un mismo archivo en una sola llamada, en orden. Si uno falla no se guarda ninguno. Prefiérelo a varias llamadas seguidas de workspace_edit_file.","parameters":{"type":"object","properties":{"path":{"type":"string","description":"Ruta relativa a la raiz del proyecto seleccionado."},"edits":{"type":"array","minItems":1,"maxItems":50,"items":{"type":"object","properties":{"old_text":{"type":"string"},"new_text":{"type":"string"},"replace_all":{"type":"boolean"}},"required":["old_text","new_text"],"additionalProperties":false}}},"required":["path","edits"],"additionalProperties":false}}}""");
            definitions.Add(ProjectChecks.ToolDefinition(workspace));
        }
        if (computer)
        {
            definitions.AddRange([
                """{"type":"function","function":{"name":"computer_observe_controls","description":"Inspecciona controles visibles de una ventana obtenida con computer_list_windows, sin leer el contenido de campos editables.","parameters":{"type":"object","properties":{"window_id":{"type":"string"}},"required":["window_id"],"additionalProperties":false}}}""",
                """{"type":"function","function":{"name":"computer_list_windows","description":"Enumera las ventanas accesibles abiertas en Windows.","parameters":{"type":"object","properties":{},"additionalProperties":false}}}""",
                """{"type":"function","function":{"name":"computer_activate_window","description":"Activa una ventana que apareció en la observación más reciente.","parameters":{"type":"object","properties":{"window_id":{"type":"string"}},"required":["window_id"],"additionalProperties":false}}}""",
                """{"type":"function","function":{"name":"computer_invoke_control","description":"Activa un control UI Automation observado; requiere confirmación del usuario.","parameters":{"type":"object","properties":{"control_id":{"type":"string"}},"required":["control_id"],"additionalProperties":false}}}""",
                """{"type":"function","function":{"name":"computer_set_control_text","description":"Establece texto en un control accesible observado; no admite campos de contraseña y requiere confirmación.","parameters":{"type":"object","properties":{"control_id":{"type":"string"},"text":{"type":"string"}},"required":["control_id","text"],"additionalProperties":false}}}"""
            ]);
        }
        return definitions.Select(definition =>
        {
            using var document = JsonDocument.Parse(definition);
            return document.RootElement.Clone();
        }).ToArray();
    }

    public async Task<ToolExecution> ExecuteAsync(
        ChatToolCall call,
        AppState state,
        Func<string, string, Task<bool>> confirm,
        CancellationToken cancellationToken)
    {
        // Las extensiones (MCP, terminal…) interpretan sus propios argumentos: se despachan antes de exigir JSON aquí.
        if (!call.Function.Name.StartsWith("workspace_", StringComparison.Ordinal) && ClippedContentGuard.CheckArguments(call.Function.Arguments) is { } clippedCall) return clippedCall;
        foreach (var extension in Extensions)
            if (extension.Handles(call.Function.Name))
                return await extension.ExecuteAsync(call, state, confirm, cancellationToken);
        using var args = ToolArguments.Parse(call.Function.Arguments);
        var root = args.RootElement;
        var mode = state.PermissionMode;
        var computerAllowed = mode == "computer-use" || state.ComputerUseEnabled;
        switch (call.Function.Name)
        {
            case "workspace_list_files":
            {
                var relative = ToolArguments.GetString(root, "directory") ?? string.Empty;
                var directory = ResolveWorkspacePath(state.WorkspacePath, relative);
                if (!Directory.Exists(directory)) return "Error: la carpeta no existe.";
                if (IsSecretPath(state.WorkspacePath, directory)) return "Error: la ruta está protegida.";
                var allEntries = Directory.EnumerateFileSystemEntries(directory)
                    .Where(entry => !IgnoredDirectories.Contains(Path.GetFileName(entry)) && !IsSecretPath(state.WorkspacePath, entry) && !IsReparsePoint(entry))
                    .OrderBy(entry => entry, StringComparer.OrdinalIgnoreCase).ToArray();
                if (allEntries.Length == 0) return ToolExecution.DescribeOutput(call.Function.Name, string.Empty);
                var offset = Math.Clamp(ToolArguments.GetInt(root, "offset") ?? 0, 0, allEntries.Length);
                var limit = Math.Clamp(ToolArguments.GetInt(root, "limit") ?? 500, 1, 1000);
                var entries = allEntries.Skip(offset).Take(limit)
                    .Select(entry => (Directory.Exists(entry) ? "[carpeta] " : "[archivo] ") + Path.GetRelativePath(state.WorkspacePath, entry));
                return $"Entradas {Math.Min(offset + 1, allEntries.Length)}–{Math.Min(offset + limit, allEntries.Length)} de {allEntries.Length} en esta carpeta. Usa offset para la página siguiente.\n"
                    + ToolExecution.DescribeOutput(call.Function.Name, string.Join("\n", entries));
            }
            case "workspace_read_file":
            {
                var target = ResolveWorkspacePath(state.WorkspacePath, RequiredString(root, "path"));
                if (IsSecretPath(state.WorkspacePath, target)) return "Error: el acceso a archivos de credenciales está bloqueado.";
                var info = new FileInfo(target);
                if (!info.Exists) return "Error: el archivo no existe.";
                OverwriteGuard.Note(target);
                if (!IsSupportedTextFile(target)) return "Error: solo se pueden leer archivos de texto compatibles.";
                if (root.TryGetProperty("start_line", out _) || root.TryGetProperty("line_count", out _))
                    return await ReadLinesAsync(target, root, cancellationToken);
                if (info.Length > MaxReadBytes) return $"Error: archivo de {info.Length} bytes. Usa start_line y line_count para leerlo por partes (máximo {MaxReadBytes:N0} bytes por lectura completa).";
                var content = await File.ReadAllTextAsync(target, cancellationToken);
                return new ToolExecution(ToolExecution.DescribeOutput(call.Function.Name, ClippedContentGuard.Annotate(content)),
                    Summary: ActivityNarration.ReadSummary(AgentActivity.TargetOf(call), content));
            }
            case "workspace_search":
                return await SearchAsync(state.WorkspacePath, root, cancellationToken);
            case "workspace_write_file":
            case "workspace_edit_file":
            case "workspace_multi_edit":
            {
                var isEdit = call.Function.Name != "workspace_write_file";
                if (!CanEdit(mode)) return "Acción bloqueada: elige un modo de autonomía que permita editar archivos.";
                var relative = RequiredString(root, "path");
                var target = ResolveWorkspacePath(state.WorkspacePath, relative);
                if (IsSecretPath(state.WorkspacePath, target)) return "Error: Nexora AI no sobrescribe archivos que parecen contener credenciales.";
                if (!IsSupportedTextFile(target)) return "Error: solo se pueden escribir archivos de texto compatibles.";
                var existed = File.Exists(target);
                var maxFileBytes = isEdit ? MaxEditBytes : MaxWriteBytes;
                if (existed && new FileInfo(target).Length > maxFileBytes)
                    return $"Error: el archivo supera {maxFileBytes:N0} bytes. Usa un parche más pequeño o una herramienta especializada.";
                var original = existed ? await File.ReadAllBytesAsync(target, cancellationToken) : [];
                using var reader = new StreamReader(new MemoryStream(original), new UTF8Encoding(false, true), true);
                var previous = await reader.ReadToEndAsync(cancellationToken);
                var encoding = reader.CurrentEncoding;
                string content;
                string? editNote = null;
                if (isEdit)
                {
                    if (!existed) return "Error: el archivo no existe.";
                    var edits = new List<JsonElement>();
                    if (call.Function.Name == "workspace_edit_file") edits.Add(root);
                    else if (root.TryGetProperty("edits", out var list) && list.ValueKind == JsonValueKind.Array)
                        edits.AddRange(list.EnumerateArray().Where(edit => edit.ValueKind == JsonValueKind.Object));
                    if (edits.Count is 0 or > 50) return "Error: edits debe contener entre 1 y 50 reemplazos con old_text y new_text.";
                    content = previous;
                    for (var number = 1; number <= edits.Count; number++)
                    {
                        var edit = edits[number - 1];
                        var oldText = RequiredString(edit, "old_text");
                        var newText = RequiredString(edit, "new_text");
                        if (previous.Contains("\r\n", StringComparison.Ordinal))
                        {
                            oldText = ToWindowsLines(oldText);
                            newText = ToWindowsLines(newText);
                        }
                        if (oldText.Length > 0 && string.Equals(ToolArguments.GetString(edit, "replace_all"), "true", StringComparison.OrdinalIgnoreCase)
                            && content.Contains(oldText, StringComparison.Ordinal))
                        {
                            content = content.Replace(oldText, newText, StringComparison.Ordinal);
                            continue;
                        }
                        if (!EditMatcher.TryLocate(content, ref oldText, ref newText, out var match, out var matchLength, out var editError))
                            return edits.Count == 1 ? editError : $"Error: no se guardó ningún cambio; falló la edición {number} de {edits.Count}. {editError}";
                        if (EditMatcher.Approximate is { } approximate) editNote = editNote is null ? approximate : editNote + "\n" + approximate;
                        content = content[..match] + newText + content[(match + matchLength)..];
                    }
                }
                else
                {
                    content = RequiredString(root, "content");
                    if (previous.Contains("\r\n", StringComparison.Ordinal)) content = ToWindowsLines(content);
                    if (existed && content != previous && OverwriteGuard.Check(target, Path.GetRelativePath(state.WorkspacePath, target), previous, content) is { } overwriteError) return overwriteError;
                }
                if (ClippedContentGuard.Check(Path.GetRelativePath(state.WorkspacePath, target), previous, content) is { } clippedError) return clippedError;
                if (existed && content == previous) return "Sin cambios: el archivo ya tiene ese contenido.";
                if (content.Contains('\0')) return "Error: el contenido contiene bytes nulos y parece binario.";
                var maxContentBytes = isEdit ? MaxEditBytes : MaxWriteBytes;
                if (encoding.GetByteCount(content) > maxContentBytes) return $"Error: el archivo supera el límite de {maxContentBytes:N0} bytes. Divide el cambio en fragmentos con workspace_edit_file.";
                var preview = CreateDiff(Path.GetRelativePath(state.WorkspacePath, target), previous, content);
                if (mode == "assisted")
                {
                    var review = preview ?? "El diff es demasiado extenso para mostrarlo completo. Revisa el archivo y el fragmento solicitado antes de aceptar.";
                    if (!await confirm("Modificar archivo", $"Ruta: {Path.GetRelativePath(state.WorkspacePath, target)}\n\n{review}")) return "El usuario rechazó la edición del archivo.";
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (ResolveWorkspacePath(state.WorkspacePath, relative) != target || File.Exists(target) != existed)
                    return "Conflicto: el archivo cambió. Vuelve a leerlo antes de editar.";
                if (existed)
                {
                    if (new FileInfo(target).Length != original.Length) return "Conflicto: el tamaño del archivo cambió.";
                    var currentBytes = await File.ReadAllBytesAsync(target, cancellationToken);
                    if (!original.AsSpan().SequenceEqual(currentBytes)) return "Conflicto: el archivo cambió. Vuelve a leerlo antes de editar.";
                }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                string? backup = null;
                if (existed) backup = await CreateBackupAsync(state.WorkspacePath, target, original, cancellationToken);
                var temporary = target + "." + Guid.NewGuid().ToString("N") + ".nexora.tmp";
                try
                {
                    await File.WriteAllTextAsync(temporary, content, encoding, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(temporary, target, overwrite: existed);
                    OverwriteGuard.Note(target);
                }
                finally { try { if (File.Exists(temporary)) File.Delete(temporary); } catch { } }
                var relativePath = Path.GetRelativePath(state.WorkspacePath, target);
                var afterHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(target, cancellationToken)));
                return new ToolExecution($"{(editNote is null ? string.Empty : editNote + "\n")}Archivo guardado: {relativePath}\nRespaldo: {backup ?? "archivo nuevo"}\n{preview ?? "Diff extenso; revisa el archivo."}",
                    Changed: true, ChangedPath: relativePath, ChangedHash: afterHash);
            }
            case "workspace_run_check":
            {
                if (!CanEdit(mode)) return "Acción bloqueada: elige un modo de autonomía que permita ejecutar comprobaciones.";
                var check = RequiredString(root, "check");
                if (!ProjectChecks.Available.Contains(check)) return "Error: comprobación no permitida.";
                if ((mode == "assisted" || (ProjectChecks.NeedsApproval(check) && (mode != "full" || state.GuardrailsEnabled))) &&
                    !await confirm("Ejecutar comprobación", $"Operación: {check}\nCarpeta: {state.WorkspacePath}\n\nSe ejecutará localmente con los permisos de Windows del usuario."))
                    return "El usuario rechazó la ejecución.";
                CheckResult result;
                try
                {
                    result = await ProjectChecks.RunAsync(ResolveWorkspacePath(state.WorkspacePath, ""), check, cancellationToken);
                }
                catch (InvalidOperationException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    result = new CheckResult(check, 127, false, ex.Message);
                }
                return new ToolExecution(result.ToString(), Check: result);
            }
            case "computer_observe_controls":
            {
                if (!computerAllowed) return "Acción bloqueada: activa Control del computador para inspeccionar el escritorio.";
                var windowId = RequiredString(root, "window_id");
                var controls = await _desktop.ObserveAsync(cancellationToken, windowId);
                return JsonSerializer.Serialize(controls.Select(control => new { control.Id, control.Name, control.ControlType, control.AutomationId, control.Application, control.CanInvoke, control.CanSetValue }));
            }
            case "computer_list_windows":
            {
                if (!computerAllowed) return "Acción bloqueada: activa Control del computador para inspeccionar ventanas.";
                return JsonSerializer.Serialize(await _desktop.ObserveWindowsAsync(cancellationToken));
            }
            case "computer_activate_window":
            {
                if (!computerAllowed) return "Acción bloqueada: activa Control del computador.";
                var id = RequiredString(root, "window_id");
                var action = await _desktop.ActivateWindowAsync(id, cancellationToken);
                return JsonSerializer.Serialize(new { action.Succeeded, action.Summary });
            }
            case "computer_invoke_control":
            {
                if (!computerAllowed) return "Acción bloqueada: activa Control del computador.";
                var id = RequiredString(root, "control_id");
                var control = _desktop.DescribeObservedControl(id);
                if (control is null) return "Error: el control ya no es válido; inspecciona de nuevo.";
                if (!await confirm("Confirmar acción de escritorio", $"Aplicación: {control.Application}\nControl: {control.ControlType} · {control.Name}")) return "El usuario rechazó la acción de escritorio.";
                var action = await _desktop.InvokeAsync(id, cancellationToken);
                return JsonSerializer.Serialize(new { action.Succeeded, action.Summary });
            }
            case "computer_set_control_text":
            {
                if (!computerAllowed) return "Acción bloqueada: activa Control del computador.";
                var id = RequiredString(root, "control_id");
                var text = RequiredString(root, "text");
                var control = _desktop.DescribeObservedControl(id);
                if (control is null || !control.CanSetValue) return "Error: el control no permite establecer texto o la observación caducó.";
                if (!await confirm("Confirmar escritura en el escritorio", $"Aplicación: {control.Application}\nControl: {control.Name}\nTexto:\n{text}")) return "El usuario rechazó la escritura.";
                var action = await _desktop.SetValueAsync(id, text, cancellationToken);
                return JsonSerializer.Serialize(new { action.Succeeded, action.Summary });
            }
            case "computer_type_text":
            {
                if (!computerAllowed) return "Acción bloqueada: activa Control del computador.";
                var id = RequiredString(root, "window_id");
                var text = RequiredString(root, "text");
                var windows = await _desktop.ObserveWindowsAsync(cancellationToken);
                var window = windows.FirstOrDefault(item => item.Id == id);
                if (window is null) return "Error: la ventana ya no es válida; inspecciona de nuevo.";
                if (!await confirm("Confirmar escritura en el escritorio", $"Aplicación: {window.Application}\nVentana: {window.Title}\nTexto:\n{text}")) return "El usuario rechazó la escritura.";
                var action = await _desktop.SendTextToWindowAsync(id, text, cancellationToken);
                return JsonSerializer.Serialize(new { action.Succeeded, action.Summary });
            }
            default:
                return "Error: herramienta desconocida.";
        }
    }

    private static string RequiredString(JsonElement root, string property) =>
        ToolArguments.GetString(root, property) ?? throw new InvalidDataException($"Falta el argumento de texto '{property}'.");

    private static string ToWindowsLines(string text) => text.Replace("\r\n", "\n").Replace("\n", "\r\n");

    private static async Task<string> ReadLinesAsync(string path, JsonElement args, CancellationToken token)
    {
        var start = ToolArguments.GetInt(args, "start_line") ?? 1;
        var count = ToolArguments.GetInt(args, "line_count") ?? 100;
        if (start < 1 || count is < 1 or > 300) return "Error: usa un rango de hasta 300 líneas y numeración desde 1.";
        if (new FileInfo(path).Length > 50_000_000) return "Error: el archivo supera el límite de lectura por fragmentos de 50 MB.";
        using var reader = new StreamReader(path);
        var output = new StringBuilder();
        for (var index = 1; index < (long)start + count && await reader.ReadLineAsync(token) is { } text; index++)
        {
            if (index < start) continue;
            if (output.Length + text.Length > 24_000)
            {
                output.AppendLine($"{index}: {text[..Math.Min(text.Length, Math.Max(0, 24_000 - output.Length))]}");
                output.AppendLine("… rango recortado …");
                break;
            }
            output.AppendLine($"{index}: {text}");
        }
        return output.Length == 0 ? "No hay líneas en ese rango." : ClippedContentGuard.Annotate(output.ToString());
    }

    /// <summary>Omite las carpetas sin permiso, pero no las ocultas ni las de sistema.</summary>
    private static readonly EnumerationOptions VisibleEntries = new() { IgnoreInaccessible = true, AttributesToSkip = 0 };

    private static async Task<string> SearchAsync(string workspace, JsonElement args, CancellationToken token)
    {
        var query = RequiredString(args, "query");
        if (query.Length is < 1 or > 300) return "Error: la búsqueda debe tener entre 1 y 300 caracteres.";
        var relative = ToolArguments.GetString(args, "directory") ?? string.Empty;
        var directory = ResolveWorkspacePath(workspace, relative);
        if (!Directory.Exists(directory)) return "Error: la carpeta no existe.";
        if (IsSecretPath(workspace, directory)) return "Error: la ruta está protegida.";
        var pending = new Stack<string>();
        pending.Push(directory);
        var matches = new List<string>();
        var visited = 0;
        long bytes = 0;
        while (pending.TryPop(out var current))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(current, "*", VisibleEntries))
            {
                token.ThrowIfCancellationRequested();
                if (++visited > MaxSearchEntries || bytes > MaxSearchBytes || matches.Count == 60)
                    return string.Join('\n', matches) + "\n… búsqueda limitada; acota la carpeta o el texto …";
                if (IgnoredDirectories.Contains(Path.GetFileName(entry)) || IsReparsePoint(entry) || IsSecretPath(workspace, entry)) continue;
                if (Directory.Exists(entry))
                {
                    pending.Push(entry);
                    continue;
                }
                // Un archivo bloqueado o borrado mientras se busca no debe cancelar el resto de la búsqueda.
                try
                {
                    if (!IsSupportedTextFile(entry)) continue;
                    var length = new FileInfo(entry).Length;
                    if (length > MaxWriteBytes) continue;
                    bytes += length;
                    using var reader = new StreamReader(entry);
                    for (var number = 1; matches.Count < 60 && await reader.ReadLineAsync(token) is { } line; number++)
                    {
                        var index = line.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                        if (index < 0) continue;
                        var offset = Math.Max(0, index - 70);
                        matches.Add($"{Path.GetRelativePath(workspace, entry)}:{number}: {line.Substring(offset, Math.Min(380, line.Length - offset))}");
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        return matches.Count == 0 ? "No se encontraron coincidencias." : string.Join('\n', matches);
    }

    private static string ResolveWorkspacePath(string workspace, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace)) throw new InvalidOperationException("Abre primero un espacio de trabajo.");
        relativePath = ToolArguments.ToWorkspaceRelative(workspace, relativePath);
        if (Path.IsPathRooted(relativePath) || relativePath.Contains(':')) throw new InvalidOperationException($"Solo se aceptan rutas relativas a la carpeta del proyecto ({workspace}); usa por ejemplo index.html o css/app.css.");
        var workspaceInfo = new DirectoryInfo(Path.GetFullPath(workspace));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceInfo.ResolveLinkTarget(true)?.FullName ?? workspaceInfo.FullName));
        var full = Path.GetFullPath(Path.Combine(root, relativePath));
        var rootPrefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!full.Equals(root, StringComparison.OrdinalIgnoreCase) && !full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("La ruta queda fuera del espacio de trabajo.");
        var relative = Path.GetRelativePath(root, full);
        var current = root;
        foreach (var part in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            if (IgnoredDirectories.Contains(part)) throw new InvalidOperationException("La ruta está excluida de las herramientas del agente.");
            current = Path.Combine(current, part);
            if (IsReparsePoint(current)) throw new InvalidOperationException("No se permite atravesar enlaces simbólicos o junctions dentro del espacio de trabajo.");
        }
        return full;
    }

    private static bool IsSecretPath(string workspace, string path)
    {
        var root = Path.GetFullPath(new DirectoryInfo(Path.GetFullPath(workspace)).ResolveLinkTarget(true)?.FullName ?? workspace);
        var relative = Path.GetRelativePath(root, Path.GetFullPath(path));
        var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var protectedDirectories = new HashSet<string>([".ssh", ".aws", ".azure", ".kube", ".config", "secrets", "credentials"], StringComparer.OrdinalIgnoreCase);
        if (segments.Any(protectedDirectories.Contains)) return true;
        return segments.Length > 0 && IsSecretName(segments[^1]);
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return false; }
    }

    private static bool IsSupportedTextFile(string path)
    {
        var extension = Path.GetExtension(path);
        if (BinaryExtensions.Contains(extension)) return false;
        if (!File.Exists(path)) return true;
        try
        {
            using var reader = new StreamReader(path, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
            var sample = new char[8_192];
            var count = reader.Read(sample, 0, sample.Length);
            if (count == 0) return true;
            var control = 0;
            for (var i = 0; i < count; i++)
            {
                if (sample[i] == '\0') return false;
                if (char.IsControl(sample[i]) && sample[i] is not ('\r' or '\n' or '\t' or '\f')) control++;
            }
            return control <= count / 100;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool IsSecretName(string name) => ToolArguments.IsSecretName(name);

    private static async Task<string> CreateBackupAsync(string workspace, string target, byte[] original, CancellationToken cancellationToken)
    {
        var identity = Path.GetFullPath(workspace) + "\n" + Path.GetRelativePath(workspace, target);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..20];
        var backupDirectory = Path.Combine(AppStateStore.DataDirectory, "backups", key);
        Directory.CreateDirectory(backupDirectory);
        var backup = Path.Combine(backupDirectory, $"{DateTimeOffset.Now:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.bak");
        await File.WriteAllBytesAsync(backup, original, cancellationToken);
        return backup;
    }

    private static string? CreateDiff(string path, string before, string after)
    {
        var oldLines = before.Replace("\r\n", "\n").Split('\n');
        var newLines = after.Replace("\r\n", "\n").Split('\n');
        var prefix = 0;
        while (prefix < Math.Min(oldLines.Length, newLines.Length) && oldLines[prefix] == newLines[prefix]) prefix++;
        var suffix = 0;
        while (suffix < Math.Min(oldLines.Length, newLines.Length) - prefix && oldLines[^(suffix + 1)] == newLines[^(suffix + 1)]) suffix++;
        oldLines = oldLines[prefix..(oldLines.Length - suffix)];
        newLines = newLines[prefix..(newLines.Length - suffix)];
        if (oldLines.Length > 1200 || newLines.Length > 1200) return null;
        var lcs = new int[oldLines.Length + 1, newLines.Length + 1];
        for (var i = oldLines.Length - 1; i >= 0; i--)
            for (var j = newLines.Length - 1; j >= 0; j--)
                lcs[i, j] = oldLines[i] == newLines[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        var lines = new List<string> { $"--- a/{path}", $"+++ b/{path}" };
        var oldIndex = 0; var newIndex = 0;
        while (oldIndex < oldLines.Length || newIndex < newLines.Length)
        {
            if (oldIndex < oldLines.Length && newIndex < newLines.Length && oldLines[oldIndex] == newLines[newIndex])
            { oldIndex++; newIndex++; }
            else if (oldIndex < oldLines.Length && (newIndex >= newLines.Length || lcs[oldIndex + 1, newIndex] >= lcs[oldIndex, newIndex + 1]))
            { lines.Add($"-{prefix + oldIndex + 1} {oldLines[oldIndex++]}"); }
            else { lines.Add($"+{prefix + newIndex + 1} {newLines[newIndex++]}"); }
            if (lines.Count >= 180) return null;
        }
        var diff = string.Join('\n', lines);
        return diff.Length <= 24_000 ? diff : null;
    }

}

