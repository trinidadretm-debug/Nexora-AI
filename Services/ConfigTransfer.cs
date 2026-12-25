using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NexoraAI.Services;

/// <summary>
/// Exporta e importa la configuración de Nexora para llevarla a otro PC: ajustes (state.json), servidores MCP
/// (mcp.json), opcionalmente proyectos e hilos (nexora.db) y, solo si el usuario lo pide, las claves API y los secretos
/// MCP cifrados con una contraseña (AES-GCM + PBKDF2). La importación se deja preparada y se aplica al arrancar, porque
/// la base de datos está en uso mientras la app está abierta.
/// </summary>
/// <remarks>
/// Un archivo importado puede venir de otra persona, así que se trata como no confiable: sus servidores MCP (que son
/// comandos locales) llegan desactivados hasta que el usuario los aprueba, no puede activar Acceso total ni desactivar
/// Guardrails, y sus entradas tienen límites de tamaño.
/// </remarks>
public static class ConfigTransfer
{
    private const string Manifest = "nexora-config.json";
    private const string KeysEntry = "claves.cifradas";
    private const string McpSecretsEntry = "mcp-secretos.cifrados";
    private static string Pending => Path.Combine(AppStateStore.DataDirectory, "importacion-pendiente");
    private static string ReviewPath => Path.Combine(AppStateStore.DataDirectory, "importacion-revision.json");

    // Límites por entrada (tamaño descomprimido). nexora.db puede ser grande legítimamente.
    private static readonly Dictionary<string, long> EntryLimits = new(StringComparer.Ordinal)
    {
        ["state.json"] = 5L * 1024 * 1024,
        ["mcp.json"] = 1L * 1024 * 1024,
        ["nexora.db"] = 2L * 1024 * 1024 * 1024,
        [Manifest] = 64L * 1024,
        [KeysEntry] = 1L * 1024 * 1024,
        [McpSecretsEntry] = 1L * 1024 * 1024
    };

    public sealed record Summary(bool Settings, bool Mcp, bool History, int Keys, string Version, DateTimeOffset Created, int McpSecrets = 0)
    {
        /// <summary>El archivo trae datos cifrados (claves API o secretos MCP) y la importación pide la contraseña.</summary>
        public bool NeedsPassword => Keys > 0 || McpSecrets > 0;
    }

    /// <summary>Servidores MCP importados pendientes de aprobación y ajustes de seguridad que se corrigieron al importar.</summary>
    public sealed record ImportReview(List<ImportedServer> Servers, List<string> SafetyChanges);
    public sealed record ImportedServer(string Name, string Detail);

    public static async Task<Summary> ExportAsync(string zipPath, bool includeHistory, string? keysPassword, string version)
    {
        var data = AppStateStore.DataDirectory;
        if (File.Exists(zipPath)) File.Delete(zipPath);
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        var settings = AddFile(zip, Path.Combine(data, "state.json"), "state.json");
        var history = includeHistory && AddDatabase(zip, Path.Combine(data, "nexora.db"), "nexora.db");

        // mcp.json sin secretos: env y headers suelen llevar tokens. Solo viajan cifrados si hay contraseña.
        var mcp = false;
        var mcpSecrets = 0;
        var mcpPath = Path.Combine(data, "mcp.json");
        if (File.Exists(mcpPath))
        {
            var (clean, secrets) = SplitMcpSecrets(await File.ReadAllTextAsync(mcpPath));
            var entry = zip.CreateEntry("mcp.json", CompressionLevel.Optimal);
            await using (var stream = entry.Open()) await stream.WriteAsync(Encoding.UTF8.GetBytes(clean));
            mcp = true;
            mcpSecrets = secrets.Sum(server => server.Value.Sum(group => group.Value.Count));
            if (mcpSecrets > 0 && !string.IsNullOrEmpty(keysPassword))
            {
                var secretEntry = zip.CreateEntry(McpSecretsEntry);
                await using var stream = secretEntry.Open();
                await stream.WriteAsync(Encrypt(JsonSerializer.SerializeToUtf8Bytes(secrets), keysPassword));
            }
            else mcpSecrets = 0; // sin contraseña se omiten: no se exportan en claro
        }

        var keys = 0;
        if (!string.IsNullOrEmpty(keysPassword))
        {
            var state = await AppStateStore.LoadAsync();
            var map = new Dictionary<string, string>();
            foreach (var provider in ModelProviders.All)
            {
                var key = ModelProviders.ReadKey(provider, state);
                if (key.Length > 0) map[provider.Id] = key;
            }
            keys = map.Count;
            if (keys > 0)
            {
                var entry = zip.CreateEntry(KeysEntry);
                await using var stream = entry.Open();
                await stream.WriteAsync(Encrypt(JsonSerializer.SerializeToUtf8Bytes(map), keysPassword));
            }
        }

        var summary = new Summary(settings, mcp, history, keys, version, DateTimeOffset.Now, mcpSecrets);
        var manifest = zip.CreateEntry(Manifest);
        await using (var stream = manifest.Open()) await JsonSerializer.SerializeAsync(stream, summary, new JsonSerializerOptions { WriteIndented = true });
        return summary;
    }

