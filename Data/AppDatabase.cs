using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexoraAI.Services;

namespace NexoraAI.Data;

public sealed record ProjectRecord(string Id, string Name, string Path);
public sealed record ThreadRecord(string Id, string ProjectId, string Title, DateTimeOffset UpdatedAt);
public sealed record PlanRecord(string Id, string ProjectId, string Text, bool Done, int Order);

/// <summary>Persistencia SQLite de proyectos, hilos y plan de subtareas.</summary>
public sealed class AppDatabase
{
    public const string GeneralProjectId = "general";
    private static readonly JsonSerializerOptions JsonOptions = new();
    private readonly string _path;
    private readonly object _gate = new();

    public AppDatabase(string directory)
    {
        // RunJournal configura el proveedor winsqlite3 en su constructor estático.
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(RunJournal).TypeHandle);
        Directory.CreateDirectory(directory);
        _path = System.IO.Path.Combine(directory, "nexora.db");
        using var connection = Open();
        Execute(connection, """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS projects (id TEXT PRIMARY KEY, name TEXT NOT NULL, path TEXT NOT NULL, added TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS threads (id TEXT PRIMARY KEY, project TEXT NOT NULL, title TEXT NOT NULL, updated TEXT NOT NULL, data TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS threads_project ON threads(project);
            CREATE TABLE IF NOT EXISTS plan_items (id TEXT PRIMARY KEY, project TEXT NOT NULL, text TEXT NOT NULL, done INTEGER NOT NULL, ord INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS plan_project ON plan_items(project);
            """);
        RunJournal.Compact(connection);
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path, DefaultTimeout = 5, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql, params (string, object?)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private T Locked<T>(Func<SqliteConnection, T> action)
    {
        lock (_gate)
        {
            using var connection = Open();
            return action(connection);
        }
    }

    private void Locked(Action<SqliteConnection> action) => Locked(connection => { action(connection); return 0; });

    // ---------- Proyectos ----------

    public IReadOnlyList<ProjectRecord> GetProjects() => Locked(connection =>
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, name, path FROM projects ORDER BY added";
        using var reader = command.ExecuteReader();
        var list = new List<ProjectRecord>();
        while (reader.Read()) list.Add(new ProjectRecord(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return list;
    });

    public ProjectRecord AddProject(string path, string? name = null)
    {
        var existing = GetProjects().FirstOrDefault(p => p.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) return existing;
        var record = new ProjectRecord(path.Length == 0 ? GeneralProjectId : Guid.NewGuid().ToString("N"),
            name ?? (path.Length == 0 ? "Sin proyecto" : System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(path))), path);
        Locked(connection => Execute(connection, "INSERT OR IGNORE INTO projects (id, name, path, added) VALUES ($id, $name, $path, $added)",
            ("$id", record.Id), ("$name", record.Name), ("$path", record.Path), ("$added", DateTimeOffset.UtcNow.ToString("O"))));
        return record;
    }

    public void RemoveProject(string id) => Locked(connection =>
    {
        Execute(connection, "DELETE FROM threads WHERE project=$id; DELETE FROM plan_items WHERE project=$id; DELETE FROM projects WHERE id=$id;", ("$id", id));
        RunJournal.Compact(connection);
    });

    // ---------- Hilos ----------

    public IReadOnlyList<ThreadRecord> GetThreads(string projectId) => Locked(connection =>
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, project, title, updated FROM threads WHERE project=$p ORDER BY updated DESC";
        command.Parameters.AddWithValue("$p", projectId);
        using var reader = command.ExecuteReader();
        var list = new List<ThreadRecord>();
        while (reader.Read())
            list.Add(new ThreadRecord(reader.GetString(0), reader.GetString(1), reader.GetString(2), DateTimeOffset.Parse(reader.GetString(3))));
        return list;
    });

    public TaskConversation? LoadThread(string id) => Locked(connection =>
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT data FROM threads WHERE id=$id";
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<TaskConversation>(json, JsonOptions) : null;
    });

    /// <summary>Guarda la conversación entera y devuelve su tamaño aproximado.</summary>
    public long SaveThread(string projectId, TaskConversation thread)
    {
        string json;
        lock (thread.Messages) json = JsonSerializer.Serialize(thread, JsonOptions);
        Locked(connection => Execute(connection, """
            INSERT INTO threads (id, project, title, updated, data) VALUES ($id, $p, $title, $updated, $data)
            ON CONFLICT(id) DO UPDATE SET title=$title, updated=$updated, data=$data, project=$p
            """, ("$id", thread.Id), ("$p", projectId), ("$title", thread.Title), ("$updated", thread.UpdatedAt.ToString("O")), ("$data", json)));
        return json.Length;
    }

    public void DeleteThread(string id) => Locked(connection =>
    {
        Execute(connection, "DELETE FROM threads WHERE id=$id", ("$id", id));
        RunJournal.Compact(connection);
    });

    // ---------- Plan ----------

    public IReadOnlyList<PlanRecord> GetPlan(string projectId) => Locked(connection =>
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, project, text, done, ord FROM plan_items WHERE project=$p ORDER BY ord";
        command.Parameters.AddWithValue("$p", projectId);
        using var reader = command.ExecuteReader();
        var list = new List<PlanRecord>();
        while (reader.Read()) list.Add(new PlanRecord(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3), reader.GetInt32(4)));
        return list;
    });

    public PlanRecord AddPlan(string projectId, string text)
    {
        var order = GetPlan(projectId).Select(p => p.Order).DefaultIfEmpty(0).Max() + 1;
        var record = new PlanRecord(Guid.NewGuid().ToString("N")[..8], projectId, text.Trim(), false, order);
        Locked(connection => Execute(connection, "INSERT INTO plan_items (id, project, text, done, ord) VALUES ($id, $p, $t, 0, $o)",
            ("$id", record.Id), ("$p", projectId), ("$t", record.Text), ("$o", order)));
        return record;
    }

    public void SetPlanDone(string id, bool done) => Locked(connection => Execute(connection, "UPDATE plan_items SET done=$d WHERE id=$id", ("$d", done), ("$id", id)));

    public void DeletePlan(string id) => Locked(connection => Execute(connection, "DELETE FROM plan_items WHERE id=$id", ("$id", id)));

    public void ClearCompletedPlan(string projectId) => Locked(connection => Execute(connection, "DELETE FROM plan_items WHERE project=$p AND done=1", ("$p", projectId)));
}
