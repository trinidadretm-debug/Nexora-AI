using System.Text.Json;

namespace NexoraAI.Services;

internal static class ActivityNarration
{
    private static string Quote(string? text, string fallback) => string.IsNullOrWhiteSpace(text)
        ? fallback : $"«{Short(text)}»";

    private static string Short(string text)
    {
        var line = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return line.Length > 140 ? line[..139] + "…" : line;
    }

    private static string Folder(string? target) => target is null or "" or "."
        ? "la carpeta principal del proyecto" : Quote(target, "la carpeta");

    public static string Starting(string tool, string? target) => tool switch
    {
        "workspace_list_files" => $"Estoy revisando qué archivos y carpetas hay en {Folder(target)}.",
        "workspace_read_file" => Path.GetExtension(target)?.ToLowerInvariant() switch
        {
            ".css" or ".scss" => $"Estoy revisando las reglas de estilo de {Quote(target, "la hoja de estilos")}.",
            ".html" or ".htm" => $"Estoy revisando la estructura de la página en {Quote(target, "el archivo HTML")}.",
            ".js" or ".ts" or ".jsx" or ".tsx" => $"Estoy revisando el código de {Quote(target, "el archivo")}.",
            _ => $"Estoy leyendo {Quote(target, "el archivo")} para revisar su contenido."
        },
        "workspace_search" => $"Estoy buscando {Quote(target, "el texto solicitado")} en los archivos del proyecto.",
        "fs_glob" => $"Estoy buscando los archivos que coinciden con {Quote(target, "el patrón")}.",
        "fs_read_many" => "Estoy leyendo varios archivos relacionados.",
        "fs_manage" => $"Estoy organizando {Quote(target, "los archivos")}.",
        "code_outline" => $"Estoy revisando la estructura del código de {Folder(target)}.",
        "code_find_symbol" => $"Estoy buscando dónde se define y se usa {Quote(target, "el símbolo")}.",
        "git_inspect" => "Estoy consultando el historial y los cambios en Git.",
        "view_image" => $"Estoy mirando la imagen {Quote(target, "seleccionada")}.",
        "web_search" => $"Estoy buscando {Quote(target, "información")} en Internet.",
        "web_fetch" => $"Estoy leyendo {Quote(target, "la página")}.",
        "http_request" => $"Estoy probando {Quote(target, "la API local")}.",
        "todo_write" => "Estoy actualizando la lista de tareas.",
        "ask_user" => "Tengo una pregunta para ti.",
        "skill_load" => $"Estoy cargando la habilidad {Quote(target, "del proyecto")}.",
        "workspace_edit_file" or "workspace_multi_edit" => $"Estoy localizando el fragmento que hay que modificar en {Quote(target, "el archivo")}.",
        "workspace_write_file" => $"Estoy preparando el contenido de {Quote(target, "el archivo")} para guardarlo.",
        "workspace_run_check" when target == "git status" => "Estoy consultando Git para ver qué archivos tienen cambios.",
        "workspace_run_check" => $"Voy a ejecutar {Quote(target, "la comprobación")} y revisar su resultado.",
        "subagent_run" => "Estoy delegando tareas a subagentes y esperando sus resultados.",
        "computer_list_windows" => "Estoy comprobando qué ventanas están abiertas.",
        "computer_observe_controls" => "Estoy identificando los controles disponibles en la ventana.",
        "computer_activate_window" => "Estoy intentando traer la ventana seleccionada al frente.",
        "computer_invoke_control" => "Estoy intentando activar el control seleccionado.",
        "image_generate" => $"Estoy generando la imagen {Quote(target, "del proyecto")}. Puede tardar unos minutos.",
        "lab_start" => "Estoy preparando el laboratorio de pruebas con MySQL.",
        "lab_sql" => "Estoy consultando la base de datos de pruebas.",
        "panel_browser" => "Estoy usando el navegador integrado.",
        "app_install" => $"Estoy buscando o instalando {Quote(target, "un programa")}.",
        "app_list" => $"Estoy consultando {Quote(target, "las aplicaciones instaladas")}.",
        "android_app" => "Estoy probando la aplicación en Android.",
        "system_info" => "Estoy consultando el estado de este PC.",
        "file_download" => $"Estoy descargando {Quote(target, "un archivo")}.",
        "computer_screenshot" => "Estoy mirando la pantalla.",
        "computer_mouse" => "Estoy usando el ratón.",
        "computer_keyboard" => "Estoy usando el teclado.",
        "computer_open" => $"Estoy abriendo {Quote(target, "el programa")}.",
        "computer_set_control_text" or "computer_type_text" => "Estoy preparando el texto para introducirlo en el campo seleccionado.",
        _ => "Estoy consultando la herramienta solicitada."
    };

