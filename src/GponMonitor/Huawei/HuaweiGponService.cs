using GponMonitor.Config;
using GponMonitor.Snmp;
using Lextm.SharpSnmpLib;
using Microsoft.Extensions.Options;
using static GponMonitor.Huawei.HuaweiParsers;

namespace GponMonitor.Huawei;

public sealed class OltNotFoundException : Exception
{
    public OltNotFoundException(string id) : base($"Nie znaleziono OLT o identyfikatorze '{id}'") { }
}

public sealed class ActionRefusedException : Exception
{
    public ActionRefusedException(string message) : base(message) { }
}

/// <summary>Odczyt i akcje na OLT Huawei MA5800 / MA5600T przez SNMP v2c.</summary>
public sealed partial class HuaweiGponService
{
    private readonly ISnmpClient _snmp;
    private readonly SharedCache _cache;
    private readonly ConfigStore _cfg;
    private readonly ILogger<HuaweiGponService> _log;
    private readonly SnmpDiagnostics _diag;
    private readonly RxPowerStore _rx;

    public HuaweiGponService(ISnmpClient snmp, SharedCache cache, ConfigStore cfg,
        ILogger<HuaweiGponService> log, SnmpDiagnostics diag, RxPowerStore rx)
    {
        _rx = rx;
        _diag = diag;
        _snmp = snmp;
        _cache = cache;
        _cfg = cfg;
        _log = log;
    }

    private MonitoringConfig Mon => _cfg.CurrentValue.Monitoring;

    public IReadOnlyList<OltSummary> ListOlts() => _cfg.CurrentValue.Olts
        .Select(o => new OltSummary(o.Id, o.Name, o.Model, o.Host, o.Description, !string.IsNullOrWhiteSpace(o.WriteCommunity)))
        .ToList();

