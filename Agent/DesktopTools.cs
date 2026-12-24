using System.Text.Json;
using NexoraAI.ComputerUse;
using NexoraAI.Services;

namespace NexoraAI.Agent;

/// <summary>
/// Ojos y manos del agente en Windows: captura, ratón, teclado y apertura de programas. Complementa las herramientas
/// computer_* de UI Automation cuando una aplicación no expone sus controles. Todos los títulos de confirmación llevan
/// la palabra «escritorio»: así los reconoce <see cref="AgentEngine.AutoApproves"/>.
/// </summary>
public sealed class DesktopTools(DesktopAutomationService desktop) : IToolExecutor
{
    private static readonly HashSet<string> Terminals = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "powershell_ise", "pwsh", "WindowsTerminal", "conhost", "OpenConsole", "wt", "wsl", "bash", "mintty"
    };
    // Ejecutan código que Guardrails no puede leer: se lanzan escribiendo el comando en una consola o con terminal_run.
    private static readonly HashSet<string> Scripts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta", ".reg", ".scr", ".pif", ".jar", ".py"
    };
    private readonly HashSet<string> _captureProviders = new(StringComparer.OrdinalIgnoreCase);
    private int _actions;
    /// <summary>Línea que se está escribiendo en cada consola: Guardrails la revisa entera aunque llegue por partes.</summary>
    private readonly Dictionary<string, string> _consoleLines = [];

    private static readonly string[] MouseActions = ["click", "double_click", "right_click", "middle_click", "move", "drag", "scroll"];

    public IEnumerable<JsonElement> GetDefinitions(AppState state)
    {
        if (!Enabled(state)) yield break;
        yield return Tool("computer_screenshot", "Captura una ventana (o todas las pantallas si no indicas window_id) y te la muestra para analizarla. Requiere un modelo con visión. Repítela después de actuar para comprobar el resultado.",
            new()
            {
                ["window_id"] = Text("Id de computer_list_windows o computer_open. Recomendado: solo se comparte esa ventana."),
                ["zoom"] = new { type = "array", items = new { type = "integer", minimum = 0 }, minItems = 4, maxItems = 4, description = "[x, y, ancho, alto] de la última captura: amplía esa zona para ver detalles o apuntar a elementos pequeños. Las coordenadas siguientes son de la imagen ampliada." }
            });
        yield return Tool("computer_mouse", "Usa el ratón con tu propio puntero, visible para el usuario. Las coordenadas son píxeles de la última imagen de computer_screenshot; apunta al centro del elemento. Si es pequeño, amplíalo antes con zoom. La respuesta dice qué control había bajo el puntero.",
            new()
            {
                ["action"] = new { type = "string", @enum = MouseActions },
                ["x"] = new { type = "integer", minimum = 0 },
                ["y"] = new { type = "integer", minimum = 0 },
                ["to_x"] = new { type = "integer", minimum = 0, description = "Destino de drag." },
                ["to_y"] = new { type = "integer", minimum = 0, description = "Destino de drag." },
                ["amount"] = new { type = "integer", minimum = -30, maximum = 30, description = "Pasos de scroll: positivo baja, negativo sube." }
            }, "action", "x", "y");
        yield return Tool("computer_keyboard", "Escribe text en el campo que tenga el foco, o pulsa keys. Sirve en cualquier aplicación; haz antes clic en el campo. También en consolas abiertas (cmd, PowerShell, Terminal), aunque para ejecutar comandos y leer su salida es mejor terminal_run. No escribe contraseñas.",
            new()
            {
                ["text"] = Text("Texto que se escribe. Un salto de línea pulsa Intro."),
                ["keys"] = Text("Combinaciones separadas por espacios: «ctrl+s», «ctrl+a delete», «tab tab enter»."),
                ["window_id"] = Text("Ventana de destino; por defecto, la última usada.")
            });
        yield return Tool("computer_open", "Abre un programa (notepad, calc, cmd, powershell…), un archivo o una dirección http(s) en el navegador predeterminado del usuario, con sus sesiones iniciadas. Devuelve su window_id.",
            new() { ["target"] = Text("Nombre o ruta completa del programa, ruta del archivo dentro del proyecto o URL.") }, "target");
    }

    private static bool Enabled(AppState state) => state.ComputerUseEnabled && AgentToolService.CanEdit(state.PermissionMode);
    private static object Text(string description) => new { type = "string", description };
    private static JsonElement Tool(string name, string description, Dictionary<string, object> properties, params string[] required) =>
        ToolHelpers.Definition(name, description, new { type = "object", properties, required, additionalProperties = false });

    public bool Handles(string toolName) => toolName is "computer_screenshot" or "computer_mouse" or "computer_keyboard" or "computer_open";

    public async Task<ToolExecution> ExecuteAsync(ChatToolCall call, AppState state, Func<string, string, Task<bool>> confirm, CancellationToken cancellationToken)
    {
        if (!Enabled(state)) return Fail("activa «Control gráfico de Windows» en MCP + Guardrails y un modo que permita editar.");
        using var args = ToolHelpers.ParseArguments(call.Function.Arguments);
        var root = args.RootElement;
        try
        {
            return call.Function.Name switch
            {
                "computer_screenshot" => await CaptureAsync(root, state, confirm, cancellationToken),
                "computer_mouse" => await MouseAsync(root, confirm, cancellationToken),
                "computer_keyboard" => await KeyboardAsync(root, confirm, cancellationToken),
                _ => await OpenAsync(root, state, confirm, cancellationToken)
            };
        }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException or System.ComponentModel.Win32Exception or IOException)
        {
            return Fail(error.Message);
        }
    }

    private static ToolExecution Fail(string message) => new("Error: " + message, Failed: true);

    // El número distingue pulsaciones iguales legítimas (bajar tres veces) de una acción repetida sin sentido.
    private ToolExecution Done(string summary) => new($"{summary} (acción {Interlocked.Increment(ref _actions)}). Comprueba el resultado con computer_screenshot o computer_observe_controls.", Summary: summary);

    private async Task<ToolExecution> CaptureAsync(JsonElement root, AppState state, Func<string, string, Task<bool>> confirm, CancellationToken token)
    {
        var destination = state.ProviderId + "|" + state.BaseUrl;
        bool known;
        lock (_captureProviders) known = _captureProviders.Contains(destination);
        if (!known)
        {
            if (!await confirm("Compartir capturas del escritorio", $"El agente quiere ver la pantalla. Las capturas se enviarán a: {state.ProviderName} ({state.BaseUrl}).\nPueden mostrar datos privados que tengas abiertos. El permiso vale hasta que cierres Nexora."))
                return "El usuario no permitió las capturas del escritorio.";
            lock (_captureProviders) _captureProviders.Add(destination);
        }
        System.Drawing.Rectangle? zoom = null;
        if (root.TryGetProperty("zoom", out var area) && area.ValueKind == JsonValueKind.Array)
        {
            var values = area.EnumerateArray().Select(v => v.TryGetInt32(out var number) ? number : -1).ToArray();
            if (values.Length != 4 || values.Any(v => v < 0)) return Fail("zoom debe ser [x, y, ancho, alto].");
            zoom = new(values[0], values[1], values[2], values[3]);
        }
        var capture = await desktop.CaptureAsync(ToolHelpers.GetString(root, "window_id"), zoom, token);
        var path = CaptureStore.Save(capture.Png, ".png");
        var what = capture.Window is { } window ? $"«{window.Title}» ({window.Application})" : "todas las pantallas";
        return new($"Captura de {what}: {capture.Width}×{capture.Height} píxeles. Usa coordenadas de esta imagen en computer_mouse.\nGuardada en {path}",
            Summary: $"Captura de {what}", Images: [path]);
    }

    private async Task<ToolExecution> MouseAsync(JsonElement root, Func<string, string, Task<bool>> confirm, CancellationToken token)
    {
        var action = ToolHelpers.GetString(root, "action") ?? string.Empty;
        if (!MouseActions.Contains(action)) return Fail("action debe ser " + string.Join(", ", MouseActions) + ".");
        if (ToolHelpers.GetInt(root, "x") is not { } x || ToolHelpers.GetInt(root, "y") is not { } y) return Fail("faltan x e y.");
        var point = desktop.Locate(x, y);
        DesktopPoint? end = null;
        if (action == "drag")
        {
            if (ToolHelpers.GetInt(root, "to_x") is not { } toX || ToolHelpers.GetInt(root, "to_y") is not { } toY) return Fail("drag necesita to_x y to_y.");
            end = desktop.Locate(toX, toY);
        }
        if (desktop.IsOwnWindow(point.Window) || end is not null && desktop.IsOwnWindow(end.Window))
            return Fail("ese punto pertenece a Nexora AI, que no puede accionar su propia ventana. Captura la aplicación de destino con window_id.");
        var amount = Math.Clamp(ToolHelpers.GetInt(root, "amount") ?? 3, -30, 30);
        var label = action switch
        {
            "double_click" => "Doble clic", "right_click" => "Clic derecho", "middle_click" => "Clic central", "move" => "Mover el ratón",
            "drag" => "Arrastrar", "scroll" => "Desplazar", _ => "Clic"
        };
        var control = await desktop.DescribePointAsync(point);
        await desktop.PointAtAsync(point, token);
        if (!await confirm("Confirmar ratón en el escritorio", $"{label} en ({x}, {y}){(control is null ? string.Empty : ": " + control)}\nEl puntero azul «Nexora» señala el sitio.\nAplicación: {point.Window.Application}\nVentana: {point.Window.Title}"))
            return "El usuario rechazó la acción de escritorio.";
        await desktop.MouseAsync(action, point, end, amount, token);
        return Done($"{label} en ({x}, {y}){(control is null ? string.Empty : $" sobre {control}")} de «{point.Window.Title}»");
    }

    private async Task<ToolExecution> KeyboardAsync(JsonElement root, Func<string, string, Task<bool>> confirm, CancellationToken token)
    {
        var text = ToolHelpers.GetString(root, "text");
        var keys = ToolHelpers.GetString(root, "keys");
        if (string.IsNullOrEmpty(text) == string.IsNullOrWhiteSpace(keys)) return Fail("indica text o keys, solo uno.");
        if (text?.Length > 10_000) return Fail("el texto supera 10.000 caracteres; divídelo.");
        if (keys is not null && string.IsNullOrEmpty(text)) DesktopAutomationService.ParseKeys(keys);
        var window = desktop.KeyboardTarget(ToolHelpers.GetString(root, "window_id"));
        if (desktop.IsOwnWindow(window)) return Fail("Nexora AI no puede escribir en su propia ventana.");
        var details = $"Aplicación: {window.Application}\nVentana: {window.Title}\n" + (string.IsNullOrEmpty(text) ? "Teclas: " + keys : "Texto:\n" + text);
        var line = string.Empty;
        if (!string.IsNullOrEmpty(text))
        {
            if (IsTerminal(window)) _consoleLines.TryGetValue(window.Id, out line);
            line += text;
        }
        var guardrail = line.Length == 0 ? null : Guardrails.Check(line);
        if (!await confirm(guardrail is null ? "Confirmar teclado en el escritorio" : "guardrail:" + guardrail, details))
            return "El usuario rechazó la acción de escritorio.";
        if (string.IsNullOrEmpty(text))
        {
            await desktop.PressKeysAsync(window, keys!, token);
            _consoleLines.Remove(window.Id);
            return Done($"Teclas {keys} en «{window.Title}»");
        }
        await desktop.WriteAsync(window, text, token);
        if (IsTerminal(window)) _consoleLines[window.Id] = line[(line.LastIndexOf('\n') + 1)..];
        return Done($"{text.Length} caracteres enviados a «{window.Title}»");
    }

    private async Task<ToolExecution> OpenAsync(JsonElement root, AppState state, Func<string, string, Task<bool>> confirm, CancellationToken token)
    {
        var target = ResolveTarget(ToolHelpers.GetString(root, "target"), state.WorkspacePath);
        if (!await confirm("Abrir en el escritorio", target)) return "El usuario rechazó la acción de escritorio.";
        var window = await desktop.OpenAsync(target, token);
        return window is null
            ? new($"Se abrió {target}, pero no apareció ninguna ventana nueva delante. Usa computer_list_windows.", Summary: "Abierto sin ventana nueva")
            : new(JsonSerializer.Serialize(new { Summary = $"Se abrió «{window.Title}»", window_id = window.Id, window.Title, window.Application }), Summary: $"Se abrió «{window.Title}»");
    }

    /// <summary>Solo direcciones http(s), archivos del proyecto y programas; los scripts pasan por una consola, donde Guardrails ve el comando.</summary>
    internal static string ResolveTarget(string? value, string workspace)
    {
        var target = value?.Trim().Trim('"') ?? string.Empty;
        if (target.Length == 0) throw new InvalidOperationException("falta target.");
        if (Uri.TryCreate(target, UriKind.Absolute, out var uri) && !uri.IsFile)
            return uri.Scheme is "http" or "https" ? uri.AbsoluteUri : throw new InvalidOperationException("solo se abren direcciones http y https.");
        if (target.StartsWith(@"\\", StringComparison.Ordinal) || target.StartsWith("//", StringComparison.Ordinal))
            throw new InvalidOperationException("no se abren rutas de red.");
        if (Path.IsPathFullyQualified(target))
        {
            if (!File.Exists(target) && !Directory.Exists(target)) throw new InvalidOperationException("esa ruta no existe.");
        }
        else if (ToolHelpers.HasWorkspace(workspace) && (target.IndexOfAny(['/', '\\']) >= 0 || File.Exists(Path.Combine(workspace, target))))
        {
            target = ToolHelpers.Resolve(workspace, target);
            if (!File.Exists(target) && !Directory.Exists(target)) throw new InvalidOperationException("ese archivo no existe en el proyecto.");
        }
        else if (!System.Text.RegularExpressions.Regex.IsMatch(target, @"^[\w][\w .+-]*$"))
            throw new InvalidOperationException("indica solo el nombre del programa, sin argumentos.");
        if (Scripts.Contains(Path.GetExtension(target))) throw new InvalidOperationException("los scripts no se abren desde aquí; ejecútalos con terminal_run o en una consola.");
        if (ToolHelpers.HasWorkspace(workspace) && Path.IsPathFullyQualified(target) && ToolHelpers.IsSecretPath(workspace, target))
            throw new InvalidOperationException("la ruta está protegida porque puede contener credenciales.");
        return target;
    }

    private static bool IsTerminal(DesktopWindow window) => Terminals.Contains(window.Application);
}
