using System.Text;
using System.Text.RegularExpressions;

namespace NexoraAI.Services;

/// <summary>
/// Lo que el usuario pidió en el hilo. El modelo solo recibe los últimos mensajes: sin esto, un encargo largo desaparece
/// tras unas decenas de pasos y un «continúa» se queda sin saber qué había que hacer.
/// </summary>
internal static partial class TaskBrief
{
    /// <summary>Petición breve que remite a lo ya pedido: «continúa», «falta completar el prompt», «termina todo».</summary>
    public static bool IsFollowUp(string? text) => text is not null && text.Trim().Length is > 0 and <= 200 && FollowUp().IsMatch(text);

    /// <summary>Peticiones que no están en <paramref name="sent"/>, copiadas literalmente, y la lista de tareas si tampoco está.</summary>
    public static string Pinned(IReadOnlyList<ConversationMessage> messages, IReadOnlySet<ConversationMessage> sent, int maxChars)
    {
        var requests = messages.Where(m => m is { Role: "user", IsInternal: false } && !sent.Contains(m) && !OnlyContinue().IsMatch(m.Content)).Select(m => m.Content.ReplaceLineEndings("\n").Trim()).Where(t => t.Length > 0).ToList();
        var result = new StringBuilder();
        if (requests.Count > 0)
        {
            var keep = new string?[requests.Count];
            // El encargo principal es el más largo: tiene prioridad. El resto del espacio es para lo más reciente.
            var main = requests.IndexOf(requests.MaxBy(t => t.Length)!);
            var left = maxChars;
            void Take(int index, int limit)
            {
                if (limit < 200 && requests[index].Length > limit) return;
                keep[index] = ToolArguments.LimitHeadTail(requests[index], limit);
                left -= Math.Min(requests[index].Length, limit);
            }
            Take(main, requests.Count == 1 ? left : left * 3 / 4);
            for (var i = requests.Count - 1; i >= 0; i--) if (i != main) Take(i, Math.Min(left, 4_000));
            result.AppendLine("Peticiones del usuario en este hilo, copiadas literalmente y en orden. Siguen vigentes aunque ya no veas el resto de la conversación; si dos se contradicen, manda la más reciente:");
            foreach (var text in keep.Where(t => t is not null)) result.AppendLine("<peticion>").AppendLine(text).AppendLine("</peticion>");
        }
        // Lo anterior al historial enviado no cambia mientras el agente avanza: si esta parte variase, el servidor releería todo.
        var earlier = messages.Where(m => !sent.Contains(m)).ToList();
        if (LastTodo(earlier) is { } todo && OpenSteps(todo.Content).Count > 0)
            result.AppendLine("Última lista de tareas, con pasos sin terminar (si más abajo hay otra, vale la más reciente):").AppendLine(ToolArguments.LimitHeadTail(todo.Content.Trim(), 3_000));
        if (LastPlan(earlier) is { } plan && OpenPhases(plan.Content).Count > 0)
            result.AppendLine("Etapas del encargo ([x] hechas; si más abajo aparecen otra vez, vale lo más reciente):").AppendLine(plan.Content.Trim());
        return result.ToString().TrimEnd();
    }

    /// <summary>Pasos sin empezar que quedan por encima del que está en curso: el modelo los está dejando atrás.</summary>
    public static List<string> Skipped(string todo)
    {
        var lines = todo.Split('\n').Select(line => line.Trim()).ToList();
        var current = lines.FindLastIndex(line => line.StartsWith('▶'));
        if (current < 0) current = lines.FindLastIndex(line => line.StartsWith('☑'));
        return lines.Take(Math.Max(0, current)).Where(line => line.StartsWith('☐')).Select(line => line[1..].Trim()).ToList();
    }

    public static ConversationMessage? LastPlan(IReadOnlyList<ConversationMessage> messages) => messages.LastOrDefault(m => m is { Role: "tool", ToolName: "plan_add" or "plan_complete" or "plan_list" }
        && (m.Content.Contains("[ ]", StringComparison.Ordinal) || m.Content.Contains("[x]", StringComparison.Ordinal)));

    /// <summary>Etapas sin terminar, en orden y con su identificador.</summary>
    public static List<string> OpenPhases(string plan) => plan.Split('\n').Select(line => line.Trim()).Where(line => line.StartsWith("[ ]", StringComparison.Ordinal)).Select(line => line[3..].Trim()).ToList();

    /// <summary>
    /// Encargo que no cabe en una sola tanda: una petición larga, una estructura con muchos archivos o la creación de un producto entero.
    /// Se hace por etapas para que un modelo con poco contexto complete cada una sin perder el resto.
    /// </summary>
    public static bool IsLarge(string objective) => objective.Length >= 2_500 && Build().IsMatch(objective)
        || Structure([new ConversationMessage { Content = objective }]).Paths.Count(path => !path.EndsWith('/')) >= 8;