    public static string ReadSummary(string? target, string content)
    {
        var file = Quote(target, "el archivo");
        if (string.IsNullOrWhiteSpace(content)) return $"Revisé {file}. No contiene texto visible.";
        using var reader = new StringReader(content);
        var count = 0;
        while (reader.ReadLine() is not null) count++;
        return $"Leí {Quantity(count, "línea", "líneas")} de {file}.";
    }

    private static string Quantity(int count, string singular, string plural) =>
        $"{count} {(count == 1 ? singular : plural)}";

    // Older conversations have only the tool output and sometimes the original call arguments.
    public static string Completed(ConversationMessage message, string? target)
    {
        if (message.ToolSummary is { Length: > 0 } summary) return summary;
        var tool = message.ToolName;
        var output = ToolExecution.DescribeOutput(tool, message.Content);
        var first = output.Split('\n', 2)[0].TrimEnd('\r');
        var file = Quote(target, "el archivo");
        if (output.StartsWith("Error MCP: ", StringComparison.Ordinal))
            return "No pude completar este paso. " + McpErrorLine(output["Error MCP: ".Length..]);
        if (first.StartsWith("Error: ") || first.StartsWith($"Error en {tool}: "))
            return "No pude completar este paso. " + Short(first[(first.IndexOf(':') + 1)..]);
        if (first.StartsWith("El usuario rechazó") || first.StartsWith("Sin cambios:")
            || first.StartsWith("Conflicto:") || first.StartsWith("Acción bloqueada:")
            || first.StartsWith("La herramienta no está habilitada")) return Short(first);
        switch (tool)
        {
            case "workspace_list_files":
                var entries = output.Split('\n');
                var files = entries.Count(line => line.StartsWith("[archivo] "));
                var folders = entries.Count(line => line.StartsWith("[carpeta] "));
                if (files + folders > 0)
                    return $"En {Folder(target)} encontré {Quantity(files, "archivo", "archivos")} y {Quantity(folders, "carpeta", "carpetas")} visibles."
                        + (files + folders == 500 ? " El listado alcanzó su límite." : "");
                if (output == ToolExecution.DescribeOutput(tool, "")) return $"Revisé {Folder(target)}. No encontré archivos ni carpetas visibles.";
                break;
            case "workspace_read_file":
                if (output == "No hay líneas en ese rango.") return $"Revisé el rango solicitado en {file}. No contiene líneas.";
                if (output == ToolExecution.DescribeOutput(tool, "")) return ReadSummary(target, "");
                if (output.TrimEnd().EndsWith("… rango recortado …")) return $"Leí un fragmento de {file}. El resultado alcanzó el límite de lectura.";
                return ReadSummary(target, output);
            case "workspace_search":
                var limited = output.TrimEnd().EndsWith("… búsqueda limitada; acota la carpeta o el texto …");
                var hits = output == "No se encontraron coincidencias." ? 0 :
                    output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length - (limited ? 1 : 0);
                return $"La búsqueda de {Quote(target, "ese texto")} devolvió {Quantity(hits, "línea coincidente", "líneas coincidentes")}."
                    + (limited ? " Se alcanzó el límite de búsqueda." : "");
            case "workspace_write_file":
            case "workspace_edit_file":
            case "workspace_multi_edit":
                if (message.ToolChanged || first.StartsWith("Archivo guardado:"))
                {
                    var lines = output.Split('\n');
                    if (lines.Length > 1 && lines[1].TrimEnd('\r') == "Respaldo: archivo nuevo") return $"Creé {file} en el proyecto.";
                    if (lines.Length > 3 && lines[2].StartsWith("--- a/") && lines[3].StartsWith("+++ b/"))
                    {
                        var added = lines.Count(line => line.Length > 1 && line[0] == '+' && char.IsAsciiDigit(line[1]));
                        var removed = lines.Count(line => line.Length > 1 && line[0] == '-' && char.IsAsciiDigit(line[1]));
                        if (added + removed > 0)
                            return $"Actualicé {file}. El cambio incluye {Quantity(added, "línea añadida", "líneas añadidas")} y {Quantity(removed, "línea eliminada", "líneas eliminadas")}.";
                    }
                    return $"Guardé los cambios en {file}.";
                }
                break;
            case "workspace_run_check":
                if (first.EndsWith(" · tiempo agotado")) return $"Se agotó el tiempo de {Quote(target, "la comprobación")}.";
                int? code = message.ToolExitCode;
                var marker = first.LastIndexOf(" · código de salida ", StringComparison.Ordinal);
                if (code is null && marker >= 0 && int.TryParse(first[(marker + " · código de salida ".Length)..], out var parsed)) code = parsed;
                if (target == "git status" && code != 0 && output.Contains("fatal: not a git repository", StringComparison.OrdinalIgnoreCase))
                    return "Intenté consultar los cambios, pero Git indicó que esta carpeta no pertenece a un repositorio.";
                if (code == 0) return $"Ejecuté {Quote(target, "la comprobación")} y terminó correctamente.";
                if (code is not null) return $"Ejecuté {Quote(target, "la comprobación")} y terminó con el código de error {code}.";
                break;
            default:
                if (tool?.StartsWith("computer_", StringComparison.Ordinal) == true)
                {
                    try
                    {
                        using var json = JsonDocument.Parse(output);
                        var root = json.RootElement;
                        if (root.ValueKind == JsonValueKind.Array && tool == "computer_list_windows")
                            return $"Detecté {Quantity(root.GetArrayLength(), "ventana accesible", "ventanas accesibles")}.";
                        if (root.ValueKind == JsonValueKind.Array && tool == "computer_observe_controls")
                            return $"Encontré {Quantity(root.GetArrayLength(), "control", "controles")} en la ventana.";
                        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("Summary", out var detail)
                            && detail.ValueKind == JsonValueKind.String && detail.GetString() is { Length: > 0 } description)
                            return Short(description);
                    }
                    catch (JsonException) { }
                }
                if (tool?.StartsWith("mcp__", StringComparison.Ordinal) == true)
                {
                    var parts = tool.Split("__", 3);
                    if (parts.Length == 3) return $"La herramienta {parts[2]} de {parts[1]} terminó correctamente.";
                }
                break;
        }
        return "Recibí el resultado de la herramienta. Puedes abrir el detalle para revisarlo.";
    }

    // Los servidores MCP (p. ej. Playwright) devuelven Markdown: "### Error\nError: ...". Se toma la primera línea útil.
    private static string McpErrorLine(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimStart('#').Trim();
            if (line.Length == 0 || line.Equals("Error", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.StartsWith("Error:", StringComparison.OrdinalIgnoreCase)) line = line["Error:".Length..].Trim();
            if (line.Length > 0) return Short(line);
        }
        return "El servidor MCP indicó un error sin detalles.";
    }
}
