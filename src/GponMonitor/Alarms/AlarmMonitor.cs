using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using GponMonitor.Config;
using GponMonitor.Huawei;
using GponMonitor.Snmp;
using static GponMonitor.Huawei.HuaweiParsers;

namespace GponMonitor.Alarms;

public sealed record OltMonitorView(string Id, string Name, bool Enabled, string? LastCheck, string? LastOk,
    string? LastError, int Failures, int Onts, int Online, long CheckMs, int ActiveAlarms);

/// <summary>
/// Co CheckIntervalSeconds czyta stan ONT każdego OLT (jeden walk), wykrywa awarie masowe na portach PON
/// i brak odpowiedzi OLT, zapisuje je do bazy i wysyła e-mail.
/// </summary>
public sealed class AlarmMonitor : BackgroundService
{
    private sealed record MailJob(string Subject, string Body, long[] AlarmIds, string Label);

    private readonly ConfigStore _cfg;
    private readonly ISnmpClient _snmp;
    private readonly HuaweiGponService _svc;
    private readonly AlarmStore _store;
    private readonly Mailer _mailer;
    private readonly SnmpDiagnostics _diag;
    private readonly ILogger<AlarmMonitor> _log;
    private readonly ConcurrentDictionary<string, OltAlarmState> _states = new();
    private readonly Channel<MailJob> _mail = Channel.CreateUnbounded<MailJob>();

    public AlarmMonitor(ConfigStore cfg, ISnmpClient snmp, HuaweiGponService svc, AlarmStore store, Mailer mailer,
        SnmpDiagnostics diag, ILogger<AlarmMonitor> log)
    {
        _cfg = cfg;
        _snmp = snmp;
        _svc = svc;
        _store = store;
        _mailer = mailer;
        _diag = diag;
        _log = log;
    }

    private AlarmsConfig Cfg => _cfg.CurrentValue.Alarms;

