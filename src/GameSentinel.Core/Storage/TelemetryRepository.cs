using System.Text.Json;
using GameSentinel.Core.Models;
using Microsoft.Data.Sqlite;

namespace GameSentinel.Core.Storage;

public sealed class TelemetryRepository : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly SqliteConnection _connection;
    private readonly object _lock = new();
    private bool _disposed;

    public string DatabasePath { get; }

    public TelemetryRepository(string databasePath)
    {
        DatabasePath = databasePath;
        var dir = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        _connection = new SqliteConnection($"Data Source={databasePath};Cache=Shared");
        _connection.Open();
        InitializeSchema();
    }

    private void InitializeSchema()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;

            CREATE TABLE IF NOT EXISTS sessions (
                session_id TEXT PRIMARY KEY,
                started_utc TEXT NOT NULL,
                ended_utc TEXT NOT NULL,
                mode TEXT NOT NULL,
                inventory_json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS samples (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id TEXT NOT NULL,
                timestamp_utc TEXT NOT NULL,
                elapsed_seconds REAL NOT NULL,
                payload_json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS events (
                id TEXT PRIMARY KEY,
                session_id TEXT NOT NULL,
                timestamp_utc TEXT NOT NULL,
                provider_name TEXT NOT NULL,
                event_id INTEGER NOT NULL,
                level TEXT NOT NULL,
                category TEXT NOT NULL,
                payload_json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS incidents (
                id TEXT PRIMARY KEY,
                session_id TEXT NOT NULL,
                timestamp_utc TEXT NOT NULL,
                type TEXT NOT NULL,
                severity TEXT NOT NULL,
                payload_json TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_samples_session ON samples(session_id, elapsed_seconds);
            CREATE INDEX IF NOT EXISTS idx_events_session ON events(session_id, timestamp_utc);
            CREATE INDEX IF NOT EXISTS idx_incidents_session ON incidents(session_id, timestamp_utc);
            """;
        cmd.ExecuteNonQuery();
    }

    public void SaveSessionHeader(string sessionId, DateTime startedUtc, DateTime endedUtc, string mode, SystemInventorySnapshot inventory)
    {
        lock (_lock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO sessions (session_id, started_utc, ended_utc, mode, inventory_json)
                VALUES ($id, $s, $e, $m, $inv)
                ON CONFLICT(session_id) DO UPDATE SET ended_utc = excluded.ended_utc, inventory_json = excluded.inventory_json;
                """;
            cmd.Parameters.AddWithValue("$id", sessionId);
            cmd.Parameters.AddWithValue("$s", startedUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$e", endedUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$m", mode);
            cmd.Parameters.AddWithValue("$inv", JsonSerializer.Serialize(inventory, JsonOptions));
            cmd.ExecuteNonQuery();
        }
    }

    public void InsertSamplesBatch(string sessionId, IReadOnlyList<TelemetrySample> samples)
    {
        if (samples.Count == 0) return;
        lock (_lock)
        {
            using var tx = _connection.BeginTransaction();
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO samples (session_id, timestamp_utc, elapsed_seconds, payload_json)
                VALUES ($sid, $ts, $el, $json);
                """;
            var pSid = cmd.Parameters.Add("$sid", SqliteType.Text);
            var pTs = cmd.Parameters.Add("$ts", SqliteType.Text);
            var pEl = cmd.Parameters.Add("$el", SqliteType.Real);
            var pJson = cmd.Parameters.Add("$json", SqliteType.Text);

            foreach (var sample in samples)
            {
                pSid.Value = sessionId;
                pTs.Value = sample.TimestampUtc.ToString("O");
                pEl.Value = sample.ElapsedSeconds;
                pJson.Value = JsonSerializer.Serialize(sample, JsonOptions);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public void InsertEventsBatch(string sessionId, IReadOnlyList<SystemEventRecord> events)
    {
        if (events.Count == 0) return;
        lock (_lock)
        {
            using var tx = _connection.BeginTransaction();
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO events (id, session_id, timestamp_utc, provider_name, event_id, level, category, payload_json)
                VALUES ($id, $sid, $ts, $prov, $eid, $lvl, $cat, $json);
                """;
            var pId = cmd.Parameters.Add("$id", SqliteType.Text);
            var pSid = cmd.Parameters.Add("$sid", SqliteType.Text);
            var pTs = cmd.Parameters.Add("$ts", SqliteType.Text);
            var pProv = cmd.Parameters.Add("$prov", SqliteType.Text);
            var pEid = cmd.Parameters.Add("$eid", SqliteType.Integer);
            var pLvl = cmd.Parameters.Add("$lvl", SqliteType.Text);
            var pCat = cmd.Parameters.Add("$cat", SqliteType.Text);
            var pJson = cmd.Parameters.Add("$json", SqliteType.Text);

            foreach (var ev in events)
            {
                pId.Value = ev.Id;
                pSid.Value = sessionId;
                pTs.Value = ev.TimestampUtc.ToString("O");
                pProv.Value = ev.ProviderName;
                pEid.Value = ev.EventId;
                pLvl.Value = ev.Level;
                pCat.Value = ev.Category;
                pJson.Value = JsonSerializer.Serialize(ev, JsonOptions);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public void InsertIncidentsBatch(string sessionId, IReadOnlyList<IncidentRecord> incidents)
    {
        if (incidents.Count == 0) return;
        lock (_lock)
        {
            using var tx = _connection.BeginTransaction();
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO incidents (id, session_id, timestamp_utc, type, severity, payload_json)
                VALUES ($id, $sid, $ts, $type, $sev, $json);
                """;
            var pId = cmd.Parameters.Add("$id", SqliteType.Text);
            var pSid = cmd.Parameters.Add("$sid", SqliteType.Text);
            var pTs = cmd.Parameters.Add("$ts", SqliteType.Text);
            var pType = cmd.Parameters.Add("$type", SqliteType.Text);
            var pSev = cmd.Parameters.Add("$sev", SqliteType.Text);
            var pJson = cmd.Parameters.Add("$json", SqliteType.Text);

            foreach (var inc in incidents)
            {
                pId.Value = inc.Id;
                pSid.Value = sessionId;
                pTs.Value = inc.TimestampUtc.ToString("O");
                pType.Value = inc.Type.ToString();
                pSev.Value = inc.Severity.ToString();
                pJson.Value = JsonSerializer.Serialize(inc, JsonOptions);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public MonitoringSessionSummary? LoadSession(string sessionId)
    {
        lock (_lock)
        {
            DateTime started, ended;
            string mode;
            SystemInventorySnapshot? inventory;

            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText = "SELECT started_utc, ended_utc, mode, inventory_json FROM sessions WHERE session_id = $id;";
                cmd.Parameters.AddWithValue("$id", sessionId);
                using var reader = cmd.ExecuteReader();
                if (!reader.Read()) return null;

                started = DateTime.Parse(reader.GetString(0)).ToUniversalTime();
                ended = DateTime.Parse(reader.GetString(1)).ToUniversalTime();
                mode = reader.GetString(2);
                inventory = JsonSerializer.Deserialize<SystemInventorySnapshot>(reader.GetString(3), JsonOptions);
                if (inventory == null) return null;
            }

            var samples = new List<TelemetrySample>();
            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText = "SELECT payload_json FROM samples WHERE session_id = $id ORDER BY elapsed_seconds ASC;";
                cmd.Parameters.AddWithValue("$id", sessionId);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var s = JsonSerializer.Deserialize<TelemetrySample>(reader.GetString(0), JsonOptions);
                    if (s != null) samples.Add(s);
                }
            }

            var events = new List<SystemEventRecord>();
            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText = "SELECT payload_json FROM events WHERE session_id = $id ORDER BY timestamp_utc ASC;";
                cmd.Parameters.AddWithValue("$id", sessionId);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var e = JsonSerializer.Deserialize<SystemEventRecord>(reader.GetString(0), JsonOptions);
                    if (e != null) events.Add(e);
                }
            }

            var incidents = new List<IncidentRecord>();
            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText = "SELECT payload_json FROM incidents WHERE session_id = $id ORDER BY timestamp_utc ASC;";
                cmd.Parameters.AddWithValue("$id", sessionId);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var i = JsonSerializer.Deserialize<IncidentRecord>(reader.GetString(0), JsonOptions);
                    if (i != null) incidents.Add(i);
                }
            }

            return new MonitoringSessionSummary(sessionId, started, ended, mode, inventory, samples, events, incidents);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_lock)
        {
            _connection.Dispose();
        }
    }
}
