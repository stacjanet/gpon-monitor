using System.Collections.Concurrent;
using GponMonitor.Config;
using GponMonitor.Snmp;
using Lextm.SharpSnmpLib;

namespace GponMonitor.Huawei;

public sealed record RxSnapshot(DateTimeOffset? At, bool Loading, string? Error,
    IReadOnlyDictionary<(long IfIndex, int OntId), double?> Values);

/// <summary>
/// Moc Rx wszystkich ONT czytana w tle, niezależnie od listy ONT. Na MA5800 OLT liczy moc
/// dla każdego ONT na żywo, więc walk 900 ONT trwa kilka minut – lista nie może na to czekać.
/// </summary>
public sealed class RxPowerStore
{
    private sealed class State
    {
        public DateTimeOffset? At;
        public Task? Running;
        public string? Error;
        public DateTimeOffset? ErrorAt;
        public IReadOnlyDictionary<(long, int), double?> Values = new Dictionary<(long, int), double?>();
        public IReadOnlyDictionary<(long, int), double?> OltValues = new Dictionary<(long, int), double?>();
    }

    private readonly ConcurrentDictionary<string, State> _states = new();
    private readonly ISnmpClient _snmp;
    private readonly SnmpDiagnostics _diag;
    private readonly ConfigStore _cfg;
    private readonly ILogger<RxPowerStore> _log;
    private readonly History.HistoryStore _history;

    public RxPowerStore(ISnmpClient snmp, SnmpDiagnostics diag, ConfigStore cfg, ILogger<RxPowerStore> log,
        History.HistoryStore history)
    {
        _history = history;
        _snmp = snmp;
        _diag = diag;
        _cfg = cfg;
        _log = log;
    }

    /// <summary>Zwraca to, co jest, i w razie potrzeby uruchamia odświeżenie w tle.</summary>
    public RxSnapshot Get(OltConfig olt, bool startIfStale = true)
    {
        var mon = _cfg.CurrentValue.Monitoring;
        var st = _states.GetOrAdd(olt.Id, _ => new State());
        lock (st)
        {
            var now = DateTimeOffset.Now;
            var stale = st.At is null || now - st.At > TimeSpan.FromMinutes(Math.Max(1, mon.RxCacheMinutes));
            // Po błędzie nie ponawiaj od razu – odczekaj 2 minuty.
            var backoff = st.ErrorAt is { } e && now - e < TimeSpan.FromMinutes(2);
            if ((mon.RxPowerInList || mon.HistoryEnabled) && startIfStale && stale && st.Running is null && !backoff)
                st.Running = Task.Run(() => LoadAsync(olt, st));
            return new RxSnapshot(st.At, st.Running is not null, st.Error, st.Values);
        }
    }

    private async Task LoadAsync(OltConfig olt, State st)
    {
        var mon = _cfg.CurrentValue.Monitoring;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var q = olt.WithQuery(mon.RxWalkTimeoutMs, mon.RxWalkMaxRepetitions);
            var vars = await _snmp.WalkAsync(q, HuaweiOids.OntRxPower, CancellationToken.None);
            var map = new Dictionary<(long, int), double?>();
            foreach (var v in vars)
            {
                var idx = HuaweiParsers.IndexOf(v.Id, HuaweiOids.OntRxPower);
                if (idx.Length >= 2) map[((long)idx[0], (int)idx[1])] = HuaweiParsers.ParseOntPower(v.Data);
            }
            lock (st)
            {
                st.Values = map;
                st.At = DateTimeOffset.Now;
                st.Error = null;
                st.ErrorAt = null;
            }
            _diag.RecordTotal(olt.Id, "moc Rx (w tle)", map.Count, sw.ElapsedMilliseconds);
            // Moc odbierana na OLT od każdego ONT – osobny walk, po zakończeniu pierwszego (nie obciąża OLT naraz).
            var oltMap = new Dictionary<(long, int), double?>();
            if (mon.OltRxInHistory && mon.HistoryEnabled)
            {
                var sw2 = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    var oltVars = await _snmp.WalkAsync(q, HuaweiOids.OltRxOntPower, CancellationToken.None);
                    foreach (var v in oltVars)
                    {
                        var idx = HuaweiParsers.IndexOf(v.Id, HuaweiOids.OltRxOntPower);
                        if (idx.Length >= 2) oltMap[((long)idx[0], (int)idx[1])] = HuaweiParsers.ParseOltRxPower(v.Data);
                    }
                    _diag.RecordTotal(olt.Id, "moc Rx na OLT (w tle)", oltMap.Count, sw2.ElapsedMilliseconds);
                }
                catch (Exception ex)
                {
                    _diag.RecordTotal(olt.Id, "moc Rx na OLT (w tle)", 0, sw2.ElapsedMilliseconds, ex.Message);
                    _log.LogWarning("Odczyt mocy Rx na OLT {Olt} nieudany: {Msg}", olt.Name, ex.Message);
                }
            }
            lock (st) st.OltValues = oltMap;
            try { _history.SaveSnapshot(olt.Id, DateTimeOffset.Now, map, oltMap); }
            catch (Exception ex) { _log.LogWarning("Zapis historii {Olt}: {Msg}", olt.Name, ex.Message); }
        }
        catch (Exception ex)
        {
            lock (st)
            {
                st.Error = ex.Message;
                st.ErrorAt = DateTimeOffset.Now;
            }
            _diag.RecordTotal(olt.Id, "moc Rx (w tle)", 0, sw.ElapsedMilliseconds, ex.Message);
            _log.LogWarning("Odczyt mocy Rx {Olt} nieudany: {Msg}", olt.Name, ex.Message);
        }
        finally
        {
            lock (st) st.Running = null;
        }
    }
}
