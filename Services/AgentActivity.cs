using System.Text.Json;

namespace NexoraAI.Services;

internal static class AgentActivity
{
    public static string? TargetOf(ChatToolCall call)
    {
        var key = call.Function.Name switch
        {
            "workspace_list_files" => "directory",
            "workspace_read_file" or "workspace_write_file" or "workspace_edit_file" or "workspace_multi_edit"
                or "fs_manage" or "code_outline" or "view_image" => "path",
            "fs_glob" => "pattern",
            "code_find_symbol" => "symbol",
            "git_inspect" => "action",
            "web_search" => "query",
            "web_fetch" or "http_request" => "url",
            "ask_user" => "question",
            "computer_open" => "target",
            "app_install" => "id",
            "app_list" => "query",
            "android_app" => "action",
            "lab_start" => "database",
            "lab_sql" => "sql",
            "file_download" or "image_generate" => "path",
            "skill_load" => "name",
            "workspace_search" => "query",
            "workspace_run_check" => "check",
            _ => null
        };
        if (key is null) return null;

        try
        {
            using var json = JsonDocument.Parse(call.Function.Arguments);
            if (json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty(key, out var target) && target.ValueKind == JsonValueKind.String)
                return call.Function.Name == "workspace_list_files" && string.IsNullOrWhiteSpace(target.GetString())
                    ? "." : target.GetString();
        }
        catch (JsonException) { }
        return call.Function.Name == "workspace_list_files" ? "." : null;
    }

    public static string Heading(string label, string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return label;
        var line = target.Replace('\r', ' ').Replace('\n', ' ');
        return label + " · " + (line.Length <= 140 ? line : line[..140] + "…");
    }

    public static string LabelOf(ConversationMessage message) => message.ToolName switch
    {
        "workspace_list_files" => "Listar archivos",
        "workspace_read_file" => "Leer archivo",
        "workspace_search" => "Buscar texto",
        "workspace_write_file" or "workspace_edit_file" or "workspace_multi_edit" when message.ToolChanged
            || message.Content?.StartsWith("Archivo guardado:", StringComparison.Ordinal) == true => "Archivo editado",
        "workspace_write_file" => "Escribir archivo",
        "workspace_edit_file" or "workspace_multi_edit" => "Editar archivo",
        "fs_glob" => "Buscar archivos",
        "fs_read_many" => "Leer varios archivos",
        "fs_manage" => "Organizar archivos",
        "code_outline" => "Ver esquema del código",
        "code_find_symbol" => "Buscar símbolo",
        "git_inspect" => "Consultar Git",
        "view_image" => "Ver imagen",
        "web_search" => "Buscar en Internet",
        "web_fetch" => "Leer página web",
        "http_request" => "Probar API local",
        "todo_write" => "Actualizar tareas",
        "ask_user" => "Preguntar al usuario",
        "skill_load" => "Cargar habilidad",
        "workspace_run_check" => "Ejecutar comprobación",
        "subagent_run" => "Delegar a subagentes",
        "computer_list_windows" => "Listar ventanas",
        "computer_observe_controls" => "Inspeccionar ventana",
        "computer_activate_window" => "Activar ventana",
        "computer_invoke_control" => "Accionar control",
        "image_generate" => "Generar imagen",
        "panel_browser" => "Usar navegador",
        "lab_start" => "Iniciar laboratorio",
        "lab_sql" => "SQL de pruebas",
        "app_install" => "Instalar programa",
        "app_list" => "Consultar aplicaciones",
        "android_app" => "Probar en Android",
        "system_info" => "Consultar el PC",
        "file_download" => "Descargar archivo",
        "computer_screenshot" => "Capturar pantalla",
        "computer_mouse" => "Usar ratón",
        "computer_keyboard" => "Usar teclado",
        "computer_open" => "Abrir programa",
        "computer_set_control_text" or "computer_type_text" => "Escribir en ventana",
        _ => message.ToolName ?? "Actividad del agente"
    };
}