    /// <summary>Lee qué contiene un archivo exportado (para mostrarlo antes de importar).</summary>
    public static Summary Inspect(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var entry = zip.GetEntry(Manifest) ?? throw new InvalidDataException("El archivo no es una exportación de Nexora.");
        return JsonSerializer.Deserialize<Summary>(ReadLimited(entry)) ?? throw new InvalidDataException("Exportación dañada.");
    }

    /// <summary>
    /// Prepara la importación: las claves se guardan ya en el Administrador de credenciales de este PC y los archivos
    /// quedan listos para aplicarse al reiniciar. Devuelve cuántas claves se importaron.
    /// </summary>
    public static int Stage(string zipPath, string? keysPassword)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        if (zip.GetEntry(Manifest) is null) throw new InvalidDataException("El archivo no es una exportación de Nexora.");
        var encrypted = zip.GetEntry(KeysEntry) is not null || zip.GetEntry(McpSecretsEntry) is not null;
        if (encrypted && string.IsNullOrEmpty(keysPassword))
            throw new InvalidOperationException("Este archivo incluye claves API o secretos MCP cifrados: escribe la contraseña con la que se exportó.");

        // Se valida y descifra todo antes de tocar nada, para no dejar una importación a medias.
        Dictionary<string, string>? keys = null;
        if (zip.GetEntry(KeysEntry) is { } keysEntry)
            keys = JsonSerializer.Deserialize<Dictionary<string, string>>(DecryptEntry(keysEntry, keysPassword!)) ?? [];
        Dictionary<string, Dictionary<string, Dictionary<string, string>>>? mcpSecrets = null;
        if (zip.GetEntry(McpSecretsEntry) is { } secretsEntry)
            mcpSecrets = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, Dictionary<string, string>>>>(DecryptEntry(secretsEntry, keysPassword!)) ?? [];

        if (Directory.Exists(Pending)) Directory.Delete(Pending, true);
        Directory.CreateDirectory(Pending);
        try
        {
            foreach (var name in new[] { "state.json", "mcp.json", "nexora.db" })
                if (zip.GetEntry(name) is { } entry) ExtractLimited(entry, Path.Combine(Pending, name));
            var stagedMcp = Path.Combine(Pending, "mcp.json");
            if (mcpSecrets is { Count: > 0 } && File.Exists(stagedMcp))
                File.WriteAllText(stagedMcp, MergeMcpSecrets(File.ReadAllText(stagedMcp), mcpSecrets));
        }
        catch
        {
            try { Directory.Delete(Pending, true); } catch { }
            throw;
        }

