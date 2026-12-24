using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using NexoraAI.Services;

namespace NexoraAI.Agent;

public sealed class McpServerConfig
{
    [JsonIgnore] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("command")] public string? Command { get; set; }
    [JsonPropertyName("args")] public List<string>? Args { get; set; }
    [JsonPropertyName("env")] public Dictionary<string, string>? Env { get; set; }
    [JsonPropertyName("url")] public string? Url { get; set; }
    [JsonPropertyName("headers")] public Dictionary<string, string>? Headers { get; set; }
    [JsonPropertyName("disabled")] public bool Disabled { get; set; }
    /// <summary>Campos de otras aplicaciones ("type", "cwd"…): se conservan al volver a guardar mcp.json.</summary>
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    public string Describe() => !string.IsNullOrWhiteSpace(Url) ? Url! : $"{Command} {string.Join(' ', Args ?? [])}".Trim();
}

/// <summary>Estado observable de un servidor MCP para la barra lateral.</summary>
public sealed partial class McpServerState(McpServerConfig config) : ObservableObject
{
    public McpServerConfig Config { get; } = config;
    public string Name => Config.Name;
    public string Detail => Config.Describe();
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isStarting;
    [ObservableProperty] private int _toolCount;
    [ObservableProperty] private string _status = "○ APAGADO";
    [ObservableProperty] private string? _error;
    internal McpClient? Client { get; set; }
    internal IReadOnlyList<McpToolInfo> Tools { get; set; } = [];
    internal List<string> Logs { get; } = [];
}

/// <summary>Lanza y supervisa los servidores MCP definidos en mcp.json y expone sus herramientas al agente.</summary>
public sealed class McpManager : IToolExecutor, IAsyncDisposable
{
    public static readonly (string Name, string Command, string Args, string Hint)[] Presets =
    [
        ("filesystem", "npx", "-y @modelcontextprotocol/server-filesystem ${workspace}", "Archivos del proyecto (Node.js)"),
        ("git", "uvx", "mcp-server-git --repository ${workspace}", "Repositorio Git (uv / Python)"),
        ("sqlite", "uvx", "mcp-server-sqlite --db-path ${workspace}\\data.db", "Base de datos SQLite (uv / Python)"),
        ("github", "npx", "-y @modelcontextprotocol/server-github", "GitHub (requiere GITHUB_PERSONAL_ACCESS_TOKEN)"),
        ("memory", "npx", "-y @modelcontextprotocol/server-memory", "Memoria persistente en grafo"),
        ("fetch", "uvx", "mcp-server-fetch", "Descarga de páginas web"),
        ("playwright", "npx", "-y @playwright/mcp@latest", "Control de navegador Edge/Chrome (Playwright)"),
    ];

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private readonly Action<Action> _dispatch;
    private string? _workspace;

    public string ConfigPath { get; } = Path.Combine(AppStateStore.DataDirectory, "mcp.json");
    public ObservableCollection<McpServerState> Servers { get; } = [];
    public event Action? InventoryChanged;

    public McpManager(Action<Action> dispatch) => _dispatch = dispatch;

    /// <summary>Aviso si mcp.json estaba dañado: se guardó una copia antes de empezar con la lista vacía.</summary>
    public string? LoadWarning { get; private set; }

    // Copia de la lista: el motor la consulta desde su hilo mientras la interfaz puede añadir o quitar servidores.
    public IEnumerable<McpToolInfo> AllTools => Servers.ToArray().Where(s => s.IsRunning).SelectMany(s => s.Tools);

    public void Load()
    {
        LoadWarning = null;
        Servers.Clear();
        foreach (var config in ReadConfig()) Servers.Add(new McpServerState(config));
    }

