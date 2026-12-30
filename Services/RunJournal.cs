using Microsoft.Data.Sqlite;

namespace NexoraAI.Services;

internal sealed record RunProfile(string Workspace, string Provider, string Endpoint, string Model, string Mode, string Reasoning)
{
    public static RunProfile From(AppState settings) => new(
        settings.WorkspacePath, ModelProviders.Current(settings).Id, ModelProviders.Current(settings).BaseUrl,
        settings.Model, settings.PermissionMode, settings.Reasoning);
}

internal sealed class AgentRun(string taskId, string objective, RunProfile profile)
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string TaskId { get; } = taskId;
    public string Objective { get; } = objective;
    public RunProfile Profile { get; } = profile;
    public string Status { get; set; } = "running";
    public string? PendingTool { get; set; }
    public bool NeedsVerification { get; set; }
    public bool? VerificationPassed { get; set; }
    public string? LastCheck { get; set; }
    public int Rounds { get; set; }
    public bool CanResume => Status is "running" or "paused" or "repeated" or "stopped" or "failed" or "unverified";

    public string StatusLabel => Status switch
    {
        "running" => "En ejecución",
        "paused" => "Pausada",
        "repeated" => "Pausada por actividad repetida",
        "stopped" => "Detenida",
        "failed" => "Interrumpida por un error",
        "unverified" => "Cambios sin verificar",
        "verified" => "Comprobación satisfactoria",
        _ => "Respuesta recibida"
    };
}

