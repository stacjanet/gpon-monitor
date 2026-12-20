using GponMonitor.Config;
using Microsoft.Data.Sqlite;

namespace GponMonitor.History;

public sealed record RxPoint(long T, double Rx, double? OltRx);
public sealed record SignalDrop(long IfIndex, int OntId, double Baseline, double Current, double Drop, int Samples);

/// <summary>Historia mocy Rx ONT w SQLite (data/history.db).</summary>
public sealed class HistoryStore
{
    private readonly string _cs;
    private readonly ConfigStore _cfg;
    private readonly ILogger<HistoryStore> _log;
    private readonly object _writeLock = new();
    private readonly Dictionary<string, DateTimeOffset> _lastSaved = new();

    public HistoryStore(IHostEnvironment env, ConfigStore cfg, ILogger<HistoryStore> log)
    {
        _cfg = cfg;
        _log = log;
        var dir = Path.Combine(env.ContentRootPath, "data");
        Directory.CreateDirectory(dir);
        _cs = new SqliteConnectionStringBuilder { DataSource = Path.Combine(dir, "history.db"), Cache = SqliteCacheMode.Shared }.ToString();
        using var c = Open();
        Exec(c, """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS rx_samples(
                olt TEXT NOT NULL, if_index INTEGER NOT NULL, ont_id INTEGER NOT NULL,
                ts INTEGER NOT NULL, rx INTEGER NOT NULL,
                PRIMARY KEY(olt, if_index, ont_id, ts)) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS ix_rx_olt_ts ON rx_samples(olt, ts);
            """);
        // Kolumna mocy na OLT (od wersji 1.7.0) – dopisywana do istniejącej bazy.
        using (var ti = c.CreateCommand())
        {
            ti.CommandText = "SELECT COUNT(*) FROM pragma_table_info('rx_samples') WHERE name='olt_rx'";
            if ((long)ti.ExecuteScalar()! == 0) Exec(c, "ALTER TABLE rx_samples ADD COLUMN olt_rx INTEGER NULL");
        }
        // Ostatni zapis po restarcie, żeby nie zapisać dwa razy w jednym okresie.
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT olt, MAX(ts) FROM rx_samples GROUP BY olt";
        using var r = cmd.ExecuteReader();
        while (r.Read()) _lastSaved[r.GetString(0)] = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(1));
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_cs);
        c.Open();
        return c;
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private MonitoringConfig Mon => _cfg.CurrentValue.Monitoring;

    /// <summary>Zapisuje odczyt mocy całego OLT, o ile od poprzedniego minął HistoryIntervalMinutes.</summary>
    public void SaveSnapshot(string olt, DateTimeOffset at, IReadOnlyDictionary<(long IfIndex, int OntId), double?> values,
        IReadOnlyDictionary<(long IfIndex, int OntId), double?>? oltValues = null)
    {
        if (!Mon.HistoryEnabled) return;
        lock (_writeLock)
        {
            if (_lastSaved.TryGetValue(olt, out var last) &&
                at - last < TimeSpan.FromMinutes(Math.Max(1, Mon.HistoryIntervalMinutes) - 1)) return;
            var ts = at.ToUnixTimeSeconds();
            var n = 0;
            using var c = Open();
            using var tx = c.BeginTransaction();
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT OR REPLACE INTO rx_samples(olt, if_index, ont_id, ts, rx, olt_rx) VALUES($o,$i,$n,$t,$r,$l)";
            var pO = cmd.Parameters.Add("$o", SqliteType.Text);
            var pI = cmd.Parameters.Add("$i", SqliteType.Integer);
            var pN = cmd.Parameters.Add("$n", SqliteType.Integer);
            var pT = cmd.Parameters.Add("$t", SqliteType.Integer);
            var pR = cmd.Parameters.Add("$r", SqliteType.Integer);
            var pL = cmd.Parameters.Add("$l", SqliteType.Integer);
            foreach (var (k, v) in values)
            {
                if (v is null) continue;
                pO.Value = olt; pI.Value = k.IfIndex; pN.Value = k.OntId; pT.Value = ts;
                pR.Value = (int)Math.Round(v.Value * 100);
                pL.Value = oltValues is not null && oltValues.TryGetValue(k, out var ov) && ov is { } o
                    ? (int)Math.Round(o * 100) : DBNull.Value;
                cmd.ExecuteNonQuery();
                n++;
            }
            tx.Commit();
            _lastSaved[olt] = at;
            _log.LogInformation("Historia: zapisano {Count} odczytów mocy dla {Olt}", n, olt);
        }
    }

    public IReadOnlyList<RxPoint> GetHistory(string olt, long ifIndex, int ontId, int days)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT ts, rx, olt_rx FROM rx_samples WHERE olt=$o AND if_index=$i AND ont_id=$n AND ts>=$f ORDER BY ts";
        cmd.Parameters.AddWithValue("$o", olt);
        cmd.Parameters.AddWithValue("$i", ifIndex);
        cmd.Parameters.AddWithValue("$n", ontId);
        cmd.Parameters.AddWithValue("$f", DateTimeOffset.UtcNow.AddDays(-Math.Clamp(days, 1, 366)).ToUnixTimeSeconds());
        using var r = cmd.ExecuteReader();
        var list = new List<RxPoint>();
        while (r.Read()) list.Add(new RxPoint(r.GetInt64(0), r.GetInt32(1) / 100.0, r.IsDBNull(2) ? null : r.GetInt32(2) / 100.0));
        return list;
    }

    /// <summary>
    /// ONT, których ostatni odczyt jest niższy od średniej z ostatnich <paramref name="baselineDays"/> dni
    /// (bez ostatnich 6 godzin) o co najmniej <paramref name="thresholdDb"/>.
    /// </summary>
    public (DateTimeOffset? LatestAt, IReadOnlyList<SignalDrop> Drops) GetDrops(string olt, double thresholdDb, int baselineDays)
    {
        using var c = Open();
        using var cmdMax = c.CreateCommand();
        cmdMax.CommandText = "SELECT MAX(ts) FROM rx_samples WHERE olt=$o";
        cmdMax.Parameters.AddWithValue("$o", olt);
        var maxObj = cmdMax.ExecuteScalar();
        if (maxObj is null or DBNull) return (null, Array.Empty<SignalDrop>());
        var latest = (long)maxObj;
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT l.if_index, l.ont_id, b.avg_rx, l.rx, b.n
            FROM rx_samples l
            JOIN (SELECT if_index, ont_id, AVG(rx) AS avg_rx, COUNT(*) AS n
                  FROM rx_samples WHERE olt=$o AND ts BETWEEN $from AND $to
                  GROUP BY if_index, ont_id) b
              ON b.if_index=l.if_index AND b.ont_id=l.ont_id
            WHERE l.olt=$o AND l.ts=$latest AND b.avg_rx - l.rx >= $thr
            ORDER BY b.avg_rx - l.rx DESC
            """;
        cmd.Parameters.AddWithValue("$o", olt);
        cmd.Parameters.AddWithValue("$latest", latest);
        cmd.Parameters.AddWithValue("$from", latest - (long)Math.Clamp(baselineDays, 1, 90) * 86400);
        cmd.Parameters.AddWithValue("$to", latest - 6 * 3600);
        cmd.Parameters.AddWithValue("$thr", (int)Math.Round(thresholdDb * 100));
        using var r = cmd.ExecuteReader();
        var list = new List<SignalDrop>();
        while (r.Read())
        {
            var avg = r.GetDouble(2) / 100.0;
            var cur = r.GetInt32(3) / 100.0;
            list.Add(new SignalDrop(r.GetInt64(0), r.GetInt32(1), Math.Round(avg, 2), cur, Math.Round(avg - cur, 2), r.GetInt32(4)));
        }
        return (DateTimeOffset.FromUnixTimeSeconds(latest).ToLocalTime(), list);
    }

    public void Cleanup()
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Max(1, Mon.HistoryRetentionDays)).ToUnixTimeSeconds();
        lock (_writeLock)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DELETE FROM rx_samples WHERE ts < $c";
            cmd.Parameters.AddWithValue("$c", cutoff);
            var n = cmd.ExecuteNonQuery();
            if (n > 0) _log.LogInformation("Historia: usunięto {Count} starych odczytów", n);
        }
    }
}

/// <summary>Co minutę dba, by moc Rx każdego OLT była odczytywana (i zapisywana do historii); raz na dobę czyści stare dane.</summary>
public sealed class HistoryCollector : BackgroundService
{
    private readonly ConfigStore _cfg;
    private readonly Huawei.RxPowerStore _rx;
    private readonly HistoryStore _store;
    private readonly ILogger<HistoryCollector> _log;

    public HistoryCollector(ConfigStore cfg, Huawei.RxPowerStore rx, HistoryStore store, ILogger<HistoryCollector> log)
    {
        _cfg = cfg;
        _rx = rx;
        _store = store;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
        var lastCleanup = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var cfg = _cfg.CurrentValue;
                if (cfg.Monitoring.HistoryEnabled)
                {
                    foreach (var olt in cfg.Olts) _rx.Get(olt); // startuje odczyt w tle, jeśli stary
                    if (DateTimeOffset.Now - lastCleanup > TimeSpan.FromHours(24))
                    {
                        _store.Cleanup();
                        lastCleanup = DateTimeOffset.Now;
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning("Zbieranie historii: {Msg}", ex.Message);
            }
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
    }
}
