using GponMonitor.Config;

namespace GponMonitor.Alarms;

/// <summary>Stan jednego ONT widziany przez monitoring awarii.</summary>
public sealed class OntTrack
{
    public bool Online;
    /// <summary>Kiedy monitoring zauważył przejście online → offline.</summary>
    public DateTimeOffset? DownAt;
    public int? Cause;
    public string? Sn;
    public string? Description;
}

/// <summary>Trwająca awaria masowa na porcie PON.</summary>
public sealed class ActiveAlarm
{
    public long Id;
    public long IfIndex;
    public string Fsp = "";
    public DateTimeOffset Started;
    /// <summary>ONT portu pracujące tuż przed awarią (online + te, które padły).</summary>
    public int Total;
    /// <summary>Ile ONT padło w tym samym czasie z powodu zaniku zasilania (tylko informacyjnie).</summary>
    public int Power;
    public int MaxDown;
    public readonly HashSet<int> Affected = new();
    /// <summary>SN, opis i przyczyna zapamiętane w chwili awarii.</summary>
    public readonly Dictionary<int, AlarmOnt> Info = new();
}

public enum AlarmEventKind { Raised, Updated, Cleared }

public sealed record AlarmEvent(AlarmEventKind Kind, ActiveAlarm Alarm, int StillDown, int Recovered);

/// <summary>Stan monitoringu jednego OLT.</summary>
public sealed class OltAlarmState
{
    public readonly Dictionary<(long IfIndex, int OntId), OntTrack> Onts = new();
    public readonly Dictionary<long, ActiveAlarm> PortAlarms = new();
    public bool Initialized;
    public int Failures;
    public long? OltAlarmId;
    public DateTimeOffset? OltAlarmStarted;
    public DateTimeOffset? LastCheck;
    public DateTimeOffset? LastOk;
    public string? LastError;
    public long LastCheckMs;
    public bool Running;
    /// <summary>Alarmy stanu kart: klucz "temp:F/S" lub "board:F/S".</summary>
    public readonly Dictionary<string, (long Id, DateTimeOffset Started, int Max)> HealthAlarms = new();
    public DateTimeOffset? LastHealth;
    public bool HealthRunning;
    public string? HealthError;
}

/// <summary>
/// Logika wykrywania awarii masowych – bez SNMP i bez bazy, żeby dało się ją testować.
/// Awaria portu: w oknie <see cref="AlarmsConfig.WindowMinutes"/> padło co najmniej MinOnts ONT
/// i co najmniej MinPercent% ONT, które przed chwilą pracowały – nie licząc ONT z przyczyną
/// z listy IgnoreDownCauses (domyślnie dying-gasp = zanik zasilania u klienta).
/// </summary>
public static class AlarmDetector
{
    /// <summary>
    /// Nanosi bieżący stan (true = online) i zwraca ONT, które od poprzedniego sprawdzenia przeszły w offline.
    /// Pierwsze sprawdzenie tylko zapamiętuje stan – ONT offline od dawna nie są nową awarią.
    /// </summary>
    public static List<(long IfIndex, int OntId)> ApplyStatus(OltAlarmState st,
        IReadOnlyDictionary<(long IfIndex, int OntId), bool> current, DateTimeOffset now)
    {
        var newlyDown = new List<(long, int)>();
        foreach (var (k, online) in current)
        {
            if (!st.Onts.TryGetValue(k, out var t))
            {
                st.Onts[k] = new OntTrack { Online = online };
                continue;
            }
            if (t.Online && !online)
            {
                t.DownAt = now;
                t.Cause = null;
                if (st.Initialized) newlyDown.Add(k);
            }
            else if (!t.Online && online)
            {
                t.DownAt = null;
                t.Cause = null;
            }
            t.Online = online;
        }
        // ONT skasowane z OLT
        foreach (var k in st.Onts.Keys.Where(k => !current.ContainsKey(k)).ToList()) st.Onts.Remove(k);
        st.Initialized = true;
        return newlyDown;
    }

    public static List<AlarmEvent> Evaluate(OltAlarmState st, AlarmsConfig cfg, DateTimeOffset now,
        Func<long, string> fspOf)
    {
        var events = new List<AlarmEvent>();
        var ignored = cfg.IgnoredCauses;
        var windowStart = now - TimeSpan.FromMinutes(Math.Max(1, cfg.WindowMinutes));
        var minOnts = Math.Max(1, cfg.MinOnts);
        var byPort = st.Onts.GroupBy(kv => kv.Key.IfIndex).ToDictionary(g => g.Key, g => g.ToList());

        foreach (var (ifIndex, onts) in byPort)
        {
            var onlineNow = onts.Count(o => o.Value.Online);
            var recentAll = onts.Where(o => !o.Value.Online && o.Value.DownAt >= windowStart).ToList();
            var recent = recentAll.Where(o => o.Value.Cause is not { } c || !ignored.Contains(c)).ToList();

            if (st.PortAlarms.TryGetValue(ifIndex, out var a))
            {
                var added = 0;
                foreach (var r in recent)
                    if (a.Affected.Add(r.Key.OntId)) added++;
                var (still, back) = Count(st, a);
                a.MaxDown = Math.Max(a.MaxDown, still);
                if (a.Affected.Count == 0 || back * 100 >= Math.Clamp(cfg.ClearPercent, 1, 100) * a.Affected.Count)
                {
                    st.PortAlarms.Remove(ifIndex);
                    events.Add(new AlarmEvent(AlarmEventKind.Cleared, a, still, back));
                }
                else if (added > 0)
                {
                    events.Add(new AlarmEvent(AlarmEventKind.Updated, a, still, back));
                }
                continue;
            }

            var before = onlineNow + recentAll.Count;
            if (recent.Count >= minOnts && before > 0 && recent.Count * 100 >= Math.Clamp(cfg.MinPercent, 1, 100) * before)
            {
                var n = new ActiveAlarm
                {
                    IfIndex = ifIndex, Fsp = fspOf(ifIndex), Started = now,
                    Total = before, Power = recentAll.Count - recent.Count, MaxDown = recent.Count,
                };
                foreach (var r in recent) n.Affected.Add(r.Key.OntId);
                st.PortAlarms[ifIndex] = n;
                events.Add(new AlarmEvent(AlarmEventKind.Raised, n, recent.Count, 0));
            }
        }

        // Port zniknął (np. wyjęta karta) – alarmu nie da się już śledzić, zamykamy go.
        foreach (var ifIndex in st.PortAlarms.Keys.Where(i => !byPort.ContainsKey(i)).ToList())
        {
            var a = st.PortAlarms[ifIndex];
            st.PortAlarms.Remove(ifIndex);
            events.Add(new AlarmEvent(AlarmEventKind.Cleared, a, 0, a.Affected.Count));
        }
        return events;
    }

    /// <summary>(nadal offline, wróciły) – ONT skasowany z OLT liczy się jako „wrócił”.</summary>
    public static (int Still, int Back) Count(OltAlarmState st, ActiveAlarm a)
    {
        var still = a.Affected.Count(id => st.Onts.TryGetValue((a.IfIndex, id), out var t) && !t.Online);
        return (still, a.Affected.Count - still);
    }
}