internal sealed class RunJournal(string directory)
{
    static RunJournal() => SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());

    private readonly string _path = Path.Combine(directory, "runs.db");

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(directory);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path, DefaultTimeout = 3, Pooling = false }.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = FULL;
                CREATE TABLE IF NOT EXISTS runs (
                    id TEXT PRIMARY KEY, task TEXT NOT NULL, objective TEXT NOT NULL, profile TEXT NOT NULL,
                    status TEXT NOT NULL, pending TEXT, needs_check INTEGER NOT NULL, passed INTEGER,
                    last_check TEXT, rounds INTEGER NOT NULL
                );
                CREATE INDEX IF NOT EXISTS runs_task ON runs(task);
                CREATE TABLE IF NOT EXISTS run_events (
                    seq INTEGER PRIMARY KEY, run TEXT NOT NULL, at TEXT NOT NULL, kind TEXT NOT NULL,
                    title TEXT NOT NULL, detail TEXT, exit_code INTEGER, duration_ms INTEGER
                );
                CREATE INDEX IF NOT EXISTS events_run ON run_events(run);
                """;
            command.ExecuteNonQuery();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    public FileStream Acquire()
    {
        Directory.CreateDirectory(directory);
        try { return File.Open(Path.Combine(directory, "runner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error)
        {
            throw new InvalidOperationException("No se pudo reservar el motor. Cierra otra instancia de Nexora que esté ejecutando una tarea.", error);
        }
    }

    public string Evidence(string runId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT at, title, detail, exit_code, duration_ms
            FROM (SELECT * FROM run_events WHERE run = $run ORDER BY seq DESC LIMIT 60)
            ORDER BY seq
            """;
        command.Parameters.AddWithValue("$run", runId);
        using var reader = command.ExecuteReader();
        var evidence = new System.Text.StringBuilder();
        while (reader.Read())
        {
            evidence.Append(DateTimeOffset.Parse(reader.GetString(0)).ToLocalTime().ToString("HH:mm:ss"))
                .Append(" · ").Append(reader.GetString(1));
            if (!reader.IsDBNull(3)) evidence.Append($" · salida {reader.GetInt32(3)}");
            if (!reader.IsDBNull(4)) evidence.Append($" · {reader.GetInt64(4)} ms");
            evidence.AppendLine();
            if (!reader.IsDBNull(2))
            {
                var detail = reader.GetString(2);
                evidence.AppendLine(detail.Length <= 4_000 ? detail : "… " + detail[^4_000..]);
            }
            evidence.AppendLine();
        }
        return evidence.ToString();
    }

    public AgentRun? Latest(string taskId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, objective, profile, status, pending, needs_check, passed, last_check, rounds
            FROM runs WHERE task = $task ORDER BY rowid DESC LIMIT 1
            """;
        command.Parameters.AddWithValue("$task", taskId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var profile = System.Text.Json.JsonSerializer.Deserialize<RunProfile>(reader.GetString(2))
            ?? throw new InvalidDataException("No se pudo leer la configuración de la ejecución.");
        return new AgentRun(taskId, reader.GetString(1), profile)
        {
            Id = reader.GetString(0), Status = reader.GetString(3),
            PendingTool = reader.IsDBNull(4) ? null : reader.GetString(4),
            NeedsVerification = reader.GetBoolean(5),
            VerificationPassed = reader.IsDBNull(6) ? null : reader.GetBoolean(6),
            LastCheck = reader.IsDBNull(7) ? null : reader.GetString(7),
            Rounds = reader.GetInt32(8)
        };
    }

    public void Record(AgentRun run, string kind, string title, string? detail = null, CheckResult? check = null, long? duration = null)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO runs (id,task,objective,profile,status,pending,needs_check,passed,last_check,rounds)
            VALUES ($id,$task,$objective,$profile,$status,$pending,$needs,$passed,$last,$rounds)
            ON CONFLICT(id) DO UPDATE SET status=$status,pending=$pending,needs_check=$needs,passed=$passed,last_check=$last,rounds=$rounds;
            INSERT INTO run_events(run,at,kind,title,detail,exit_code,duration_ms)
            VALUES ($id,$at,$kind,$title,$detail,$code,$duration);
            """;
        command.Parameters.AddWithValue("$id", run.Id);
        command.Parameters.AddWithValue("$task", run.TaskId);
        command.Parameters.AddWithValue("$objective", run.Objective);
        command.Parameters.AddWithValue("$profile", System.Text.Json.JsonSerializer.Serialize(run.Profile));
        command.Parameters.AddWithValue("$status", run.Status);
        command.Parameters.AddWithValue("$pending", (object?)run.PendingTool ?? DBNull.Value);
        command.Parameters.AddWithValue("$needs", run.NeedsVerification);
        command.Parameters.AddWithValue("$passed", (object?)run.VerificationPassed ?? DBNull.Value);
        command.Parameters.AddWithValue("$last", (object?)run.LastCheck ?? DBNull.Value);
        command.Parameters.AddWithValue("$rounds", run.Rounds);
        command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$title", title);
        command.Parameters.AddWithValue("$detail", (object?)detail ?? DBNull.Value);
        command.Parameters.AddWithValue("$code", (object?)check?.ExitCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$duration", (object?)duration ?? DBNull.Value);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public void DeleteTask(string taskId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM run_events WHERE run IN (SELECT id FROM runs WHERE task=$task); DELETE FROM runs WHERE task=$task;";
        command.Parameters.AddWithValue("$task", taskId);
        command.ExecuteNonQuery();
        transaction.Commit();
        command.Transaction = null;
        Compact(connection);
    }

    /// <summary>
    /// SQLite no reduce el archivo al borrar: quedaban decenas de MB vacíos con restos de conversaciones ya eliminadas. Se rehace
    /// cuando más de la mitad está libre. Si otra conexión la está usando, se deja para la próxima vez.
    /// </summary>
    internal static void Compact(SqliteConnection connection)
    {
        long Number(string sql)
        {
            using var query = connection.CreateCommand();
            query.CommandText = sql;
            return Convert.ToInt64(query.ExecuteScalar() ?? 0L);
        }
        try
        {
            if (Number("PRAGMA freelist_count") * 2 < Number("PRAGMA page_count") || Number("PRAGMA freelist_count") < 64) return;
            using var command = connection.CreateCommand();
            command.CommandText = "VACUUM; PRAGMA wal_checkpoint(TRUNCATE);";
            command.ExecuteNonQuery();
        }
        catch (SqliteException) { }
    }
}