    public OltConfig GetOlt(string id) =>
        _cfg.CurrentValue.Olts.FirstOrDefault(o => string.Equals(o.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? throw new OltNotFoundException(id);

    // ---------------------------------------------------------------- porty PON

    public async Task<IReadOnlyList<PonPort>> GetPonPortsAsync(OltConfig olt, CancellationToken ct)
    {
        return await _cache.GetAsync($"ports:{olt.Id}", TimeSpan.FromMinutes(10), async () =>
        {
            // Lista portów GPON z tabeli hwGponDeviceOltControl (tylko porty PON), a ich nazwy przez GET ifDescr.
            // Pełny walk ifTable na MA5800 bywa bardzo długi (tysiące interfejsów).
            var status = await _snmp.WalkAsync(olt, HuaweiOids.OltPortStatus, CancellationToken.None);
            var statusMap = new Dictionary<long, int?>();
            foreach (var v in status)
            {
                var ix = IndexOf(v.Id, HuaweiOids.OltPortStatus);
                if (ix.Length >= 1) statusMap[(long)ix[0]] = ToInt(v.Data);
            }
            var names = new Dictionary<long, string?>();
            if (statusMap.Count > 0)
            {
                var keys = statusMap.Keys.ToList();
                try
                {
                    var d = await _snmp.GetAsync(olt, keys.Select(k => $"{HuaweiOids.IfDescr}.{k}"), CancellationToken.None);
                    for (var i = 0; i < keys.Count && i < d.Count; i++) names[keys[i]] = ToText(d[i].Data);
                }
                catch (SnmpQueryException ex)
                {
                    _log.LogWarning("ifDescr portów GPON na {Olt}: {Msg}", olt.Name, ex.Message);
                }
            }
            var ports = new List<PonPort>();
            foreach (var (idx, st) in statusMap)
            {
                var text = names.GetValueOrDefault(idx);
                var fsp = ParseGponIfDescr(text) ?? DecodeGponIfIndex(idx);
                if (fsp is null) continue;
                ports.Add(new PonPort(idx, fsp.Value.Frame, fsp.Value.Slot, fsp.Value.Port,
                    text ?? $"GPON {fsp.Value.Frame}/{fsp.Value.Slot}/{fsp.Value.Port}",
                    st switch { 1 => true, 2 => false, _ => null }));
            }
            return (IReadOnlyList<PonPort>)ports.OrderBy(p => p.Frame).ThenBy(p => p.Slot).ThenBy(p => p.Port).ToList();
        });
    }

    private async Task<Dictionary<long, PonPort>> PortMapAsync(OltConfig olt, CancellationToken ct) =>
        (await GetPonPortsAsync(olt, ct)).ToDictionary(p => p.IfIndex);

    private static string FspOf(Dictionary<long, PonPort> ports, long ifIndex) =>
        ports.TryGetValue(ifIndex, out var p) ? p.Fsp
        : DecodeGponIfIndex(ifIndex) is { } d ? $"{d.Frame}/{d.Slot}/{d.Port}" : ifIndex.ToString();

    private async Task<IReadOnlyList<Variable>> SafeWalk(OltConfig olt, string oid, CancellationToken ct)
    {
        try { return await _snmp.WalkAsync(olt, oid, ct); }
        catch (SnmpQueryException ex)
        {
            _log.LogWarning("Walk {Oid} na {Olt} nieudany: {Msg}", oid, olt.Name, ex.Message);
            return Array.Empty<Variable>();
        }
    }

    private static Dictionary<(long, int), ISnmpData> ByOnt(IEnumerable<Variable> vars, string column)
    {
        var map = new Dictionary<(long, int), ISnmpData>();
        foreach (var v in vars)
        {
            var idx = IndexOf(v.Id, column);
            if (idx.Length >= 2) map[(idx[0], (int)idx[1])] = v.Data;
        }
        return map;
    }

    // ---------------------------------------------------------------- status OLT

    public async Task<OltStatus> GetOltStatusAsync(OltConfig olt, CancellationToken ct)
    {
        try
        {
            var sys = await _snmp.GetAsync(olt, new[] { HuaweiOids.SysName, HuaweiOids.SysDescr, HuaweiOids.SysUpTime }, ct);
            string? uptime = null;
            if (sys[2].Data is TimeTicks tt) uptime = FormatUptime(tt.ToTimeSpan());
            var ports = await GetPonPortsAsync(olt, ct);
            var counts = await GetOntCountsAsync(olt);
            var descr = ToText(sys[1].Data);
            if (descr is { Length: > 120 }) descr = descr[..120] + "…";
            return new OltStatus(olt.Id, olt.Name, olt.Model, ToText(sys[0].Data), descr, uptime,
                ports.Count, ports.Count(p => p.Up == true), counts.Total, counts.Online, counts.Offline, null);
        }
        catch (SnmpQueryException ex)
        {
            return new OltStatus(olt.Id, olt.Name, olt.Model, null, null, null, 0, 0, 0, 0, 0, ex.Message);
        }
    }

    private sealed record OntCounts(int Total, int Online, int Offline);

    /// <summary>Liczniki ONT dla strony głównej: jeden walk stanu zamiast całej listy.</summary>
    private Task<OntCounts> GetOntCountsAsync(OltConfig olt) =>
        _cache.GetAsync($"counts:{olt.Id}", TimeSpan.FromSeconds(Math.Max(5, Mon.OntListCacheSeconds)), async () =>
        {
            var run = await _snmp.WalkAsync(olt, HuaweiOids.OntRunStatus, CancellationToken.None);
            var on = run.Count(v => ToInt(v.Data) == 1);
            return new OntCounts(run.Count, on, run.Count - on);
        });

    // ---------------------------------------------------------------- stan OLT (karty, temperatura)

    public Task<OltHealth> GetOltHealthAsync(OltConfig olt, bool refresh, CancellationToken ct) =>
        _cache.GetAsync($"health:{olt.Id}", TimeSpan.FromSeconds(60),
            () => LoadOltHealthAsync(olt, CancellationToken.None), force: refresh, minAge: TimeSpan.FromSeconds(15));

    private async Task<OltHealth> LoadOltHealthAsync(OltConfig olt, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var descT = SafeWalk(olt, HuaweiOids.BoardDesc, ct);
        var tempT = SafeWalk(olt, HuaweiOids.BoardTemperature, ct);
        var cpuT = SafeWalk(olt, HuaweiOids.BoardCpu, ct);
        var ramT = SafeWalk(olt, HuaweiOids.BoardRam, ct);
        var stT = SafeWalk(olt, HuaweiOids.SlotOperStatus, ct);
        var sfpTempT = SafeWalk(olt, HuaweiOids.OltSfpTemperature, ct);
        var sfpVoltT = SafeWalk(olt, HuaweiOids.OltSfpVoltage, ct);
        var sfpTxT = SafeWalk(olt, HuaweiOids.OltSfpTxPower, ct);
        await Task.WhenAll(descT, tempT, cpuT, ramT, stT, sfpTempT, sfpVoltT, sfpTxT);

        // karty: indeks rama.slot
        Dictionary<(int, int), ISnmpData> BySlot(IReadOnlyList<Variable> vars, string col)
        {
            var m = new Dictionary<(int, int), ISnmpData>();
            foreach (var v in vars)
            {
                var idx = IndexOf(v.Id, col);
                if (idx.Length >= 2) m[((int)idx[0], (int)idx[1])] = v.Data;
            }
            return m;
        }
        var desc = BySlot(descT.Result, HuaweiOids.BoardDesc);
        var temp = BySlot(tempT.Result, HuaweiOids.BoardTemperature);
        var cpu = BySlot(cpuT.Result, HuaweiOids.BoardCpu);
        var ram = BySlot(ramT.Result, HuaweiOids.BoardRam);
        var st = BySlot(stT.Result, HuaweiOids.SlotOperStatus);
        var boards = desc.Keys.Union(temp.Keys).Union(st.Keys).OrderBy(k => k.Item1).ThenBy(k => k.Item2)
            .Select(k =>
            {
                var status = ToValidInt(st.GetValueOrDefault(k));
                var name = ToText(desc.GetValueOrDefault(k));
                return new BoardHealth(k.Item1, k.Item2, string.IsNullOrWhiteSpace(name) ? null : name.Trim(),
                    SlotStatus(status), SlotFaulty(status), ParseTemperature(temp.GetValueOrDefault(k)),
                    ParsePercent(cpu.GetValueOrDefault(k)), ParsePercent(ram.GetValueOrDefault(k)));
            })
            // puste sloty (bez nazwy, bez odczytów) nie są potrzebne
            .Where(b => b.Name is not null || b.TemperatureC is not null || b.Status is not null and not "offline")
            .ToList();

        // moduły optyczne PON: indeks ifIndex portu
        var ports = await PortMapAsync(olt, ct);
        Dictionary<long, ISnmpData> ByPort(IReadOnlyList<Variable> vars, string col)
        {
            var m = new Dictionary<long, ISnmpData>();
            foreach (var v in vars)
            {
                var idx = IndexOf(v.Id, col);
                if (idx.Length >= 1) m[idx[0]] = v.Data;
            }
            return m;
        }
        var sTemp = ByPort(sfpTempT.Result, HuaweiOids.OltSfpTemperature);
        var sVolt = ByPort(sfpVoltT.Result, HuaweiOids.OltSfpVoltage);
        var sTx = ByPort(sfpTxT.Result, HuaweiOids.OltSfpTxPower);
        var optics = sTemp.Keys.Union(sTx.Keys).Where(ports.ContainsKey)
            .Select(i =>
            {
                var v = ToValidInt(sVolt.GetValueOrDefault(i));
                return new PonOptics(i, FspOf(ports, i), ParseTemperature(sTemp.GetValueOrDefault(i)),
                    v is > 0 and < 1000 ? v / 100.0 : null, ParseOntPower(sTx.GetValueOrDefault(i)));
            })
            .Where(o => o.TemperatureC is not null || o.TxDbm is not null)
            .OrderBy(o => ports[o.IfIndex].Frame).ThenBy(o => ports[o.IfIndex].Slot).ThenBy(o => ports[o.IfIndex].Port)
            .ToList();

        _diag.RecordTotal(olt.Id, "stan OLT", boards.Count + optics.Count, sw.ElapsedMilliseconds);
        var a = _cfg.CurrentValue.Alarms;
        string? note = boards.Count == 0 && optics.Count == 0
            ? "OLT nie zwrócił danych o kartach ani modułach optycznych (sprawdź widok SNMP / MIB view dla community)." : null;
        return new OltHealth(FormatTime(DateTimeOffset.Now)!, boards, optics,
            boards.Max(b => b.TemperatureC), optics.Max(o => o.TemperatureC), a.TempWarnC, a.TempAlarmC, note);
    }

    // ---------------------------------------------------------------- lista ONT

    public async Task<IReadOnlyList<OntListItem>> GetOntListAsync(OltConfig olt, bool refresh, CancellationToken ct)
    {
        // Zapytanie do OLT jest wspólne dla wszystkich użytkowników i nie jest przerywane, gdy jeden z nich zamknie stronę.
        return await _cache.GetAsync($"onts:{olt.Id}", TimeSpan.FromSeconds(Math.Max(5, Mon.OntListCacheSeconds)),
            () => LoadOntListAsync(olt, CancellationToken.None),
            force: refresh, minAge: TimeSpan.FromSeconds(Math.Max(0, Mon.MinListRefreshSeconds)));
    }

    private async Task<IReadOnlyList<OntListItem>> LoadOntListAsync(OltConfig olt, CancellationToken ct)
    {
        var total = System.Diagnostics.Stopwatch.StartNew();
        var ports = await PortMapAsync(olt, ct);
        // Kolumny czytane równolegle – i tak ogranicza je MaxConcurrentRequests danego OLT.
        var snT = _snmp.WalkAsync(olt, HuaweiOids.OntSn, ct);
        var descT = SafeWalk(olt, HuaweiOids.OntDescription, ct);
        var runT = SafeWalk(olt, HuaweiOids.OntRunStatus, ct);
        var causeT = SafeWalk(olt, HuaweiOids.OntLastDownCause, ct);
        var downT = SafeWalk(olt, HuaweiOids.OntLastDownTime, ct);
        // Moc Rx nie jest czytana tutaj – robi to RxPowerStore w tle (na MA5800 trwa minuty).
        try { await Task.WhenAll(snT, descT, runT, causeT, downT); }
        catch (Exception ex)
        {
            _diag.RecordTotal(olt.Id, "lista ONT", 0, total.ElapsedMilliseconds, ex.Message);
            throw;
        }
        var sn = snT.Result;
        var desc = ByOnt(descT.Result, HuaweiOids.OntDescription);
        var run = ByOnt(runT.Result, HuaweiOids.OntRunStatus);
        var cause = ByOnt(causeT.Result, HuaweiOids.OntLastDownCause);
        var down = ByOnt(downT.Result, HuaweiOids.OntLastDownTime);
        _diag.RecordTotal(olt.Id, "lista ONT", sn.Count, total.ElapsedMilliseconds);

        var list = new List<OntListItem>(sn.Count);
        foreach (var v in sn)
        {
            var idx = IndexOf(v.Id, HuaweiOids.OntSn);
            if (idx.Length < 2) continue;
            var k = (ifIndex: (long)idx[0], ontId: (int)idx[1]);
            var status = RunStatus(ToInt(run.GetValueOrDefault(k)));
            double? power = null;
            list.Add(new OntListItem(k.ifIndex, FspOf(ports, k.ifIndex), k.ontId,
                ParseSerial(v.Data).Display, ToText(desc.GetValueOrDefault(k)), status,
                LastDownCause(ToInt(cause.GetValueOrDefault(k))),
                FormatTime(ParseDateAndTime(down.GetValueOrDefault(k))),
                power, RxLevel(power, Mon.RxLowDbm, Mon.RxHighDbm)));
        }
        return list
            .OrderBy(o => ports.TryGetValue(o.IfIndex, out var p) ? (p.Frame, p.Slot, p.Port) : (int.MaxValue, 0, 0))
            .ThenBy(o => o.OntId).ToList();
    }

    /// <summary>Lista ONT z dołączoną mocą Rx z odczytu w tle.</summary>
    public async Task<OntListView> GetOntListViewAsync(OltConfig olt, bool refresh, CancellationToken ct)
    {
        var items = await GetOntListAsync(olt, refresh, ct);
        if (!Mon.RxPowerInList) return new OntListView(items, false, null, false, null);
        var rx = _rx.Get(olt);
        var merged = items.Select(o =>
        {
            var p = o.Status == "online" ? rx.Values.GetValueOrDefault((o.IfIndex, o.OntId)) : null;
            return o with { RxPower = p, RxLevel = RxLevel(p, Mon.RxLowDbm, Mon.RxHighDbm) };
        }).ToList();
        return new OntListView(merged, true, FormatTime(rx.At), rx.Loading, rx.Error);
    }

    /// <summary>Sama moc Rx (do uzupełnienia kolumny bez ponownego czytania listy).</summary>
    public RxView GetRxView(OltConfig olt)
    {
        var rx = _rx.Get(olt);
        return new RxView(FormatTime(rx.At), rx.Loading, rx.Error,
            rx.Values.Where(kv => kv.Value is not null)
                .Select(kv => new RxValue(kv.Key.IfIndex, kv.Key.OntId, kv.Value!.Value,
                    RxLevel(kv.Value, Mon.RxLowDbm, Mon.RxHighDbm)!)).ToList());
    }

    // ---------------------------------------------------------------- karta ONT

    public Task<OntDetails> GetOntDetailsAsync(OltConfig olt, long ifIndex, int ontId, CancellationToken ct) =>
        _cache.GetAsync($"ont:{olt.Id}:{ifIndex}:{ontId}", TimeSpan.FromSeconds(Math.Max(0, Mon.OntDetailsCacheSeconds)),
            () => LoadOntDetailsAsync(olt, ifIndex, ontId, CancellationToken.None));

    private async Task<OntDetails> LoadOntDetailsAsync(OltConfig olt, long ifIndex, int ontId, CancellationToken ct)
    {
        var s = $".{ifIndex}.{ontId}";
        string[] oids =
        {
            HuaweiOids.OntSn + s, HuaweiOids.OntDescription + s, HuaweiOids.OntLineProfile + s,
            HuaweiOids.OntServiceProfile + s, HuaweiOids.OntVendorId + s, HuaweiOids.OntEquipmentId + s,
            HuaweiOids.OntMainSoftVer + s, HuaweiOids.OntRunStatus + s, HuaweiOids.OntConfigStatus + s,
            HuaweiOids.OntMatchStatus + s, HuaweiOids.OntRanging + s, HuaweiOids.OntMacCount + s,
            HuaweiOids.OntLastUpTime + s, HuaweiOids.OntLastDownTime + s, HuaweiOids.OntLastDownCause + s,
            HuaweiOids.OntLastDyingGasp + s, HuaweiOids.OntTemperature + s, HuaweiOids.OntBiasCurrent + s,
            HuaweiOids.OntTxPower + s, HuaweiOids.OntRxPower + s, HuaweiOids.OntVoltage + s,
            HuaweiOids.OltRxOntPower + s,
        };
        var r = await _snmp.GetAsync(olt, oids, ct);
        ISnmpData D(int i) => r[i].Data;

        if (IsMissing(D(0)))
            throw new ActionRefusedException($"ONT {ontId} nie istnieje na tym porcie.");

        var (snDisplay, snHex) = ParseSerial(D(0));
        var runStatus = RunStatus(ToInt(D(7)));
        var online = runStatus == "online";
        var lastUp = ParseDateAndTime(D(12));
        var lastDown = ParseDateAndTime(D(13));
        string? uptime = online && lastUp is { } up ? FormatUptime(DateTimeOffset.Now - up) : null;

        var rx = online ? ParseOntPower(D(19)) : null;
        var oltRx = online ? ParseOltRxPower(D(21)) : null;
        var voltage = online ? ToValidInt(D(20)) : null;

        var eth = online ? await ReadEthPortsAsync(olt, s, ct) : Array.Empty<OntEthPort>();
        var ports = await PortMapAsync(olt, ct);

        return new OntDetails(olt.Id, olt.Name, ifIndex, FspOf(ports, ifIndex), ontId,
            snDisplay, snHex, ToText(D(1)), ToText(D(4)), ToText(D(5)), ToText(D(6)),
            runStatus, ConfigStatus(ToInt(D(8))), MatchStatus(ToInt(D(9))),
            FormatTime(lastUp), FormatTime(lastDown), LastDownCause(ToInt(D(14))),
            FormatTime(ParseDateAndTime(D(15))), uptime,
            online ? ToValidInt(D(10)) : null, online ? ToValidInt(D(11)) : null,
            rx, online ? ParseOntPower(D(18)) : null, oltRx,
            RxLevel(rx, Mon.RxLowDbm, Mon.RxHighDbm), RxLevel(oltRx, Mon.OltRxLowDbm, 0),
            online ? ToValidInt(D(16)) : null, voltage is null ? null : Math.Round(voltage.Value / 1000.0, 2),
            online ? ToValidInt(D(17)) : null,
            ToText(D(2)), ToText(D(3)), eth, DateTimeOffset.Now);
    }

    private async Task<IReadOnlyList<OntEthPort>> ReadEthPortsAsync(OltConfig olt, string suffix, CancellationToken ct)
    {
        async Task<Dictionary<int, int?>> Col(string col)
        {
            var vars = await SafeWalk(olt, col + suffix, ct);
            return vars.ToDictionary(v => (int)v.Id.ToNumerical().Last(), v => ToInt(v.Data));
        }
        var link = await Col(HuaweiOids.EthLinkState);
        var speed = await Col(HuaweiOids.EthSpeed);
        var duplex = await Col(HuaweiOids.EthDuplex);
        var admin = await Col(HuaweiOids.EthOperateStatus);
        var vlan = await Col(HuaweiOids.EthDefaultVlan);
        var type = await Col(HuaweiOids.EthActualType);
        return link.Keys.Union(speed.Keys).OrderBy(k => k).Select(p => new OntEthPort(p,
            EthLink(link.GetValueOrDefault(p)), EthSpeed(speed.GetValueOrDefault(p)),
            EthDuplex(duplex.GetValueOrDefault(p)), EthAdmin(admin.GetValueOrDefault(p)),
            vlan.GetValueOrDefault(p) is { } vl && !IsInvalidInt(vl) ? vl : null,
            EthType(type.GetValueOrDefault(p)))).ToList();
    }

    // ---------------------------------------------------------------- autofind

    /// <summary>ONT wykryte przez autofind (jeszcze niedodane). ifIndex = null → wszystkie porty.</summary>
    public async Task<AutofindResult> GetAutofindAsync(OltConfig olt, long? ifIndex, CancellationToken ct)
    {
        var ports = await PortMapAsync(olt, ct);
        var suffix = ifIndex is { } i ? $".{i}" : "";
        var snT = _snmp.WalkAsync(olt, HuaweiOids.AutoFindSn + suffix, ct);
        var pwdT = SafeWalk(olt, HuaweiOids.AutoFindPassword + suffix, ct);
        var verT = SafeWalk(olt, HuaweiOids.AutoFindVersion + suffix, ct);
        var softT = SafeWalk(olt, HuaweiOids.AutoFindSoftVer + suffix, ct);
        var eqT = SafeWalk(olt, HuaweiOids.AutoFindEquipmentId + suffix, ct);
        var timeT = SafeWalk(olt, HuaweiOids.AutoFindTime + suffix, ct);
        var enT = SafeWalk(olt, HuaweiOids.OltPortAutofindEnable + suffix, ct);
        await Task.WhenAll(snT, pwdT, verT, softT, eqT, timeT, enT);
        var pwd = ByOnt(pwdT.Result, HuaweiOids.AutoFindPassword);
        var ver = ByOnt(verT.Result, HuaweiOids.AutoFindVersion);
        var soft = ByOnt(softT.Result, HuaweiOids.AutoFindSoftVer);
        var eq = ByOnt(eqT.Result, HuaweiOids.AutoFindEquipmentId);
        var time = ByOnt(timeT.Result, HuaweiOids.AutoFindTime);
        var items = new List<AutofindOnt>();
        foreach (var v in snT.Result)
        {
            var idx = IndexOf(v.Id, HuaweiOids.AutoFindSn);
            if (idx.Length < 2) continue;
            var k = ((long)idx[0], (int)idx[1]);
            var (sn, snHex) = ParseSerial(v.Data);
            var found = ParseDateAndTime(time.GetValueOrDefault(k));
            items.Add(new AutofindOnt(k.Item1, FspOf(ports, k.Item1), k.Item2, sn, snHex,
                ToText(pwd.GetValueOrDefault(k)), ToText(eq.GetValueOrDefault(k)), ToText(ver.GetValueOrDefault(k)),
                ToText(soft.GetValueOrDefault(k)), FormatTime(found),
                found is { } f ? HuaweiParsers.FormatUptime(DateTimeOffset.Now - f) : null));
        }
        var disabled = enT.Result
            .Where(v => ToInt(v.Data) == 2)
            .Select(v => FspOf(ports, (long)IndexOf(v.Id, HuaweiOids.OltPortAutofindEnable)[0]))
            .ToList();
        return new AutofindResult(items.OrderBy(i => i.Fsp).ThenBy(i => i.Index).ToList(), disabled);
    }

    // ---------------------------------------------------------------- akcje

    private async Task<string?> ReadSnAsync(OltConfig olt, long ifIndex, int ontId, CancellationToken ct)
    {
        var r = await _snmp.GetAsync(olt, new[] { $"{HuaweiOids.OntSn}.{ifIndex}.{ontId}" }, ct);
        return IsMissing(r[0].Data) ? null : ParseSerial(r[0].Data).Display;
    }

    /// <summary>Reset (reboot) ONT. Przed wysłaniem sprawdza, czy pod indeksem jest ONT o oczekiwanym SN.</summary>
    public async Task ResetOntAsync(OltConfig olt, long ifIndex, int ontId, string expectedSn, CancellationToken ct)
    {
        var sn = await ReadSnAsync(olt, ifIndex, ontId, ct);
        if (sn is null) throw new ActionRefusedException("ONT nie istnieje.");
        if (!string.Equals(sn, expectedSn, StringComparison.OrdinalIgnoreCase))
            throw new ActionRefusedException($"SN ONT ({sn}) nie zgadza się z oczekiwanym ({expectedSn}). Odśwież kartę.");
        await _snmp.SetAsync(olt, new[]
        {
            new Variable(new ObjectIdentifier($"{HuaweiOids.OntReset}.{ifIndex}.{ontId}"), new Integer32(1)),
        }, ct);
        _cache.Remove($"ont:{olt.Id}:{ifIndex}:{ontId}");
    }

    /// <summary>ONT offline dłużej niż <paramref name="days"/> dni albo nigdy nie zarejestrowany.</summary>
    public Task<IReadOnlyList<UnusedOnt>> GetUnusedOntsAsync(OltConfig olt, int days, bool refresh, CancellationToken ct) =>
        _cache.GetAsync($"unused:{olt.Id}:{days}", TimeSpan.FromSeconds(Math.Max(0, Mon.UnusedCacheSeconds)),
            () => LoadUnusedOntsAsync(olt, days, CancellationToken.None),
            force: refresh, minAge: TimeSpan.FromSeconds(Math.Max(0, Mon.MinListRefreshSeconds)));

    private async Task<IReadOnlyList<UnusedOnt>> LoadUnusedOntsAsync(OltConfig olt, int days, CancellationToken ct)
    {
        var ports = await PortMapAsync(olt, ct);
        var snT = _snmp.WalkAsync(olt, HuaweiOids.OntSn, ct);
        var descT = SafeWalk(olt, HuaweiOids.OntDescription, ct);
        var runT = _snmp.WalkAsync(olt, HuaweiOids.OntRunStatus, ct);
        var upT = SafeWalk(olt, HuaweiOids.OntLastUpTime, ct);
        var downT = SafeWalk(olt, HuaweiOids.OntLastDownTime, ct);
        var causeT = SafeWalk(olt, HuaweiOids.OntLastDownCause, ct);
        await Task.WhenAll(snT, descT, runT, upT, downT, causeT);
        var sn = snT.Result;
        var desc = ByOnt(descT.Result, HuaweiOids.OntDescription);
        var run = ByOnt(runT.Result, HuaweiOids.OntRunStatus);
        var up = ByOnt(upT.Result, HuaweiOids.OntLastUpTime);
        var down = ByOnt(downT.Result, HuaweiOids.OntLastDownTime);
        var cause = ByOnt(causeT.Result, HuaweiOids.OntLastDownCause);
        var now = DateTimeOffset.Now;
        var result = new List<UnusedOnt>();
        foreach (var v in sn)
        {
            var idx = IndexOf(v.Id, HuaweiOids.OntSn);
            if (idx.Length < 2) continue;
            var k = ((long)idx[0], (int)idx[1]);
            if (ToInt(run.GetValueOrDefault(k)) != 2) continue; // tylko offline
            var lastDown = ParseDateAndTime(down.GetValueOrDefault(k));
            var lastUp = ParseDateAndTime(up.GetValueOrDefault(k));
            var never = lastUp is null && lastDown is null;
            int? daysOff = lastDown is { } d ? (int)Math.Floor((now - d).TotalDays) : null;
            if (!never && (daysOff is null || daysOff < days)) continue;
            result.Add(new UnusedOnt(k.Item1, FspOf(ports, k.Item1), k.Item2, ParseSerial(v.Data).Display,
                ToText(desc.GetValueOrDefault(k)), FormatTime(lastDown), daysOff,
                LastDownCause(ToInt(cause.GetValueOrDefault(k))), never));
        }
        return result.OrderByDescending(u => u.NeverOnline).ThenByDescending(u => u.DaysOffline).ToList();
    }

    /// <summary>Service-porty przypisane do ONT (F/S/P + ONT ID).</summary>
    /// <summary>Service-porty do wyświetlenia (z cache). Kasowanie zawsze czyta je od nowa.</summary>
    public Task<Dictionary<(int, int, int, int), List<ServicePortInfo>>> GetServicePortsAsync(OltConfig olt, bool refresh, CancellationToken ct) =>
        _cache.GetAsync($"srv:{olt.Id}", TimeSpan.FromSeconds(Math.Max(0, Mon.UnusedCacheSeconds)),
            () => LoadServicePortsAsync(olt, CancellationToken.None),
            force: refresh, minAge: TimeSpan.FromSeconds(Math.Max(0, Mon.MinListRefreshSeconds)));

    private async Task<Dictionary<(int, int, int, int), List<ServicePortInfo>>> LoadServicePortsAsync(OltConfig olt, CancellationToken ct)
    {
        Dictionary<long, int?> Col(IEnumerable<Variable> vars, string col) =>
            vars.ToDictionary(v => (long)IndexOf(v.Id, col)[0], v => ToInt(v.Data));
        var frame = Col(await _snmp.WalkAsync(olt, HuaweiOids.SrvFlowFrame, ct), HuaweiOids.SrvFlowFrame);
        var slot = Col(await _snmp.WalkAsync(olt, HuaweiOids.SrvFlowSlot, ct), HuaweiOids.SrvFlowSlot);
        var port = Col(await _snmp.WalkAsync(olt, HuaweiOids.SrvFlowPort, ct), HuaweiOids.SrvFlowPort);
        var ont = Col(await _snmp.WalkAsync(olt, HuaweiOids.SrvFlowOntId, ct), HuaweiOids.SrvFlowOntId);
        var gem = Col(await SafeWalk(olt, HuaweiOids.SrvFlowGemPort, ct), HuaweiOids.SrvFlowGemPort);
        var vlan = Col(await SafeWalk(olt, HuaweiOids.SrvFlowVlan, ct), HuaweiOids.SrvFlowVlan);
        var map = new Dictionary<(int, int, int, int), List<ServicePortInfo>>();
        foreach (var (idx, f) in frame)
        {
            if (f is null || !slot.TryGetValue(idx, out var s) || s is null || !port.TryGetValue(idx, out var p) || p is null
                || !ont.TryGetValue(idx, out var o) || o is null || IsInvalidInt(o.Value)) continue;
            var key = (f.Value, s.Value, p.Value, o.Value);
            if (!map.TryGetValue(key, out var l)) map[key] = l = new List<ServicePortInfo>();
            l.Add(new ServicePortInfo(idx, gem.GetValueOrDefault(idx), vlan.GetValueOrDefault(idx)));
        }
        return map;
    }

    /// <summary>
    /// Kasuje ONT: najpierw jego service-porty, potem wiersz ONT (RowStatus destroy).
    /// Przed każdym ONT ponownie sprawdza SN i to, że ONT jest offline.
    /// </summary>
    public async Task<IReadOnlyList<DeleteResult>> DeleteOntsAsync(OltConfig olt,
        IReadOnlyList<(long IfIndex, int OntId, string Sn)> targets, CancellationToken ct, bool allowOnline = false)
    {
        var ports = await PortMapAsync(olt, ct);
        var srv = await LoadServicePortsAsync(olt, ct);   // zawsze świeże indeksy service-portów
        var results = new List<DeleteResult>();
        foreach (var t in targets)
        {
            var fsp = FspOf(ports, t.IfIndex);
            var removed = 0;
            try
            {
                var s = $".{t.IfIndex}.{t.OntId}";
                var r = await _snmp.GetAsync(olt, new[] { HuaweiOids.OntSn + s, HuaweiOids.OntRunStatus + s }, ct);
                if (IsMissing(r[0].Data)) throw new ActionRefusedException("ONT już nie istnieje");
                var sn = ParseSerial(r[0].Data).Display;
                if (!string.Equals(sn, t.Sn, StringComparison.OrdinalIgnoreCase))
                    throw new ActionRefusedException($"SN się zmienił ({sn}) – pominięto");
                if (!allowOnline && ToInt(r[1].Data) == 1) throw new ActionRefusedException("ONT jest online – pominięto");
                if (!ports.TryGetValue(t.IfIndex, out var pp))
                    throw new ActionRefusedException("Nieznany port GPON – pominięto");

                if (srv.TryGetValue((pp.Frame, pp.Slot, pp.Port, t.OntId), out var sps))
                {
                    foreach (var sp in sps)
                    {
                        await _snmp.SetAsync(olt, new[]
                        {
                            new Variable(new ObjectIdentifier($"{HuaweiOids.SrvFlowRowStatus}.{sp.Index}"), new Integer32(6)),
                        }, ct);
                        removed++;
                    }
                }
                await _snmp.SetAsync(olt, new[]
                {
                    new Variable(new ObjectIdentifier(HuaweiOids.OntEntryStatus + s), new Integer32(6)),
                }, ct);
                results.Add(new DeleteResult(fsp, t.OntId, t.Sn, true, removed, null));
            }
            catch (Exception ex) when (ex is SnmpQueryException or ActionRefusedException)
            {
                results.Add(new DeleteResult(fsp, t.OntId, t.Sn, false, removed, ex.Message));
            }
        }
        _cache.Remove($"onts:{olt.Id}");
        _cache.Remove($"srv:{olt.Id}");
        _cache.Remove($"counts:{olt.Id}");
        _cache.RemovePrefix($"unused:{olt.Id}:");
        foreach (var t in targets) _cache.Remove($"ont:{olt.Id}:{t.IfIndex}:{t.OntId}");
        return results;
    }
}