    // ------------------------------------------------------------------ pętla

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        Restore();
        _ = Task.Run(() => MailWorker(stop), stop);
        try { await Task.Delay(TimeSpan.FromSeconds(15), stop); } catch (OperationCanceledException) { return; }
        var lastCleanup = DateTimeOffset.MinValue;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var cfg = _cfg.CurrentValue;
                if (cfg.Alarms.Enabled)
                {
                    var interval = TimeSpan.FromSeconds(Math.Max(30, cfg.Alarms.CheckIntervalSeconds));
                    foreach (var olt in cfg.Olts.Where(o => o.AlarmsEnabled))
                    {
                        var st = _states.GetOrAdd(olt.Id, _ => new OltAlarmState());
                        lock (st)
                        {
                            if (st.Running || (st.LastCheck is { } lc && DateTimeOffset.Now - lc < interval)) continue;
                            st.Running = true;
                        }
                        _ = Task.Run(() => CheckAsync(olt, st, stop), stop);
                    }
                    var hInterval = TimeSpan.FromSeconds(Math.Max(60, cfg.Alarms.HealthCheckSeconds));
                    foreach (var olt in cfg.Olts.Where(o => o.AlarmsEnabled))
                    {
                        var st = _states.GetOrAdd(olt.Id, _ => new OltAlarmState());
                        lock (st)
                        {
                            if (st.HealthRunning || st.OltAlarmId is not null ||
                                (st.LastHealth is { } lh && DateTimeOffset.Now - lh < hInterval)) continue;
                            st.HealthRunning = true;
                        }
                        _ = Task.Run(() => HealthCheckAsync(olt, st, stop), stop);
                    }
                }
                if (DateTimeOffset.Now - lastCleanup > TimeSpan.FromHours(24))
                {
                    _store.Cleanup(cfg.Alarms.RetentionDays);
                    lastCleanup = DateTimeOffset.Now;
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning("Monitoring awarii: {Msg}", ex.Message);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(5), stop); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Po restarcie aplikacji trwające alarmy są śledzone dalej.</summary>
    private void Restore()
    {
        try
        {
            foreach (var r in _store.Active())
            {
                var st = _states.GetOrAdd(r.Olt, _ => new OltAlarmState());
                if (r.Kind is "temp" or "board" && r.Fsp is not null)
                {
                    st.HealthAlarms[$"{r.Kind}:{r.Fsp}"] = (r.Id, r.Started, r.MaxDown);
                }
                else if (r.Kind == "olt")
                {
                    st.OltAlarmId = r.Id;
                    st.OltAlarmStarted = r.Started;
                    st.Failures = Math.Max(1, Cfg.OltUnreachableChecks);
                }
                else if (r.IfIndex is { } ifIndex)
                {
                    var a = new ActiveAlarm
                    {
                        Id = r.Id, IfIndex = ifIndex, Fsp = r.Fsp ?? ifIndex.ToString(), Started = r.Started,
                        Total = r.Total, Power = r.Power, MaxDown = r.MaxDown,
                    };
                    foreach (var o in r.Onts) { a.Affected.Add(o.OntId); a.Info[o.OntId] = o; }
                    st.PortAlarms[ifIndex] = a;
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning("Nie udało się wczytać trwających alarmów: {Msg}", ex.Message);
        }
    }

    // ------------------------------------------------------------------ sprawdzenie OLT

    private async Task CheckAsync(OltConfig olt, OltAlarmState st, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var now = DateTimeOffset.Now;
        var cfg = Cfg;
        try
        {
            var vars = await _snmp.WalkAsync(olt, HuaweiOids.OntRunStatus, ct);
            var current = new Dictionary<(long, int), bool>(vars.Count);
            foreach (var v in vars)
            {
                var idx = IndexOf(v.Id, HuaweiOids.OntRunStatus);
                if (idx.Length >= 2) current[((long)idx[0], (int)idx[1])] = ToInt(v.Data) == 1;
            }

            List<(long IfIndex, int OntId)> newlyDown;
            lock (st) newlyDown = AlarmDetector.ApplyStatus(st, current, now);
            if (newlyDown.Count > 0) await FillDetailsAsync(olt, st, newlyDown, ct);

            Dictionary<long, PonPort> ports;
            try { ports = (await _svc.GetPonPortsAsync(olt, ct)).ToDictionary(p => p.IfIndex); }
            catch (Exception) { ports = new(); }
            string FspOf(long i) => ports.TryGetValue(i, out var p) ? p.Fsp
                : DecodeGponIfIndex(i) is { } d ? $"{d.Frame}/{d.Slot}/{d.Port}" : i.ToString();

            List<AlarmEvent> events;
            lock (st) events = AlarmDetector.Evaluate(st, cfg, now, FspOf);
            _diag.RecordTotal(olt.Id, "monitoring awarii", current.Count, sw.ElapsedMilliseconds);

            // OLT znów odpowiada
            if (st.OltAlarmId is { } oltAlarm)
            {
                var since = st.OltAlarmStarted ?? now;
                _store.Update(oltAlarm, 0, 0, null, now);
                st.OltAlarmId = null;
                st.OltAlarmStarted = null;
                _log.LogInformation("ALARM: {Olt} znów odpowiada po {Dur}", olt.Name, Duration(now - since));
                if (cfg.NotifyRecovery)
                    Queue($"{Label(olt)} znów odpowiada (przerwa {Duration(now - since)})",
                        $"{Label(olt)} ({olt.Host}) znów odpowiada na zapytania SNMP.\n\n" +
                        $"Brak odpowiedzi od: {since:yyyy-MM-dd HH:mm}\nOdpowiada od:      {now:yyyy-MM-dd HH:mm}\n" +
                        $"Czas przerwy:      {Duration(now - since)}\n" + Footer(olt), new[] { oltAlarm }, "koniec");
            }

            HandleEvents(olt, st, events, now);
            lock (st)
            {
                st.Failures = 0;
                st.LastError = null;
                st.LastOk = now;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            int failures;
            lock (st)
            {
                failures = ++st.Failures;
                st.LastError = ex.Message;
            }
            _log.LogWarning("Monitoring awarii {Olt}: sprawdzenie nieudane ({N}): {Msg}", olt.Name, failures, ex.Message);
            if (cfg.OltUnreachableChecks > 0 && failures >= cfg.OltUnreachableChecks && st.OltAlarmId is null)
            {
                var id = _store.Insert(olt.Id, olt.Name, "olt", null, null, now, 0, 0, 0,
                    Array.Empty<AlarmOnt>(), ex.Message);
                st.OltAlarmId = id;
                st.OltAlarmStarted = now;
                _log.LogWarning("ALARM: {Olt} nie odpowiada na SNMP ({N} prób)", olt.Name, failures);
                Queue($"{Label(olt)} nie odpowiada",
                    $"{Label(olt)} ({olt.Host}) nie odpowiada na zapytania SNMP.\n\n" +
                    $"Czas:             {now:yyyy-MM-dd HH:mm}\nNieudane próby:   {failures} z rzędu " +
                    $"(co {Math.Max(30, cfg.CheckIntervalSeconds)} s)\nOstatni błąd:     {ex.Message}\n\n" +
                    "Możliwe przyczyny: brak zasilania lub awaria OLT, brak łączności z siecią zarządzania, " +
                    "zmiana community SNMP.\n" + Footer(olt), new[] { id }, "awaria");
            }
        }
        finally
        {
            lock (st)
            {
                st.LastCheck = now;
                st.LastCheckMs = sw.ElapsedMilliseconds;
                st.Running = false;
            }
        }
    }

    /// <summary>Przyczyna rozłączenia, SN i opis tylko dla ONT, które właśnie padły (po kilka w jednym GET).</summary>
    private async Task FillDetailsAsync(OltConfig olt, OltAlarmState st, List<(long IfIndex, int OntId)> keys,
        CancellationToken ct)
    {
        foreach (var chunk in keys.Chunk(8))
        {
            var oids = chunk.SelectMany(k => new[]
            {
                $"{HuaweiOids.OntLastDownCause}.{k.IfIndex}.{k.OntId}",
                $"{HuaweiOids.OntSn}.{k.IfIndex}.{k.OntId}",
                $"{HuaweiOids.OntDescription}.{k.IfIndex}.{k.OntId}",
            }).ToList();
            try
            {
                var res = await _snmp.GetAsync(olt, oids, ct);
                lock (st)
                {
                    for (var i = 0; i < chunk.Length && i * 3 + 2 < res.Count; i++)
                    {
                        if (!st.Onts.TryGetValue(chunk[i], out var t)) continue;
                        t.Cause = ToValidInt(res[i * 3].Data);
                        t.Sn = ParseSerial(res[i * 3 + 1].Data).Display;
                        t.Description = ToText(res[i * 3 + 2].Data);
                    }
                }
            }
            catch (SnmpQueryException ex)
            {
                // Bez przyczyny ONT liczy się do awarii (lepiej fałszywy alarm niż przegapiona awaria).
                _log.LogWarning("Monitoring awarii {Olt}: nie odczytano przyczyny rozłączenia: {Msg}", olt.Name, ex.Message);
            }
        }
    }

    // ------------------------------------------------------------------ stan kart OLT

    private async Task HealthCheckAsync(OltConfig olt, OltAlarmState st, CancellationToken ct)
    {
        var now = DateTimeOffset.Now;
        var cfg = Cfg;
        try
        {
            var h = await _svc.GetOltHealthAsync(olt, true, ct);
            var seen = new HashSet<string>();
            foreach (var b in h.Boards)
            {
                var slot = $"{b.Frame}/{b.Slot}";
                var label = $"karta {slot}{(b.Name is null ? "" : $" ({b.Name})")}";

                // temperatura
                var tKey = $"temp:{slot}";
                seen.Add(tKey);
                if (cfg.TempAlarmC > 0 && b.TemperatureC is { } t)
                {
                    if (st.HealthAlarms.TryGetValue(tKey, out var a))
                    {
                        var max = Math.Max(a.Max, t);
                        st.HealthAlarms[tKey] = (a.Id, a.Started, max);
                        if (t <= cfg.TempAlarmC - 5)
                            ClearHealth(olt, st, tKey, t, now, $"Temperatura {label} spadła do {t}°C (maksymalnie {max}°C).");
                        else
                            _store.Update(a.Id, t, max, null);
                    }
                    else if (t >= cfg.TempAlarmC)
                    {
                        var id = _store.Insert(olt.Id, olt.Name, "temp", null, slot, now, t, t, 0,
                            Array.Empty<AlarmOnt>(), $"{label}: {t}°C (próg {cfg.TempAlarmC}°C)");
                        st.HealthAlarms[tKey] = (id, now, t);
                        _log.LogWarning("ALARM: {Olt} {Label} – temperatura {T}°C", olt.Name, label, t);
                        Queue($"TEMPERATURA: {olt.Name} {label} – {t}°C",
                            $"Wysoka temperatura na {Label(olt)} ({olt.Host}).\n\n" +
                            $"Karta:        {label}\nTemperatura:  {t}°C (próg alarmu {cfg.TempAlarmC}°C)\n" +
                            $"Czas:         {now:yyyy-MM-dd HH:mm}\n\n" + BoardTable(h) +
                            "\nSprawdź wentylatory, filtry i temperaturę w pomieszczeniu.\n" + Footer(olt),
                            new[] { id }, "awaria");
                    }
                }

                // awaria karty
                var bKey = $"board:{slot}";
                seen.Add(bKey);
                if (!cfg.BoardFaultAlarm) continue;
                if (st.HealthAlarms.ContainsKey(bKey))
                {
                    if (!b.Faulty)
                        ClearHealth(olt, st, bKey, 0, now, $"{label} pracuje normalnie (stan: {b.Status}).");
                }
                else if (b.Faulty)
                {
                    var id = _store.Insert(olt.Id, olt.Name, "board", null, slot, now, 0, 0, 0,
                        Array.Empty<AlarmOnt>(), $"{label}: {b.Status}");
                    st.HealthAlarms[bKey] = (id, now, 0);
                    _log.LogWarning("ALARM: {Olt} {Label} – stan {Status}", olt.Name, label, b.Status);
                    Queue($"AWARIA KARTY: {olt.Name} {label} – {b.Status}",
                        $"Karta na {Label(olt)} ({olt.Host}) zgłasza awarię.\n\n" +
                        $"Karta:  {label}\nStan:   {b.Status}\nCzas:   {now:yyyy-MM-dd HH:mm}\n\n" +
                        BoardTable(h) + Footer(olt), new[] { id }, "awaria");
                }
            }
            // karta zniknęła z OLT – alarmu nie da się śledzić
            foreach (var key in st.HealthAlarms.Keys.Where(k => !seen.Contains(k)).ToList())
                ClearHealth(olt, st, key, 0, now, "Karta nie jest już widoczna na OLT.");
            lock (st) st.HealthError = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            lock (st) st.HealthError = ex.Message;
            _log.LogWarning("Stan kart {Olt}: odczyt nieudany: {Msg}", olt.Name, ex.Message);
        }
        finally
        {
            lock (st)
            {
                st.LastHealth = now;
                st.HealthRunning = false;
            }
        }
    }

    private void ClearHealth(OltConfig olt, OltAlarmState st, string key, int value, DateTimeOffset now, string text)
    {
        if (!st.HealthAlarms.Remove(key, out var a)) return;
        _store.Update(a.Id, value, a.Max, null, now);
        var slot = key[(key.IndexOf(':') + 1)..];
        var what = key.StartsWith("temp:") ? "TEMPERATURA" : "AWARIA KARTY";
        _log.LogInformation("ALARM: {Olt} {What} karta {Slot} – koniec po {Dur}", olt.Name, what, slot, Duration(now - a.Started));
        if (Cfg.NotifyRecovery)
            Queue($"KONIEC: {what} {olt.Name} karta {slot} (trwało {Duration(now - a.Started)})",
                $"{text}\n\nPoczątek: {a.Started:yyyy-MM-dd HH:mm}\nKoniec:   {now:yyyy-MM-dd HH:mm}\n" + Footer(olt),
                new[] { a.Id }, "koniec");
    }

    private static string BoardTable(OltHealth h)
    {
        var sb = new StringBuilder("Karty OLT:\n");
        sb.Append($"  {"Slot",-6} {"Karta",-12} {"Stan",-24} {"Temp",5} {"CPU",5} {"RAM",5}\n");
        foreach (var b in h.Boards)
            sb.Append($"  {b.Frame + "/" + b.Slot,-6} {Cut(b.Name ?? "-", 12),-12} {Cut(b.Status ?? "-", 24),-24} " +
                      $"{(b.TemperatureC is { } t ? t + "°C" : "-"),5} {(b.CpuPercent is { } c ? c + "%" : "-"),5} " +
                      $"{(b.RamPercent is { } r ? r + "%" : "-"),5}\n");
        return sb.ToString();
    }

    // ------------------------------------------------------------------ zdarzenia

    private void HandleEvents(OltConfig olt, OltAlarmState st, List<AlarmEvent> events, DateTimeOffset now)
    {
        var raised = new List<(ActiveAlarm A, List<AlarmOnt> Onts)>();
        var cleared = new List<(ActiveAlarm A, List<AlarmOnt> Onts, int Still)>();
        foreach (var e in events)
        {
            List<AlarmOnt> onts;
            lock (st) onts = BuildOnts(st, e.Alarm);
            switch (e.Kind)
            {
                case AlarmEventKind.Raised:
                    e.Alarm.Id = _store.Insert(olt.Id, olt.Name, "port", e.Alarm.IfIndex, e.Alarm.Fsp, now,
                        e.Alarm.Total, e.StillDown, e.Alarm.Power, onts);
                    _log.LogWarning("ALARM: {Olt} port {Fsp} – {Down} z {Total} ONT offline", olt.Name, e.Alarm.Fsp,
                        e.StillDown, e.Alarm.Total);
                    raised.Add((e.Alarm, onts));
                    break;
                case AlarmEventKind.Updated:
                    _store.Update(e.Alarm.Id, e.StillDown, e.Alarm.MaxDown, onts);
                    break;
                case AlarmEventKind.Cleared:
                    _store.Update(e.Alarm.Id, e.StillDown, e.Alarm.MaxDown, onts, now);
                    _log.LogInformation("ALARM: {Olt} port {Fsp} – koniec awarii po {Dur}", olt.Name, e.Alarm.Fsp,
                        Duration(now - e.Alarm.Started));
                    cleared.Add((e.Alarm, onts, e.StillDown));
                    break;
            }
        }

        if (raised.Count > 0)
        {
            var down = raised.Sum(r => r.Onts.Count(o => !o.Back));
            var subject = raised.Count == 1
                ? $"AWARIA: {olt.Name} port {raised[0].A.Fsp} – {down} z {raised[0].A.Total} ONT offline"
                : $"AWARIA: {olt.Name} – {raised.Count} {Ports(raised.Count)}, {down} ONT offline";
            var sb = new StringBuilder();
            sb.Append($"Wykryto awarię masową na {olt.Name} ({olt.Host}).\nCzas: {now:yyyy-MM-dd HH:mm}\n");
            foreach (var (a, onts) in raised)
            {
                var off = onts.Where(o => !o.Back).ToList();
                sb.Append($"\n=== Port {a.Fsp}: offline {off.Count} z {a.Total} ONT pracujących przed awarią ===\n");
                sb.Append("Przyczyny: ").Append(string.Join(", ", off.GroupBy(o => o.Cause ?? "nieznana")
                    .OrderByDescending(g => g.Count()).Select(g => $"{g.Key} ×{g.Count()}"))).Append('\n');
                if (a.Power > 0) sb.Append($"(Pominięto {a.Power} ONT z zanikiem zasilania – dying-gasp.)\n");
                sb.Append('\n').Append(OntTable(off));
            }
            sb.Append(Footer(olt));
            Queue(subject, sb.ToString(), raised.Select(r => r.A.Id).ToArray(), "awaria");
        }

        if (cleared.Count > 0 && Cfg.NotifyRecovery)
        {
            var subject = cleared.Count == 1
                ? $"KONIEC AWARII: {olt.Name} port {cleared[0].A.Fsp} (trwała {Duration(now - cleared[0].A.Started)})"
                : $"KONIEC AWARII: {olt.Name} – {cleared.Count} {Ports(cleared.Count)}";
            var sb = new StringBuilder();
            sb.Append($"Awaria masowa na {olt.Name} ({olt.Host}) ustąpiła.\n");
            foreach (var (a, onts, still) in cleared)
            {
                sb.Append($"\n=== Port {a.Fsp} ===\n");
                sb.Append($"Początek: {a.Started:yyyy-MM-dd HH:mm}, koniec: {now:yyyy-MM-dd HH:mm}, " +
                          $"czas trwania: {Duration(now - a.Started)}\n");
                sb.Append($"Wróciło {onts.Count - still} z {onts.Count} ONT, maksymalnie offline naraz: {a.MaxDown}.\n");
                var off = onts.Where(o => !o.Back).ToList();
                if (off.Count > 0) sb.Append("\nNadal offline:\n").Append(OntTable(off));
            }
            sb.Append(Footer(olt));
            Queue(subject, sb.ToString(), cleared.Select(c => c.A.Id).ToArray(), "koniec");
        }
    }

    private static List<AlarmOnt> BuildOnts(OltAlarmState st, ActiveAlarm a)
    {
        var list = new List<AlarmOnt>(a.Affected.Count);
        foreach (var id in a.Affected.OrderBy(i => i))
        {
            st.Onts.TryGetValue((a.IfIndex, id), out var t);
            a.Info.TryGetValue(id, out var old);
            var info = new AlarmOnt(id, t?.Sn ?? old?.Sn, t?.Description ?? old?.Description,
                (t?.Cause is { } c ? LastDownCause(c) : null) ?? old?.Cause,
                Back: t is null || t.Online);
            a.Info[id] = info;
            list.Add(info);
        }
        return list;
    }

    private static string OntTable(IReadOnlyList<AlarmOnt> onts)
    {
        var sb = new StringBuilder();
        sb.Append($"  {"ID",-4} {"SN",-17} {"Przyczyna",-32} Opis\n");
        foreach (var o in onts.Take(200))
            sb.Append($"  {o.OntId,-4} {o.Sn ?? "-",-17} {Cut(o.Cause ?? "nieznana", 32),-32} {o.Description}\n");
        if (onts.Count > 200) sb.Append($"  … i {onts.Count - 200} więcej\n");
        return sb.ToString();
    }

    private string Footer(OltConfig olt)
    {
        var url = Cfg.BaseUrl?.Trim().TrimEnd('/');
        return "\n" + (string.IsNullOrEmpty(url) ? "" : $"Podgląd: {url}/#/olt/{Uri.EscapeDataString(olt.Id)}\nAlarmy:  {url}/#/alarms\n") +
               "--\nGPON Monitor\n";
    }

    private static string Label(OltConfig olt) =>
        olt.Name.StartsWith("OLT", StringComparison.OrdinalIgnoreCase) ? olt.Name : "OLT " + olt.Name;

    private static string Cut(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

    private static string Ports(int n) => n % 10 is >= 2 and <= 4 && n % 100 is < 12 or > 14 ? "porty" : "portów";

    public static string Duration(TimeSpan t)
    {
        if (t.TotalMinutes < 1) return "< 1 min";
        if (t.TotalHours < 1) return $"{(int)t.TotalMinutes} min";
        if (t.TotalDays < 1) return $"{(int)t.TotalHours} h {t.Minutes} min";
        return $"{(int)t.TotalDays} d {t.Hours} h";
    }

    // ------------------------------------------------------------------ e-mail

    private void Queue(string subject, string body, long[] ids, string label) =>
        _mail.Writer.TryWrite(new MailJob(subject, body, ids, label));

    private async Task MailWorker(CancellationToken stop)
    {
        await foreach (var job in _mail.Reader.ReadAllAsync(stop))
        {
            if (!_mailer.Smtp.IsConfigured)
            {
                _store.SetMail(job.AlarmIds, $"{job.Label}: SMTP nieskonfigurowany");
                _log.LogWarning("Alarm bez e-maila – SMTP nieskonfigurowany: {Subject}", job.Subject);
                continue;
            }
            string? error = null;
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    await _mailer.SendAsync(job.Subject, job.Body, stop);
                    error = null;
                    break;
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    error = ex.Message;
                    _log.LogWarning("Wysyłka e-maila nieudana (próba {N}/3): {Msg}", attempt, ex.Message);
                    if (attempt < 3)
                        try { await Task.Delay(TimeSpan.FromSeconds(60), stop); } catch (OperationCanceledException) { return; }
                }
            }
            var status = error is null ? $"{job.Label}: wysłano {DateTimeOffset.Now:HH:mm}" : $"{job.Label}: błąd e-maila – {error}";
            _store.SetMail(job.AlarmIds, status);
            if (error is null) _log.LogInformation("Wysłano e-mail: {Subject}", job.Subject);
        }
    }

    // ------------------------------------------------------------------ podgląd

    public IReadOnlyList<OltMonitorView> Status()
    {
        var cfg = _cfg.CurrentValue;
        return cfg.Olts.Select(o =>
        {
            if (!_states.TryGetValue(o.Id, out var st))
                return new OltMonitorView(o.Id, o.Name, cfg.Alarms.Enabled && o.AlarmsEnabled, null, null, null, 0, 0, 0, 0, 0);
            lock (st)
                return new OltMonitorView(o.Id, o.Name, cfg.Alarms.Enabled && o.AlarmsEnabled,
                    FormatTime(st.LastCheck), FormatTime(st.LastOk), st.LastError, st.Failures,
                    st.Onts.Count, st.Onts.Values.Count(t => t.Online), st.LastCheckMs,
                    st.PortAlarms.Count + st.HealthAlarms.Count + (st.OltAlarmId is null ? 0 : 1));
        }).ToList();
    }
}
