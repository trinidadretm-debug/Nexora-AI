using System.Text.Json;
using System.Text.Json.Serialization;

namespace NexoraAI.Services;

public sealed class AppState
{
    public string WorkspacePath { get; set; } = string.Empty;
    public string? ProviderId { get; set; }
    public string ProviderName { get; set; } = "OpenAI compatible";
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";
    public string Model { get; set; } = "gpt-4.1-mini";
    public Dictionary<string, string> ModelByProvider { get; set; } = new();
    /// <summary>Leer en voz alta cada mensaje del agente al terminar (en cola, uno tras otro).</summary>
    public bool AutoSpeak { get; set; }
    /// <summary>Motor de voz del narrador: "auto", "local", "gemini", "azure", "google" o "windows".</summary>
    public string VoiceEngine { get; set; } = "auto";
    /// <summary>Versión de las preferencias de voz (1: "gemini" por defecto antiguo pasa a "auto").</summary>
    public int VoicePrefsVersion { get; set; }
    /// <summary>Voz de Gemini (Kore por defecto, la de la primera muestra).</summary>
    public string GeminiVoice { get; set; } = "Kore";
    /// <summary>Voz de Google Cloud Text-to-Speech (la clave se guarda en el Administrador de credenciales).</summary>
    public string GoogleVoice { get; set; } = "es-US-Chirp3-HD-Aoede";
    /// <summary>Voz local gratuita: "mujer" o "hombre".</summary>
    public string LocalVoice { get; set; } = "mujer";
    /// <summary>Voz de Azure Speech (Jorge o Dalia, latinas) y región de su clave.</summary>
    public string AzureVoice { get; set; } = "es-MX-JorgeNeural";
    public string AzureRegion { get; set; } = "eastus";
    /// <summary>Voz de Windows (nombre visible); vacía: la primera latina, de hombre si la hay.</summary>
    public string WindowsVoice { get; set; } = string.Empty;
    /// <summary>Idioma detectado del usuario para la ejecución en curso (no se guarda).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string ReplyLanguage { get; set; } = "español";
    public string Reasoning { get; set; } = "medium";
    public string PermissionMode { get; set; } = "safe";
    public string Theme { get; set; } = "Solarized Dark";
    public string? SelectedTaskId { get; set; }
    public string? SelectedProjectId { get; set; }
    /// <summary>Trabajo en curso; si sigue aquí al abrir, Nexora se cerró a medias y lo retoma sola.</summary>
    public InterruptedRun? Running { get; set; }
    /// <summary>Mensajes en cola que aún no se han enviado.</summary>
    public List<WaitingPrompt> WaitingPrompts { get; set; } = [];
    public List<TaskConversation> Tasks { get; set; } = [];

    // Capacidades del agente (diálogo "MCP + Guardrails").
    public bool McpEnabled { get; set; } = true;
    public bool FileSystemEnabled { get; set; } = true;
    public bool TerminalEnabled { get; set; } = true;
    public bool BrowserEnabled { get; set; }
    public bool ComputerUseEnabled { get; set; }
    public bool GuardrailsEnabled { get; set; } = true;
    /// <summary>Acceso total sin confirmaciones rutinarias (solo se piden las de Guardrails y las de escritorio).</summary>
    public bool FullAutoApprove { get; set; } = true;
    /// <summary>En Acceso total, el agente usa ratón, teclado y capturas sin confirmar cada acción.</summary>
    public bool DesktopAutoApprove { get; set; }
    public string TerminalShell { get; set; } = "pwsh";
    public bool MicaEnabled { get; set; }
    /// <summary>Aviso de Windows al terminar o al necesitar una respuesta, si Nexora no está a la vista.</summary>
    public bool NotifyWhenAway { get; set; } = true;
    /// <summary>Consultar en GitHub si hay una versión más nueva.</summary>
    public bool CheckUpdates { get; set; } = true;
    public bool SidebarVisible { get; set; } = true;
    public bool AutoCompact { get; set; } = true;
    /// <summary>El agente puede delegar tareas a subagentes con otro proveedor o modelo (herramienta subagent_run).</summary>
    public bool SubagentsEnabled { get; set; } = true;
    /// <summary>El agente puede buscar y leer páginas de Internet y probar APIs locales (web_search, web_fetch, http_request).</summary>
    public bool WebEnabled { get; set; } = true;
    /// <summary>Habilidades (SKILL.md) que el usuario ha desactivado, por nombre.</summary>
    public List<string> DisabledSkills { get; set; } = [];
    /// <summary>0 en el agente principal; 1 dentro de un subagente (no puede crear más subagentes). No se guarda.</summary>
    [JsonIgnore] public int SubagentDepth { get; set; }

    /// <summary>Límite de tokens por petición detectado en proveedores en la nube (p. ej. TPM del plan gratuito de Groq).</summary>
    public Dictionary<string, int> TokenBudgetByProvider { get; set; } = new();

    [JsonIgnore]
    public int? MaxOutputTokens { get; set; }

    [JsonIgnore]
    public string ApiKey { get; set; } = string.Empty;
}

