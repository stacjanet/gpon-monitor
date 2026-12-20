using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace GponMonitor.Alarms;

public sealed record AlarmOnt(int OntId, string? Sn, string? Description, string? Cause, bool Back);

public sealed record AlarmRecord(long Id, string Olt, string OltName, string Kind, long? IfIndex, string? Fsp,
    DateTimeOffset Started, DateTimeOffset? Ended, int Total, int Down, int MaxDown, int Power,
    IReadOnlyList<AlarmOnt> Onts, string? Mail, string? Note);

/// <summary>Historia alarmów w SQLite (data/alarms.db).</summary>
public sealed class AlarmStore
{
    private readonly string _cs;
    private readonly object _lock = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public AlarmStore(IHostEnvironment env) : this(Path.Combine(env.ContentRootPath, "data", "alarms.db")) { }

    public AlarmStore(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        _cs = new SqliteConnectionStringBuilder { DataSource = file }.ToString();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS alarms(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                olt TEXT NOT NULL, olt_name TEXT NOT NULL, kind TEXT NOT NULL,
                if_index INTEGER NULL, fsp TEXT NULL,
                started INTEGER NOT NULL, ended INTEGER NULL,
                total INTEGER NOT NULL DEFAULT 0, down INTEGER NOT NULL DEFAULT 0,
                max_down INTEGER NOT NULL DEFAULT 0, power INTEGER NOT NULL DEFAULT 0,
                onts TEXT NOT NULL DEFAULT '[]', mail TEXT NULL, note TEXT NULL);
            CREATE INDEX IF NOT EXISTS ix_alarms_started ON alarms(started);
            CREATE INDEX IF NOT EXISTS ix_alarms_open ON alarms(ended);
            """;
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_cs);
        c.Open();
        return c;
    }

    public long Insert(string olt, string oltName, string kind, long? ifIndex, string? fsp, DateTimeOffset started,
        int total, int down, int power, IReadOnlyList<AlarmOnt> onts, string? note = null)
    {
        lock (_lock)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                INSERT INTO alarms(olt, olt_name, kind, if_index, fsp, started, total, down, max_down, power, onts, note)
                VALUES($o,$n,$k,$i,$f,$s,$t,$d,$d,$p,$j,$note); SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$o", olt);
            cmd.Parameters.AddWithValue("$n", oltName);
            cmd.Parameters.AddWithValue("$k", kind);
            cmd.Parameters.AddWithValue("$i", (object?)ifIndex ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$f", (object?)fsp ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$s", started.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$t", total);
            cmd.Parameters.AddWithValue("$d", down);
            cmd.Parameters.AddWithValue("$p", power);
            cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(onts, Json));
            cmd.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
            return (long)cmd.ExecuteScalar()!;
        }
    }

    public void Update(long id, int down, int maxDown, IReadOnlyList<AlarmOnt>? onts, DateTimeOffset? ended = null, string? note = null)
    {
        lock (_lock)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                UPDATE alarms SET down=$d, max_down=MAX(max_down,$m), onts=COALESCE($j, onts),
                    ended=COALESCE($e, ended), note=COALESCE($note, note) WHERE id=$id
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$d", down);
            cmd.Parameters.AddWithValue("$m", maxDown);
            cmd.Parameters.AddWithValue("$j", onts is null ? DBNull.Value : JsonSerializer.Serialize(onts, Json));
            cmd.Parameters.AddWithValue("$e", ended is { } e ? e.ToUnixTimeSeconds() : DBNull.Value);
            cmd.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    public void SetMail(IEnumerable<long> ids, string status)
    {
        lock (_lock)
        {
            using var c = Open();
            foreach (var id in ids)
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = "UPDATE alarms SET mail=CASE WHEN mail IS NULL OR mail='' THEN $m ELSE mail || '; ' || $m END WHERE id=$id";
                cmd.Parameters.AddWithValue("$id", id);
                cmd.Parameters.AddWithValue("$m", status);
                cmd.ExecuteNonQuery();
            }
        }
    }

    public IReadOnlyList<AlarmRecord> Active() => Query("ended IS NULL", null);

    public IReadOnlyList<AlarmRecord> Recent(int days, int limit = 500) =>
        Query("ended IS NOT NULL AND started >= $from", DateTimeOffset.UtcNow.AddDays(-Math.Clamp(days, 1, 3650)).ToUnixTimeSeconds(), limit);

    private IReadOnlyList<AlarmRecord> Query(string where, long? from, int limit = 1000)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT id, olt, olt_name, kind, if_index, fsp, started, ended, total, down, max_down, power, onts, mail, note
            FROM alarms WHERE {where} ORDER BY started DESC LIMIT {limit}
            """;
        if (from is { } f) cmd.Parameters.AddWithValue("$from", f);
        using var r = cmd.ExecuteReader();
        var list = new List<AlarmRecord>();
        while (r.Read())
        {
            IReadOnlyList<AlarmOnt> onts;
            try { onts = JsonSerializer.Deserialize<List<AlarmOnt>>(r.GetString(12), Json) ?? new(); }
            catch (JsonException) { onts = Array.Empty<AlarmOnt>(); }
            list.Add(new AlarmRecord(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.IsDBNull(4) ? null : r.GetInt64(4), r.IsDBNull(5) ? null : r.GetString(5),
                DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(6)).ToLocalTime(),
                r.IsDBNull(7) ? null : DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(7)).ToLocalTime(),
                r.GetInt32(8), r.GetInt32(9), r.GetInt32(10), r.GetInt32(11), onts,
                r.IsDBNull(13) ? null : r.GetString(13), r.IsDBNull(14) ? null : r.GetString(14)));
        }
        return list;
    }

    public int Cleanup(int retentionDays)
    {
        lock (_lock)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DELETE FROM alarms WHERE ended IS NOT NULL AND ended < $c";
            cmd.Parameters.AddWithValue("$c", DateTimeOffset.UtcNow.AddDays(-Math.Max(1, retentionDays)).ToUnixTimeSeconds());
            return cmd.ExecuteNonQuery();
        }
    }
}