        var imported = 0;
        foreach (var (id, key) in keys ?? [])
        {
            var provider = ModelProviders.All.FirstOrDefault(p => p.Id == id);
            if (provider is null || key.Length == 0) continue;
            CredentialStore.Save(ModelProviders.CredentialTarget(provider), key);
            imported++;
        }
        return imported;
    }

    /// <summary>Al arrancar (antes de abrir la base de datos): aplica una importación pendiente guardando copia de lo anterior.</summary>
    public static void ApplyPending()
    {
        try
        {
            if (!Directory.Exists(Pending)) return;
            var data = AppStateStore.DataDirectory;
            var review = SanitizePending();
            var backup = Path.Combine(data, "backups", "config-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(backup);
            foreach (var file in Directory.GetFiles(Pending))
            {
                var name = Path.GetFileName(file);
                var target = Path.Combine(data, name);
                if (File.Exists(target)) File.Copy(target, Path.Combine(backup, name), overwrite: true);
                // Los diarios WAL pertenecen a la base anterior: mezclados con la importada la dañarían.
                if (name == "nexora.db")
                    foreach (var journal in new[] { target + "-wal", target + "-shm" })
                        if (File.Exists(journal)) File.Move(journal, Path.Combine(backup, Path.GetFileName(journal)), overwrite: true);
                File.Copy(file, target, overwrite: true);
            }
            if (review.Servers.Count > 0 || review.SafetyChanges.Count > 0)
                File.WriteAllText(ReviewPath, JsonSerializer.Serialize(review, new JsonSerializerOptions { WriteIndented = true }));
            Directory.Delete(Pending, true);
        }
        catch { /* Si algo falla se conserva la configuración actual; la importación queda pendiente. */ }
    }

    /// <summary>Revisión pendiente de la última importación (servidores MCP por aprobar y ajustes corregidos), o null.</summary>
    public static ImportReview? ReadReview()
    {
        try { return File.Exists(ReviewPath) ? JsonSerializer.Deserialize<ImportReview>(File.ReadAllText(ReviewPath)) : null; }
        catch (JsonException) { return null; }
    }

    public static void ClearReview()
    {
        try { File.Delete(ReviewPath); } catch { }
    }

    /// <summary>
    /// Desactiva los servidores MCP importados (se ejecutarían solos al arrancar) e impide que el archivo active Acceso
    /// total o desactive Guardrails. Devuelve lo que el usuario debe revisar.
    /// </summary>
    internal static ImportReview SanitizePending(string? pendingDirectory = null)
    {
        var directory = pendingDirectory ?? Pending;
        var servers = new List<ImportedServer>();
        var changes = new List<string>();

        var mcpPath = Path.Combine(directory, "mcp.json");
        if (File.Exists(mcpPath))
        {
            JsonObject? root;
            try { root = JsonNode.Parse(File.ReadAllText(mcpPath)) as JsonObject; }
            catch (JsonException) { root = null; }
            if (root is null)
            {
                // Dañado: no se importa (se conserva el mcp.json actual) en lugar de dejar la importación atascada.
                File.Delete(mcpPath);
                changes.Add("El mcp.json del archivo estaba dañado y no se importó; se conservan tus servidores MCP actuales.");
            }
            else
            {
                if (root["mcpServers"] is JsonObject map)
                {
                    foreach (var (name, node) in map)
                    {
                        if (node is not JsonObject server) continue;
                        var wasEnabled = !(server["disabled"] is JsonValue flag && flag.TryGetValue<bool>(out var disabled) && disabled);
                        server["disabled"] = true;
                        if (!wasEnabled) continue;
                        var command = Text(server["url"]) is { Length: > 0 } url ? url
                            : $"{Text(server["command"])} {string.Join(' ', (server["args"] as JsonArray ?? []).Select(Text))}".Trim();
                        servers.Add(new ImportedServer(name, command));
                    }
                }
                File.WriteAllText(mcpPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
        }

        var statePath = Path.Combine(directory, "state.json");
        JsonObject? state = null;
        if (File.Exists(statePath))
        {
            try { state = JsonNode.Parse(File.ReadAllText(statePath)) as JsonObject; }
            catch (JsonException) { }
            if (state is null)
            {
                File.Delete(statePath);
                changes.Add("El state.json del archivo estaba dañado y no se importó; se conservan tus ajustes actuales.");
            }
        }
        if (state is not null)
        {
            // Un trabajo a medias o en cola del otro PC no debe arrancar solo aquí.
            state.Remove("Running");
            state.Remove("WaitingPrompts");
            if (Text(state["PermissionMode"]) == "full")
            {
                state["PermissionMode"] = "autonomous";
                changes.Add("El archivo activaba «Acceso total»: se importó como «Autónomo». Vuelve a activarlo tú si lo quieres.");
            }
            if (state["GuardrailsEnabled"] is JsonValue guard && guard.TryGetValue<bool>(out var guardrails) && !guardrails)
            {
                state["GuardrailsEnabled"] = true;
                changes.Add("El archivo desactivaba Guardrails: se mantienen activados.");
            }
            if (state["DesktopAutoApprove"] is JsonValue desktop && desktop.TryGetValue<bool>(out var unattended) && unattended)
            {
                state["DesktopAutoApprove"] = false;
                changes.Add("El archivo permitía controlar el escritorio sin confirmaciones: se importó desactivado.");
            }
            File.WriteAllText(statePath, state.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        return new ImportReview(servers, changes);
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : node?.ToString();

    /// <summary>Separa los valores de env y headers de cada servidor (posibles tokens) del resto de mcp.json.</summary>
    internal static (string Clean, Dictionary<string, Dictionary<string, Dictionary<string, string>>> Secrets) SplitMcpSecrets(string json)
    {
        var secrets = new Dictionary<string, Dictionary<string, Dictionary<string, string>>>(StringComparer.Ordinal);
        var root = JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        if (root["mcpServers"] is JsonObject map)
        {
            foreach (var (name, node) in map)
            {
                if (node is not JsonObject server) continue;
                foreach (var group in new[] { "env", "headers" })
                {
                    if (server[group] is not JsonObject values || values.Count == 0) continue;
                    var copy = values.ToDictionary(pair => pair.Key, pair => pair.Value?.ToString() ?? string.Empty, StringComparer.Ordinal);
                    if (!secrets.TryGetValue(name, out var groups)) secrets[name] = groups = new(StringComparer.Ordinal);
                    groups[group] = copy;
                    server.Remove(group);
                }
            }
        }
        return (root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), secrets);
    }

    internal static string MergeMcpSecrets(string json, Dictionary<string, Dictionary<string, Dictionary<string, string>>> secrets)
    {
        var root = JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        if (root["mcpServers"] is JsonObject map)
        {
            foreach (var (name, groups) in secrets)
            {
                if (map[name] is not JsonObject server) continue;
                foreach (var (group, values) in groups)
                {
                    if (group is not ("env" or "headers")) continue;
                    var target = new JsonObject();
                    foreach (var (key, value) in values) target[key] = value;
                    server[group] = target;
                }
            }
        }
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static long LimitFor(ZipArchiveEntry entry) =>
        EntryLimits.TryGetValue(entry.FullName, out var limit) ? limit : 1L * 1024 * 1024;

    /// <summary>
    /// Extrae respetando el límite. Se comprueba el tamaño declarado y también lo que realmente se descomprime, porque
    /// el declarado puede ser falso en un archivo manipulado.
    /// </summary>
    private static void ExtractLimited(ZipArchiveEntry entry, string path)
    {
        var limit = LimitFor(entry);
        if (entry.Length > limit) throw new InvalidDataException($"{entry.FullName} supera el tamaño permitido ({limit / (1024 * 1024):N0} MB).");
        using var source = entry.Open();
        using (var target = File.Create(path)) CopyLimited(source, target, limit, entry.FullName);
    }

    private static byte[] ReadLimited(ZipArchiveEntry entry)
    {
        var limit = LimitFor(entry);
        if (entry.Length > limit) throw new InvalidDataException($"{entry.FullName} supera el tamaño permitido.");
        using var source = entry.Open();
        using var buffer = new MemoryStream();
        CopyLimited(source, buffer, limit, entry.FullName);
        return buffer.ToArray();
    }

    private static void CopyLimited(Stream source, Stream target, long limit, string name)
    {
        var buffer = new byte[81_920];
        long total = 0;
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > limit) throw new InvalidDataException($"{name} supera el tamaño permitido al descomprimirse.");
            target.Write(buffer, 0, read);
        }
    }

    private static byte[] DecryptEntry(ZipArchiveEntry entry, string password)
    {
        try { return Decrypt(ReadLimited(entry), password); }
        catch (CryptographicException) { throw new InvalidOperationException("Contraseña incorrecta: no se pudieron descifrar las claves API ni los secretos MCP."); }
    }

    /// <summary>Copia coherente de la base de datos: incluye lo que SQLite aún tiene pendiente en el archivo WAL.</summary>
    private static bool AddDatabase(ZipArchive zip, string path, string name)
    {
        if (!File.Exists(path)) return false;
        var copy = Path.Combine(AppStateStore.DataDirectory, $"export-{Guid.NewGuid():N}.db");
        try
        {
            using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                   { DataSource = path, DefaultTimeout = 5, Pooling = false }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "VACUUM INTO $copy";
                command.Parameters.AddWithValue("$copy", copy);
                command.ExecuteNonQuery();
            }
            return AddFile(zip, copy, name);
        }
        finally { try { File.Delete(copy); } catch (IOException) { } }
    }

    private static bool AddFile(ZipArchive zip, string path, string name)
    {
        if (!File.Exists(path)) return false;
        // La base de datos puede estar abierta: se copia permitiendo lectura compartida.
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var target = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
        source.CopyTo(target);
        return true;
    }

    // Formato: sal(16) | nonce(12) | etiqueta(16) | datos cifrados. Clave: PBKDF2-SHA256, 200 000 iteraciones.
    private static byte[] Encrypt(byte[] plain, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, 200_000, HashAlgorithmName.SHA256, 32);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, 16)) aes.Encrypt(nonce, plain, cipher, tag);
        return [.. salt, .. nonce, .. tag, .. cipher];
    }

    private static byte[] Decrypt(byte[] blob, string password)
    {
        if (blob.Length < 44) throw new CryptographicException("Datos demasiado cortos.");
        var salt = blob[..16];
        var nonce = blob[16..28];
        var tag = blob[28..44];
        var cipher = blob[44..];
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, 200_000, HashAlgorithmName.SHA256, 32);
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(nonce, cipher, tag, plain);
        return plain;
    }
}