public sealed class InterruptedRun
{
    public const int MaxAttempts = 3;
    public string ThreadId { get; set; } = string.Empty;
    public string ProviderId { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    /// <summary>Mensajes de la conversación al empezar: si apenas crecen, cada intento se corta en el mismo punto.</summary>
    public int Messages { get; set; }
    public int Attempts { get; set; }

    /// <summary>Número del intento siguiente; vuelve a 1 si el anterior avanzó.</summary>
    public int NextAttempt(int messages) => messages > Messages + 4 ? 1 : Attempts + 1;
}

public sealed class WaitingPrompt
{
    public string Text { get; set; } = string.Empty;
    public List<string> Files { get; set; } = [];
    public List<string> Images { get; set; } = [];
}

public sealed class TaskConversation
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "Nueva tarea";
    public bool IsPinned { get; set; }
    public bool HasCustomTitle { get; set; }
    public string? WorkspacePath { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    public List<ConversationMessage> Messages { get; set; } = [];

    /// <summary>Resumen del trabajo antiguo (compactación de contexto) y cuántos mensajes cubre.</summary>
    public string? Summary { get; set; }
    public int SummarizedCount { get; set; }
}

public sealed class ConversationMessage
{
    public string Role { get; set; } = "user";
    public string Content { get; set; } = string.Empty;
    public string? ToolCallId { get; set; }
    public string? ToolName { get; set; }
    public string? ToolTarget { get; set; }
    public string? ToolNotice { get; set; }
    public string? ToolSummary { get; set; }
    public int? ToolExitCode { get; set; }
    public bool ToolChanged { get; set; }
    public bool IsInternal { get; set; }
    /// <summary>Rutas locales de imágenes adjuntas (se envían al modelo como image_url en base64).</summary>
    public List<string>? Images { get; set; }
    /// <summary>Mensaje del usuario entregado en mitad de una ejecución (no inicia una ejecución nueva).</summary>
    public bool IsSteer { get; set; }
    public List<ChatToolCall>? ToolCalls { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>Punto de control tomado antes de la ejecución que inicia este mensaje ("git:&lt;sha&gt;" o "files").</summary>
    public string? Checkpoint { get; set; }
    /// <summary>Instantánea Git capturada al terminar esa ejecución; permite preservar ediciones posteriores al deshacer.</summary>
    public string? CheckpointAfter { get; set; }
    public bool CheckpointUndone { get; set; }
    /// <summary>Ruta relativa modificada por la herramienta nativa de archivos.</summary>
    public string? ToolChangedPath { get; set; }
    /// <summary>Hash del archivo justo después de la modificación de la herramienta.</summary>
    public string? ToolChangedHash { get; set; }
}

public sealed class ChatToolCall
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("type")] public string Type { get; set; } = "function";
    [JsonPropertyName("function")] public ChatToolFunction Function { get; set; } = new();

    /// <summary>
    /// Datos extra del proveedor que deben devolverse tal cual en el historial. Gemini 3 incluye aquí
    /// {"google":{"thought_signature":"…"}} y rechaza (HTTP 400) el siguiente turno si falta.
    /// </summary>
    [JsonPropertyName("extra_content")] public System.Text.Json.JsonElement? ExtraContent { get; set; }
}

public sealed class ChatToolFunction
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("arguments")] public string Arguments { get; set; } = "{}";
}

/// <param name="Cut">Por qué quedó a medias la respuesta («length»: límite de tokens; «closed»: se cerró la conexión); null si terminó bien.</param>
public sealed record ChatTurnResult(string Content, IReadOnlyList<ChatToolCall> ToolCalls, string? Cut = null);

public static class AppStateStore
{
    internal static string DataDirectory { get; } = Path.GetFullPath(
        Environment.GetEnvironmentVariable("NEXORA_STATE_DIRECTORY")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexoraAI"));
    private static readonly string StatePath = Path.Combine(DataDirectory, "state.json");
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static async Task<AppState> LoadAsync()
    {
        await Gate.WaitAsync();
        try
        {
            Directory.CreateDirectory(DataDirectory);
            if (!File.Exists(StatePath)) return new AppState();
            await using var stream = File.OpenRead(StatePath);
            return await JsonSerializer.DeserializeAsync<AppState>(stream, JsonOptions) ?? new AppState();
        }
        catch (JsonException)
        {
            // Se conserva el archivo dañado: el siguiente guardado lo sustituiría por los ajustes por defecto.
            KeepDamagedCopy(StatePath);
            return new AppState();
        }
        finally { Gate.Release(); }
    }

    /// <summary>Copia un archivo de configuración ilegible junto al original y devuelve la ruta (null si no se pudo).</summary>
    internal static string? KeepDamagedCopy(string path)
    {
        try
        {
            var copy = $"{path}.danado-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Copy(path, copy, overwrite: true);
            return copy;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    public static async Task SaveAsync(AppState state)
    {
        await Gate.WaitAsync();
        try
        {
            Directory.CreateDirectory(DataDirectory);
            var tempPath = StatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var snapshot = JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions);
                await File.WriteAllBytesAsync(tempPath, snapshot);
                File.Move(tempPath, StatePath, true);
            }
            finally
            {
                try { File.Delete(tempPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        finally { Gate.Release(); }
    }
}