    private List<McpServerConfig> ReadConfig()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return [];
            using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath));
            if (!doc.RootElement.TryGetProperty("mcpServers", out var servers) || servers.ValueKind != JsonValueKind.Object) return [];
            var list = new List<McpServerConfig>();
            foreach (var entry in servers.EnumerateObject())
            {
                var config = entry.Value.Deserialize<McpServerConfig>() ?? new McpServerConfig();
                config.Name = entry.Name;
                list.Add(config);
            }
            return list;
        }
        catch (Exception error)
        {
            // Sin esta copia, el siguiente Save() sobrescribiría el archivo y se perderían los servidores.
            var copy = AppStateStore.KeepDamagedCopy(ConfigPath);
            LoadWarning = $"No se pudo leer mcp.json ({error.Message})" + (copy is null ? string.Empty : $" Se guardó una copia en {copy}.");
            return [];
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        var map = Servers.ToDictionary(s => s.Name, s => s.Config);
        var temp = ConfigPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new { mcpServers = map }, JsonOptions));
        File.Move(temp, ConfigPath, overwrite: true);
    }

    public async Task StartAllAsync(string? workspace)
    {
        _workspace = workspace;
        await Task.WhenAll(Servers.Where(s => !s.Config.Disabled).Select(s => StartAsync(s)));
    }

    public async Task RestartForWorkspaceAsync(string? workspace)
    {
        if (string.Equals(_workspace, workspace, StringComparison.OrdinalIgnoreCase)) return;
        _workspace = workspace;
        // Solo los servidores que dependen de la carpeta deben reiniciarse.
        var dependent = Servers.Where(s => s.IsRunning && (s.Config.Args ?? []).Any(a => a.Contains("${workspace}", StringComparison.OrdinalIgnoreCase))).ToList();
        foreach (var server in dependent) { await StopAsync(server); await StartAsync(server); }
    }

    public async Task StartAsync(McpServerState server)
    {
        if (server.IsRunning || server.IsStarting) return;
        _dispatch(() => { server.IsStarting = true; server.Status = "◌ INICIANDO"; server.Error = null; });
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            // El registro se conecta antes del saludo inicial: así se ve por qué falla un servidor que no llega a arrancar.
            void OnLog(string line) { lock (server.Logs) { server.Logs.Add(line); if (server.Logs.Count > 200) server.Logs.RemoveAt(0); } }
            var client = await Task.Run(() => McpClient.ConnectAsync(WithLaunchTweaks(server.Config), _workspace, timeout.Token, OnLog));
            client.ToolsChanged += () => _ = RefreshToolsAsync(server);
            server.Client = client;
            server.Tools = await client.ListToolsAsync(timeout.Token);
            _dispatch(() =>
            {
                server.IsRunning = true;
                server.ToolCount = server.Tools.Count;
                server.Status = "● ACTIVO";
            });
        }
        catch (Exception error)
        {
            if (server.Client is { } client) await client.DisposeAsync();
            server.Client = null;
            _dispatch(() => { server.IsRunning = false; server.Status = "✕ ERROR"; server.Error = error.Message; });
        }
        finally
        {
            _dispatch(() => server.IsStarting = false);
            _dispatch(() => InventoryChanged?.Invoke());
        }
    }

    /// <summary>
    /// Playwright MCP añade a Chrome --disable-blink-features=AutomationControlled, que Chrome muestra como "marca de
    /// línea de comandos no admitida" en una barra amarilla. Solo lo añade si ningún argumento contiene ese texto, así que
    /// se le pasa (sin tocar mcp.json) una configuración con un argumento marcador que Chrome ignora en silencio.
    /// </summary>
    private static McpServerConfig WithLaunchTweaks(McpServerConfig config)
    {
        var args = config.Args ?? [];
        if (!args.Any(a => a.Contains("@playwright/mcp", StringComparison.OrdinalIgnoreCase))
            || args.Any(a => a.StartsWith("--config", StringComparison.OrdinalIgnoreCase)))
            return config;
        try
        {
            var path = Path.Combine(AppStateStore.DataDirectory, "playwright-mcp.json");
            // Opción desconocida para Chrome (la ignora); su valor contiene el texto exacto que Playwright comprueba.
            var launch = new Dictionary<string, object> { ["args"] = new[] { "--nexora-marker=--disable-blink-features" } };
            // El mismo navegador que el usuario tiene como predeterminado, salvo que haya elegido otro en mcp.json.
            if (!args.Any(a => a.StartsWith("--browser", StringComparison.OrdinalIgnoreCase) || a.StartsWith("--executable-path", StringComparison.OrdinalIgnoreCase))
                && DefaultBrowser.LaunchOptions(DefaultBrowser.ExecutablePath()) is { } preferred)
            {
                if (preferred.Channel is { } channel) launch["channel"] = channel;
                if (preferred.Path is { } executable) launch["executablePath"] = executable;
            }
            File.WriteAllText(path, JsonSerializer.Serialize(new { browser = new { launchOptions = launch } }, JsonOptions));
            return new McpServerConfig
            {
                Name = config.Name, Command = config.Command, Env = config.Env, Url = config.Url, Headers = config.Headers,
                Disabled = config.Disabled, Args = [.. args, "--config", path]
            };
        }
        catch { return config; }
    }

    private async Task RefreshToolsAsync(McpServerState server)
    {
        if (server.Client is null) return;
        try
        {
            server.Tools = await server.Client.ListToolsAsync(CancellationToken.None);
            _dispatch(() => { server.ToolCount = server.Tools.Count; InventoryChanged?.Invoke(); });
        }
        catch { }
    }

    public async Task StopAsync(McpServerState server)
    {
        var client = server.Client;
        server.Client = null;
        server.Tools = [];
        if (client is not null) await client.DisposeAsync();
        _dispatch(() =>
        {
            server.IsRunning = false;
            server.ToolCount = 0;
            server.Status = "○ APAGADO";
            InventoryChanged?.Invoke();
        });
    }

    public async Task ToggleAsync(McpServerState server)
    {
        if (server.IsRunning) { await StopAsync(server); server.Config.Disabled = true; }
        else { server.Config.Disabled = false; await StartAsync(server); }
        Save();
    }

    public async Task<McpServerState> AddAsync(McpServerConfig config)
    {
        var existing = Servers.FirstOrDefault(s => s.Name.Equals(config.Name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) { await StopAsync(existing); Servers.Remove(existing); }
        var state = new McpServerState(config);
        Servers.Add(state);
        Save();
        if (!config.Disabled) await StartAsync(state);
        return state;
    }

    public async Task RemoveAsync(McpServerState server)
    {
        await StopAsync(server);
        Servers.Remove(server);
        Save();
    }

    /// <summary>Activa o desactiva el servidor Playwright asociado a la capacidad "Control de navegador".</summary>
    public async Task SetBrowserAsync(bool enabled)
    {
        var server = Servers.FirstOrDefault(s => s.Name == "playwright");
        if (enabled && server is null)
        {
            await AddAsync(new McpServerConfig { Name = "playwright", Command = "npx", Args = ["-y", "@playwright/mcp@latest"] });
            return;
        }
        if (server is null) return;
        if (enabled && !server.IsRunning) { server.Config.Disabled = false; Save(); await StartAsync(server); }
        if (!enabled && server.IsRunning) { await StopAsync(server); server.Config.Disabled = true; Save(); }
    }

    // ---- IToolExecutor ----

    internal static string ToolId(string server, string tool)
    {
        var id = "mcp__" + Regex.Replace(server, "[^a-zA-Z0-9_-]", "_") + "__" + Regex.Replace(tool, "[^a-zA-Z0-9_-]", "_");
        if (id.Length <= 64) return id;
        // Los proveedores admiten 64 caracteres: la huella evita que dos nombres largos parecidos acaben siendo iguales.
        return id[..55] + "_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(server + "\n" + tool)))[..8];
    }

    /// <summary>Los esquemas sin "type" (incluido "{}") se completan: algunos proveedores los rechazan.</summary>
    internal static JsonElement NormalizeSchema(JsonElement schema)
    {
        var node = (schema.ValueKind == JsonValueKind.Object ? JsonNode.Parse(schema.GetRawText()) as JsonObject : null) ?? new JsonObject();
        if (!node.ContainsKey("type")) node["type"] = "object";
        if (!node.ContainsKey("properties")) node["properties"] = new JsonObject();
        return JsonSerializer.SerializeToElement(node);
    }

    public IEnumerable<JsonElement> GetDefinitions(AppState state)
    {
        if (!state.McpEnabled) yield break;
        foreach (var tool in AllTools.ToList())
        {
            var schema = NormalizeSchema(tool.InputSchema);
            var description = $"[MCP {tool.Server}] {tool.Description}";
            yield return ToolHelpers.Definition(ToolId(tool.Server, tool.Name), description.Length > 1000 ? description[..1000] : description, schema);
        }
    }

    public bool Handles(string toolName) => toolName.StartsWith("mcp__", StringComparison.Ordinal);

    public async Task<ToolExecution> ExecuteAsync(ChatToolCall call, AppState state, Func<string, string, Task<bool>> confirm, CancellationToken cancellationToken)
    {
        var server = Servers.ToArray().FirstOrDefault(s => s.IsRunning && s.Tools.Any(t => ToolId(s.Name, t.Name) == call.Function.Name));
        var tool = server?.Tools.First(t => ToolId(server.Name, t.Name) == call.Function.Name);
        if (server?.Client is null || tool is null)
            return new ToolExecution("Error: el servidor MCP de esta herramienta no está activo. No vuelvas a llamarla; usa otra herramienta o pide al usuario que lo active en el panel MCP.", Failed: true);
        if (!server.Client.IsAlive)
            return new ToolExecution($"Error: el servidor MCP «{server.Name}» se cerró inesperadamente. No vuelvas a llamar a sus herramientas; pide al usuario que lo reinicie desde el panel MCP.", Failed: true);

        using var args = ToolHelpers.ParseArguments(call.Function.Arguments);
        var arguments = args.RootElement.GetRawText();
        var guardrail = state.GuardrailsEnabled ? Guardrails.Check(arguments) : null;
        var label = $"mcp:{server.Name}/{tool.Name}";
        if (guardrail is not null)
        {
            if (!await confirm("guardrail:" + guardrail, $"{label}\n{arguments}"))
                return $"Bloqueado por Guardrail ({guardrail}): el usuario rechazó la llamada.";
        }
        else
        {
            if (!await confirm("Confirmar herramienta MCP", $"{label}\n{arguments}\n\nLas herramientas MCP pueden modificar servicios o datos externos."))
                return "El usuario rechazó la herramienta MCP.";
        }

        string text;
        bool isError;
        IReadOnlyList<(string Mime, string Data)> images = [];
        try { (text, isError, images) = await server.Client.CallToolAsync(tool.Name, args.RootElement, cancellationToken); }
        catch (Exception error) when ((error is InvalidOperationException or IOException or TimeoutException or HttpRequestException or JsonException) && !cancellationToken.IsCancellationRequested)
        {
            // Error JSON-RPC (p. ej. argumentos que no cumplen el esquema) o servidor caído.
            text = error.Message + (server.Client.IsAlive ? string.Empty : "\nEl servidor MCP se cerró; pide al usuario que lo reinicie.");
            isError = true;
        }
        // Principio y final: en una instantánea de página la URL, el título y la cabecera están al principio.
        var output = string.IsNullOrWhiteSpace(text) ? "(sin salida)" : ToolArguments.LimitHeadTail(text, 24_000);
        // Los modelos pequeños tienden a inventar selectores CSS en lugar de usar las referencias de la instantánea.
        if (isError && tool.Name.StartsWith("browser_", StringComparison.Ordinal)
            && Regex.IsMatch(output, @"does not match any elements|not found in the current page snapshot|Ref\s+\S+\s+not found|strict mode violation", RegexOptions.IgnoreCase))
            output += "\n\nSugerencia: no adivines selectores. Llama a browser_snapshot y usa el valor ref exacto (por ejemplo e12) "
                + "del elemento tal como aparece en la instantánea. Si el elemento no aparece, la página no lo contiene.";
        var saved = SaveImages(images);
        return new ToolExecution(isError ? "Error MCP: " + output : output, Failed: isError, Images: saved.Count > 0 ? saved : null,
            Changed: !IsReadOnly(tool.Name) && Regex.IsMatch(tool.Name, "write|edit|create|move|delete|patch", RegexOptions.IgnoreCase) && server.Name.Contains("file", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Guarda las imágenes devueltas por el servidor (p. ej. browser_take_screenshot) para que el modelo las vea.</summary>
    internal static List<string> SaveImages(IReadOnlyList<(string Mime, string Data)> images)
    {
        var saved = new List<string>();
        foreach (var (mime, data) in images)
        {
            if (CaptureStore.ExtensionOf(mime) is not { } extension) continue;
            try { saved.Add(CaptureStore.Save(Convert.FromBase64String(data), extension)); }
            catch (Exception error) when (error is FormatException or IOException or InvalidDataException or UnauthorizedAccessException) { }
        }
        return saved;
    }

    private static bool IsReadOnly(string tool) =>
        Regex.IsMatch(tool, "^(read|list|get|search|find|query|describe|show|status|log|diff|fetch|browser_snapshot|browser_console|directory_tree)", RegexOptions.IgnoreCase);

    public async ValueTask DisposeAsync()
    {
        foreach (var server in Servers.ToList())
            if (server.Client is { } client) await client.DisposeAsync();
    }
}
