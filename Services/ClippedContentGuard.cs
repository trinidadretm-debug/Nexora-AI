using System.Text.RegularExpressions;

namespace NexoraAI.Services;

/// <summary>
/// Para ahorrar contexto, Nexora resume en el historial los contenidos largos ya escritos y las salidas extensas. Un modelo puede
/// copiar ese resumen como si fuera el archivo y dejarlo cortado: aquí se detecta antes de guardarlo.
/// </summary>
internal static partial class ClippedContentGuard
{
    // La cifra delante distingue un resumen real de un código que solo mencione la frase.
    [GeneratedRegex(@"\d\s+caracteres omitidos(?: del historial|; pide una parte más concreta)")]
    private static partial Regex Marker();

    /// <summary>¿El contenido nuevo añade marcas de recorte que el archivo no tenía? Editar para quitarlas siempre se permite.</summary>
    public static string? Check(string relativePath, string previous, string content) =>
        Marker().Count(content) <= Marker().Count(previous) ? null
            : $"Error: NO se guardó {relativePath}: el contenido incluye «caracteres omitidos», una marca con la que Nexora resume el historial; no es el contenido real y el archivo quedaría cortado. " +
              "Escribe el contenido completo de principio a fin, sin copiarlo del historial. Si es largo, guarda primero una parte y añade el resto con workspace_edit_file.";

    /// <summary>Lo mismo para una orden de consola u otra herramienta que también puede escribir archivos.</summary>
    public static string? CheckArguments(string arguments) =>
        HistoryMarker().IsMatch(arguments)
            ? "Error: acción NO ejecutada: los argumentos incluyen «caracteres omitidos del historial», una marca con la que Nexora resume el historial. Repite la llamada con el contenido completo."
            : null;

    [GeneratedRegex(@"\d caracteres omitidos del historial")]
    private static partial Regex HistoryMarker();

    /// <summary>Al leer un archivo ya cortado, el modelo debe saber que falta en el disco y no solo en su historial.</summary>
    public static string Annotate(string content) => !Marker().IsMatch(content) ? content
        : content + "\n\nAVISO de Nexora: este archivo está INCOMPLETO en el disco: la marca «caracteres omitidos» está guardada dentro de él. Escribe de nuevo la parte que falta.";
}
