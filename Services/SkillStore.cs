using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using NexoraAI.Agent;

namespace NexoraAI.Services;

/// <summary>Habilidad en formato SKILL.md. Own: está en la carpeta de datos de Nexora y se puede editar o quitar. Bundled: viene con la aplicación.</summary>
public sealed record Skill(string Name, string Description, string Path, bool Own, bool Bundled = false)
{
    public string Folder => System.IO.Path.GetDirectoryName(Path)!;
}

/// <summary>Habilidades del agente: las propias valen para todos los proyectos; las de cada proyecto viven en su carpeta.</summary>
public static partial class SkillStore
{
    private const long MaxBytes = 50L * 1024 * 1024;
    private const int MaxFiles = 1_000;
    public const int MaxText = 100_000;

    public static string OwnFolder { get; } = Path.Combine(AppStateStore.DataDirectory, "skills");

    /// <summary>Habilidades que trae Nexora. Al editar una se guarda una copia propia, que la sustituye.</summary>
    internal static string BundledFolder { get; set; } = Path.Combine(AppContext.BaseDirectory, "Assets", "Skills");

    /// <summary>Habilidades del proyecto (.nexora, .claude o .agents), propias e incluidas. Si el nombre se repite, gana la primera.</summary>
    public static List<Skill> List(string? workspace)
    {
        var roots = new List<string>();
        if (ToolHelpers.HasWorkspace(workspace))
            roots.AddRange(new[] { ".nexora", ".claude", ".agents" }.Select(folder => Path.Combine(workspace!, folder, "skills")));
        roots.Add(OwnFolder);
        roots.Add(BundledFolder);
        var skills = new List<Skill>();
        foreach (var root in roots.Where(Directory.Exists))
        {
            try
            {
                foreach (var directory in Directory.EnumerateDirectories(root).Where(d => !ToolHelpers.IsReparsePoint(d)).Order(StringComparer.OrdinalIgnoreCase))
                {
                    var file = Path.Combine(directory, "SKILL.md");
                    var name = Path.GetFileName(directory);
                    if (!File.Exists(file) || ToolHelpers.IsReparsePoint(file) || skills.Any(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) continue;
                    skills.Add(new Skill(name, Shorten(Describe(ReadStart(file))), file, root == OwnFolder, root == BundledFolder));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return skills;
    }

    /// <summary>Las que el usuario no ha desactivado.</summary>
    public static List<Skill> Enabled(AppState state) =>
        List(state.WorkspacePath).Where(s => !state.DisabledSkills.Contains(s.Name, StringComparer.OrdinalIgnoreCase)).ToList();

    // ------------------------------------------------------------------ Añadir

    /// <summary>Habilidades que hay en un .md, un .zip/.skill o una carpeta (con SKILL.md o con varias habilidades dentro).</summary>
    public sealed class Import : IDisposable
    {
        internal string? Temporary { get; init; }
        /// <summary>Nombre y origen: un archivo .md suelto o la carpeta completa.</summary>
        public required IReadOnlyList<(string Name, string Source)> Items { get; init; }
        /// <summary>Nombres que ya existen y se reemplazarían.</summary>
        public IReadOnlyList<string> Existing => Items.Select(i => i.Name).Where(n => Directory.Exists(Path.Combine(OwnFolder, n))).ToList();
        public void Dispose()
        {
            if (Temporary is null) return;
            try { Directory.Delete(Temporary, recursive: true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    public static Import Open(string path)
    {
        if (Directory.Exists(path)) return Collect(path, null);
        if (Path.GetExtension(path).ToLowerInvariant() is not (".zip" or ".skill"))
        {
            var text = ReadText(path);
            var isSkill = Path.GetFileName(path).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase);
            var fallback = isSkill ? Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(path))) : Path.GetFileNameWithoutExtension(path);
            return new Import { Items = [(NameFor(text, fallback), path)] };
        }
        var temporary = Path.Combine(Path.GetTempPath(), "nexora-skill-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        try
        {
            Extract(path, temporary);
            return Collect(temporary, temporary);
        }
        catch
        {
            try { Directory.Delete(temporary, recursive: true); } catch (IOException) { }
            throw;
        }
    }

    /// <summary>Contenido pegado de un SKILL.md. El nombre escrito tiene prioridad sobre el de la cabecera.</summary>
    public static Import OpenText(string text, string? name)
    {
        text = text.Trim().TrimStart('\uFEFF').ReplaceLineEndings("\n");
        // Copiado de un chat o de una web, suele venir dentro de un bloque ```markdown.
        if (Fenced().Match(text) is { Success: true } fenced) text = fenced.Groups["body"].Value.Trim();
        if (text.Length == 0) throw new InvalidDataException("pega el contenido del SKILL.md.");
        if (text.Length > MaxText) throw new InvalidDataException("la habilidad es demasiado larga (máximo 100 000 caracteres).");
        var id = Slug(name ?? string.Empty);
        if (id.Length == 0) id = Slug(Field(Split(text).Header, "name"));
        if (id.Length == 0) throw new InvalidDataException("el texto no trae «name:» en la cabecera; escribe un nombre.");
        var temporary = Path.Combine(Path.GetTempPath(), "nexora-skill-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        var file = Path.Combine(temporary, "SKILL.md");
        File.WriteAllText(file, text + "\n");
        return new Import { Temporary = temporary, Items = [(id, file)] };
    }

    private static Import Collect(string folder, string? temporary)
    {
        List<string> Children(string parent) => Directory.EnumerateDirectories(parent).Where(d => !ToolHelpers.IsReparsePoint(d)).ToList();
        bool HasSkill(string d) => File.Exists(Path.Combine(d, "SKILL.md"));
        var found = HasSkill(folder) ? [folder] : Children(folder).Where(HasSkill).ToList();
        // Un zip suele traer una carpeta contenedora (p. ej. los de GitHub) y una carpeta skills dentro.
        if (found.Count == 0) found = Children(folder).SelectMany(Children).Where(HasSkill).ToList();
        if (found.Count == 0) found = Children(folder).SelectMany(Children).SelectMany(Children).Where(HasSkill).ToList();
        if (found.Count == 0) throw new InvalidDataException("no contiene ningún archivo SKILL.md.");
        var items = found.Select(d => (Name: NameFor(ReadText(Path.Combine(d, "SKILL.md")), d == temporary ? null : Path.GetFileName(d)), Source: d))
            .DistinctBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return new Import { Temporary = temporary, Items = items };
    }

    /// <summary>Copia las habilidades a la carpeta de Nexora. Las que reemplaza van a la Papelera.</summary>
    public static void Install(Import import)
    {
        foreach (var (name, source) in import.Items)
        {
            var staging = Path.Combine(OwnFolder, ".nueva-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(staging);
                if (File.Exists(source)) File.Copy(source, Path.Combine(staging, "SKILL.md"));
                else
                {
                    var files = 0;
                    var bytes = 0L;
                    CopyFolder(source, staging, ref files, ref bytes);
                }
                Replace(name, staging);
            }
            finally { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
        }
    }

    /// <summary>Crea o modifica una habilidad propia desde el editor; conserva sus otros archivos.</summary>
    public static void Save(string name, string text)
    {
        if (Slug(name) != name) throw new InvalidDataException("el nombre solo admite minúsculas, números y guiones.");
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("la habilidad está vacía.");
        if (text.Length > MaxText) throw new InvalidDataException("la habilidad es demasiado larga (máximo 100 000 caracteres).");
        var folder = Path.Combine(OwnFolder, name);
        Directory.CreateDirectory(folder);
        var temporary = Path.Combine(folder, "SKILL.md.tmp");
        File.WriteAllText(temporary, text.ReplaceLineEndings("\n"));
        File.Move(temporary, Path.Combine(folder, "SKILL.md"), overwrite: true);
    }

    public static void Remove(Skill skill)
    {
        if (!skill.Own || !Path.GetFullPath(skill.Folder).StartsWith(OwnFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("solo se quitan las habilidades añadidas a Nexora.");
        Recycle(skill.Folder);
    }

    private static void Replace(string name, string staging)
    {
        var target = Path.Combine(OwnFolder, name);
        if (Directory.Exists(target)) Recycle(target);
        Directory.Move(staging, target);
    }

    private static void Recycle(string folder) => Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(folder,
        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);

    private static void CopyFolder(string source, string target, ref int files, ref long bytes)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source).Where(f => !ToolHelpers.IsReparsePoint(f)))
        {
            bytes += new FileInfo(file).Length;
            if (++files > MaxFiles || bytes > MaxBytes) throw new InvalidDataException("la habilidad supera 50 MB o 1000 archivos.");
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        }
        foreach (var folder in Directory.EnumerateDirectories(source).Where(d => !ToolHelpers.IsReparsePoint(d) && Path.GetFileName(d) is not (".git" or "node_modules" or "__pycache__")))
            CopyFolder(folder, Path.Combine(target, Path.GetFileName(folder)), ref files, ref bytes);
    }

    private static void Extract(string zip, string target)
    {
        using var archive = ZipFile.OpenRead(zip);
        if (archive.Entries.Count > MaxFiles * 2) throw new InvalidDataException("el archivo contiene demasiados elementos.");
        var prefix = Path.GetFullPath(target) + Path.DirectorySeparatorChar;
        var total = 0L;
        var buffer = new byte[81920];
        foreach (var entry in archive.Entries.Where(e => e.Name.Length > 0))
        {
            var full = Path.GetFullPath(Path.Combine(target, entry.FullName));
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || entry.FullName.Contains(':')) throw new InvalidDataException("el archivo contiene rutas no válidas.");
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            using var input = entry.Open();
            using var output = new FileStream(full, FileMode.CreateNew);
            int read;
            // Se cuenta lo descomprimido de verdad: el tamaño que declara el zip puede ser falso.
            while ((read = input.Read(buffer)) > 0)
            {
                if ((total += read) > MaxBytes) throw new InvalidDataException("el contenido supera 50 MB.");
                output.Write(buffer, 0, read);
            }
        }
    }

    // ------------------------------------------------------------------ Texto

    /// <summary>Archivos que acompañan a la habilidad, con rutas relativas a su carpeta.</summary>
    public static List<string> Files(Skill skill)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };
        return Directory.EnumerateFiles(skill.Folder, "*", options).Select(f => Path.GetRelativePath(skill.Folder, f).Replace('\\', '/'))
            .Where(f => !f.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase).Take(200).ToList();
    }

    public static string ReadText(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("no existe el archivo.");
        if (info.Length > MaxText * 4) throw new InvalidDataException("el archivo es demasiado grande.");
        var text = File.ReadAllText(path);
        if (text.Contains('\0')) throw new InvalidDataException("no es un archivo de texto.");
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("el archivo está vacío.");
        return text;
    }

    private static string ReadStart(string path)
    {
        using var reader = new StreamReader(path);
        var buffer = new char[8_000];
        return new string(buffer, 0, reader.ReadBlock(buffer));
    }

    /// <summary>Plantilla del editor.</summary>
    public static string Compose(string name, string description, string instructions) =>
        $"---\nname: {name}\ndescription: {Quote(string.Join(' ', description.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))}\n---\n\n{instructions.Trim()}\n";

    private static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>Descripción de la cabecera (en una línea, entre comillas o en bloque > o |); si falta, la primera línea de texto.</summary>
    public static string Describe(string text)
    {
        var (header, body) = Split(text);
        var value = Field(header, "description");
        return value.Length > 0 ? value
            : body.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && l[0] is not ('#' or '-' or '`' or '<')) ?? string.Empty;
    }

    private static (string[] Header, string Body) Split(string text)
    {
        var lines = text.TrimStart('\uFEFF').ReplaceLineEndings("\n").Split('\n');
        if (lines[0].Trim() != "---") return ([], string.Join('\n', lines));
        var end = Array.FindIndex(lines, 1, l => l.Trim() == "---");
        return end < 0 ? (lines[1..], string.Empty) : (lines[1..end], string.Join('\n', lines[(end + 1)..]));
    }

    private static string Field(string[] header, string name)
    {
        var index = Array.FindIndex(header, l => l.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase));
        if (index < 0) return string.Empty;
        var first = header[index][(name.Length + 1)..].Trim();
        var rest = header.Skip(index + 1).TakeWhile(l => l.Length == 0 || char.IsWhiteSpace(l[0])).Select(l => l.Trim()).Where(l => l.Length > 0);
        var value = string.Join(' ', (BlockMark().IsMatch(first) ? rest : rest.Prepend(first)).Where(l => l.Length > 0));
        if (value.Length > 1 && value[0] == '"' && value[^1] == '"') return value[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
        return value.Length > 1 && value[0] == '\'' && value[^1] == '\'' ? value[1..^1].Replace("''", "'") : value;
    }

    private static string NameFor(string text, string? fallback)
    {
        var name = Slug(Field(Split(text).Header, "name"));
        if (name.Length == 0) name = Slug(fallback ?? string.Empty);
        return name.Length > 0 ? name : throw new InvalidDataException("no se pudo obtener el nombre: añade «name:» en la cabecera de SKILL.md.");
    }

    /// <summary>Nombre apto para carpeta y para escribirlo como /nombre: minúsculas, números y guiones.</summary>
    public static string Slug(string value)
    {
        var plain = new string(value.Normalize(NormalizationForm.FormD).Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray()).ToLowerInvariant();
        var slug = NotSlug().Replace(plain, "-").Trim('-', '_');
        if (slug.Length > 64) slug = slug[..64].TrimEnd('-', '_');
        // Nombres que Windows reserva para dispositivos.
        return Reserved().IsMatch(slug) ? slug + "-skill" : slug;
    }

    private static string Shorten(string value) => value.Length > 300 ? value[..300] + "…" : value;

    [GeneratedRegex(@"\A(?<fence>`{3,})(?:markdown|md|yaml)?[ \t]*\n(?<body>[\s\S]*?)\n\k<fence>\z", RegexOptions.IgnoreCase)] private static partial Regex Fenced();
    [GeneratedRegex(@"^[>|][+-]?\d?$")] private static partial Regex BlockMark();
    [GeneratedRegex("[^a-z0-9_]+")] private static partial Regex NotSlug();
    [GeneratedRegex(@"^(?:con|prn|aux|nul|com\d|lpt\d)$")] private static partial Regex Reserved();
}