    /// <summary>Rutas del último árbol de carpetas que escribió el usuario (├── css/ …); las carpetas acaban en «/». Vacío si no dio ninguno.</summary>
    public static (string? Root, List<string> Paths) Structure(IReadOnlyList<ConversationMessage> messages)
    {
        foreach (var message in messages.Reverse().Where(m => m is { Role: "user", IsInternal: false }))
        {
            if (!message.Content.Contains("──", StringComparison.Ordinal) && !message.Content.Contains("--", StringComparison.Ordinal)) continue;
            var paths = new List<string>();
            var parents = new List<string>();
            string? root = null, previous = null;
            foreach (var line in message.Content.ReplaceLineEndings("\n").Split('\n'))
            {
                var branch = Branch().Match(line);
                if (!branch.Success)
                {
                    if (line.Trim(' ', '\t', '│', '|').Length > 0) previous = line.Trim();
                    continue;
                }
                if (paths.Count == 0) root = previous is not null && RootFolder().Match(previous) is { Success: true } folder ? folder.Groups[1].Value : null;
                var depth = branch.Groups[1].Value.Replace("\t", "    ").Length / 4;
                var name = branch.Groups[2].Value.Trim().TrimStart('/');
                if (name.Length == 0 || name.Contains("..") || name.IndexOfAny(Path.GetInvalidPathChars()) >= 0) continue;
                if (depth > parents.Count) depth = parents.Count;
                parents.RemoveRange(depth, parents.Count - depth);
                // Una carpeta escrita sin barra final se reconoce porque tiene algo dentro.
                if (depth > 0 && paths.IndexOf(string.Concat(parents).TrimEnd('/')) is >= 0 and var parent) paths[parent] += "/";
                paths.Add(string.Concat(parents) + name);
                parents.Add(name.TrimEnd('/') + "/");
            }
            if (paths.Count >= 3) return (root, paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        }
        return (null, []);
    }

    /// <summary>
    /// El usuario dio una estructura y después dijo que no se creen más páginas o que la web ya está hecha: deja de ser obligatoria,
    /// salvo que más tarde vuelva a decir que faltan.
    /// </summary>
    private static bool StructureClosed(IReadOnlyList<ConversationMessage> messages)
    {
        foreach (var message in messages.Reverse().Where(m => m is { Role: "user", IsInternal: false }))
        {
            if (Structure([message]).Paths.Count > 0) return false;
            if (NoNewFiles().IsMatch(message.Content)) return true;
            if (MissingFiles().IsMatch(message.Content)) return false;
        }
        return false;
    }

    /// <summary>Lo que pide la estructura del usuario y todavía no existe en el proyecto.</summary>
    public static List<string> Missing(IReadOnlyList<ConversationMessage> messages, string? workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace)) return [];
        if (StructureClosed(messages)) return [];
        var (root, paths) = Structure(messages);
        // El árbol puede empezar en la carpeta del proyecto o en una subcarpeta con ese nombre.
        var bases = new List<string> { workspace };
        if (root is not null && Directory.Exists(Path.Combine(workspace, root))) bases.Insert(0, Path.Combine(workspace, root));
        bool Exists(string path) => bases.Any(b => path.EndsWith('/') ? Directory.Exists(Path.Combine(b, path)) : File.Exists(Path.Combine(b, path)) || Directory.Exists(Path.Combine(b, path)));
        return paths.Where(path => !Exists(path)).ToList();
    }

    /// <summary>Espacio que ocuparían las peticiones, para reservarlo antes de repartir el historial.</summary>
    public static int Size(IEnumerable<ConversationMessage> messages) => messages.Where(m => m is { Role: "user", IsInternal: false }).Sum(m => m.Content.Length + 25);

    public static ConversationMessage? LastTodo(IReadOnlyList<ConversationMessage> messages) =>
        messages.LastOrDefault(m => m is { Role: "tool", ToolName: "todo_write" } && !m.Content.StartsWith("Error", StringComparison.Ordinal));

    /// <summary>
    /// Lista con la que empieza una petición: la que quedó a medias, más la petición nueva como último paso. Así la tarjeta se ve
    /// desde el principio y nada de lo pendiente se pierde. Null si no quedaba nada a medias.
    /// </summary>
    public static string? Inherited(ConversationMessage? lastTodo, string? request)
    {
        if (lastTodo is null || OpenSteps(lastTodo.Content).Count == 0) return null;
        return RequestStep(request) is { } step ? lastTodo.Content.TrimEnd() + "\n☐ " + step : lastTodo.Content;
    }

    /// <summary>Una petición nueva como paso de la lista; null si solo pide seguir con lo que ya hay.</summary>
    public static string? RequestStep(string? request)
    {
        var line = request?.ReplaceLineEndings("\n").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        if (line is null || OnlyContinue().IsMatch(request!)) return null;
        return line.Length <= 90 ? line : line[..89].TrimEnd() + "…";
    }

    public static List<string> OpenSteps(string todo) => todo.Split('\n').Select(line => line.Trim()).Where(line => line.StartsWith('▶') || line.StartsWith('☐')).Select(line => line[1..].Trim()).ToList();

    /// <summary>Pasos sin terminar que ya no aparecen, ni siquiera redactados de otra forma, en la lista nueva.</summary>
    public static List<string> Dropped(IEnumerable<string> open, string todo)
    {
        var current = todo.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 1 && line[0] is '▶' or '☐' or '☑').Select(line => Words(line[1..])).ToList();
        return open.Where(step =>
        {
            var words = Words(step);
            return words.Count > 0 && !current.Any(other => words.Count(other.Contains) * 2 >= words.Count);
        }).ToList();
    }

    /// <summary>Paso que solo puede terminarse cambiando algo. Lo son todos menos los de mirar, comprobar, poner en marcha o contar.</summary>
    public static bool IsChangeStep(string step) => !LookStep().IsMatch(step);

    /// <summary>
    /// Si los archivos cambiados pueden haber resuelto el paso. «Copiar la cabecera a 4 páginas» no queda hecho por tocar solo un CSS,
    /// ni «Corregir robots.txt» sin cambiar robots.txt. Si el paso no dice qué archivo toca, vale cualquier cambio.
    /// </summary>
    public static bool Covers(string step, IReadOnlyCollection<string> recent, IReadOnlyCollection<string> all)
    {
        if (recent.Count == 0) return false;
        var named = NamedFile().Matches(step).Select(m => m.Value).ToList();
        if (named.Count > 0) return named.Any(name => all.Any(path => Path.GetFileName(path).Equals(Path.GetFileName(name), StringComparison.OrdinalIgnoreCase)));
        if (PageCount().Match(step) is not { Success: true } pages || StyleStep().IsMatch(step)) return true;
        static bool IsMarkup(string path) => Path.GetExtension(path).ToLowerInvariant() is not (".css" or ".scss" or ".less" or ".md" or ".txt" or ".json" or ".xml" or ".svg" or ".png" or ".jpg" or ".webp");
        // Un script o una plantilla puede arreglar todas las páginas a la vez; editándolas a mano hacen falta todas.
        if (recent.Any(path => IsMarkup(path) && !path.EndsWith(".html", StringComparison.OrdinalIgnoreCase))) return true;
        var expected = int.TryParse(pages.Groups[1].Value, out var count) ? count : 1;
        return recent.Any(IsMarkup) && all.Where(IsMarkup).Distinct(StringComparer.OrdinalIgnoreCase).Count() >= expected;
    }

    /// <summary>Arreglo en el que está el agente: el paso en curso o, si ese es de comprobar, el primero pendiente.</summary>
    public static string? WaitingChange(string? todo) => todo is null ? null
        : OpenSteps(string.Join('\n', todo.Split('\n').Where(line => line.TrimStart().StartsWith('▶')))).Concat(OpenSteps(todo)).FirstOrDefault(IsChangeStep);

    /// <summary>Pasos de cambio que estaban abiertos en la lista anterior y la nueva da por terminados.</summary>
    public static List<string> NewlyDone(string? previous, string todo)
    {
        if (previous is null) return [];
        var open = OpenSteps(previous).Select(Words).ToList();
        var done = DoneSteps(previous).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return DoneSteps(todo).Where(step => IsChangeStep(step) && !done.Contains(step) && Words(step) is var words
            && open.Any(other => words.Count(other.Contains) * 3 >= words.Union(other).Count() * 2)).ToList();
    }

    /// <summary>Devuelve esos pasos a pendientes en el texto de la lista.</summary>
    public static string Reopen(string todo, IReadOnlyCollection<string> steps) => string.Join('\n', todo.ReplaceLineEndings("\n").Split('\n')
        .Select(line => line.StartsWith('☑') && steps.Contains(line[1..].Trim()) ? "☐" + line[1..] : line));

    /// <summary>Resumen de la tarjeta: «Tareas 2/5 · paso actual».</summary>
    public static string Progress(string todo)
    {
        var current = todo.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.StartsWith('▶'))?[1..].Trim();
        var done = DoneSteps(todo).Count;
        return $"Tareas {done}/{done + OpenSteps(todo).Count}" + (current is null ? string.Empty : " · " + current);
    }

    private static List<string> DoneSteps(string todo) => todo.Split('\n').Select(line => line.Trim()).Where(line => line.StartsWith('☑')).Select(line => line[1..].Trim()).ToList();

    /// <summary>Raíces de las palabras con significado: «crear las páginas» y «creando páginas» cuentan como lo mismo.</summary>
    private static HashSet<string> Words(string text) => Word().Matches(text.ToLowerInvariant()).Select(m => m.Value).Where(w => w.Length > 3).Select(w => w[..Math.Min(5, w.Length)]).ToHashSet();

    [GeneratedRegex(@"\b(?:contin\w*|sigue|sigas|seguir|prosig\w*|retoma\w*|reanud\w*|complet\w*|falta\w*|termin\w*|acaba\w*|resto|pendiente\w*|continue|finish|remaining|missing|complete)\b", RegexOptions.IgnoreCase)]
    private static partial Regex FollowUp();
    [GeneratedRegex(@"\b(?:crea\w*|cr[eé]a\w*|desarroll\w*|dise[nñ]\w*|constru\w*|implement\w*|program\w*|genera\w*|haz|hacer|build|create|develop|implement)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Build();
    [GeneratedRegex(@"^\W*(?:contin[uú]\w*|rea[nu]+d\w*|retom\w*|prosig\w*|resume|sigue|dale|adelante|ok|okay|vale|s[ií]|gracias|continue|go on)\W*$", RegexOptions.IgnoreCase)]
    private static partial Regex OnlyContinue();
    [GeneratedRegex(@"\bno\s+(?:me\s+|la\s+|lo\s+|las\s+|los\s+)?(?:cre(?:es|ar|e)|a[nñ]ad(?:as|ir)|agregues|reconstruyas|rehagas)\b[^.\n]{0,40}\b(?:p[aá]ginas?|archivos?|carpetas?)\b|\bno\s+(?:la|lo)\s+(?:reconstruyas|rehagas)\b|\b(?:web|p[aá]gina|proyecto|sitio)\s+ya\s+est[aá]\s+(?:hech|terminad|complet)\w*|\b(?:do not|don't)\s+(?:create|add)\b[^.\n]{0,40}\b(?:pages?|files?|folders?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NoNewFiles();
    [GeneratedRegex(@"\bfalta\w*\b[^.\n]{0,40}\b(?:p[aá]ginas?|archivos?|carpetas?)\b|\bmissing\b[^.\n]{0,40}\b(?:pages?|files?|folders?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex MissingFiles();
    [GeneratedRegex(@"^\W*(?:panel_browser|workspace_run_check|server_\w+|http_request|revis\w*|comprob\w*|comprueb\w*|prob\w*|prueb\w*|verific\w*|valid\w*|repet\w*|repit\w*|pasar|ejecut\w*|levant\w*|inici\w*|arranc\w*|det[eé]n\w*|abr\w*|analiz\w*|audit\w*|leer|leo|lee|estudi\w*|inspec\w*|investig\w*|explor\w*|mir\w*|ver|busc\w*|identific\w*|detect\w*|localiz\w*|encontr\w*|diagnos\w*|captur\w*|entend\w*|evalu\w*|compar\w*|entreg\w*|expli\w*|resum\w*|inform\w*|respond\w*|pregunt\w*|confirm\w*|plan\w*|decid\w*|list\w*|check\w*|review\w*|verify\w*|test\w*|run\w*|read\w*|open\w*|find\w*|start\w*|explain\w*|deliver\w*)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LookStep();
    // Archivos que solo se arreglan cambiándolos a ellos; un fallo de una página puede estar en su HTML, su CSS o su script.
    [GeneratedRegex(@"[\w./\\-]+\.(?:txt|xml|json|md|ya?ml|sql|htaccess|toml|ini)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NamedFile();
    [GeneratedRegex(@"(?:\b(\d{1,2})\s+)?\bp[aá]ginas\b", RegexOptions.IgnoreCase)]
    private static partial Regex PageCount();
    [GeneratedRegex(@"\b(?:css|estilos?|contraste|colou?r(?:es)?|desbord\w*|overflow|ancho|responsive|m[oó]vil)\b", RegexOptions.IgnoreCase)]
    private static partial Regex StyleStep();
    [GeneratedRegex(@"^([\s│|]*)(?:[├└]─+|[+|`\\]-{2,})\s*([^\s#←]+(?: [^\s#←(─-][^\s#←]*)*)")]
    private static partial Regex Branch();
    [GeneratedRegex(@"^([\w.-]+)[/\\]?$")]
    private static partial Regex RootFolder();
    [GeneratedRegex(@"[\p{L}\p{N}.]+")]
    private static partial Regex Word();
}
