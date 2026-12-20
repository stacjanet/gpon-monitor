using System.Text;
using System.Text.RegularExpressions;
using GponMonitor.Config;
using GponMonitor.Snmp;
using Lextm.SharpSnmpLib;
using static GponMonitor.Huawei.HuaweiParsers;

namespace GponMonitor.Huawei;

// ---------------------------------------------------------------- modele rejestracji

/// <summary>Para profili line/srv używana na OLT, z przykładowym ONT, który posłuży za wzór.</summary>
public sealed record RegProfileOption(string Line, string Srv, int Count, int CountOnPort,
    long ExampleIfIndex, string ExampleFsp, int ExampleOntId, string? ExampleSn, string? ExampleDesc);

public sealed record RegOptions(long IfIndex, string Fsp, int? FreeOntId, IReadOnlyList<int> UsedOntIds,
    IReadOnlyList<RegProfileOption> Profiles, IReadOnlyList<string> LineProfiles, IReadOnlyList<string> SrvProfiles,
    IReadOnlyList<string> TrafficTables, string? AlreadyRegistered);

public sealed record RegServicePort(long? ModelIndex, int GemPort, int Vlan, int? UserVlan, int ParaType,
    int? MultiServiceType, int? TagTransform, int? AdminStatus, string? InboundTable, string? OutboundTable,
    int? RxTrafficIndex, int? TxTrafficIndex, int? InnerVlan, string? Desc);

public sealed record RegIpConfig(int IpIndex, int Mode, int? Vlan, int? Priority);

public sealed record RegModel(long IfIndex, string Fsp, int OntId, string? Sn, string? Description,
    string? LineProfile, string? SrvProfile, int? AuthMethod, int? ManagementMode,
    IReadOnlyList<RegServicePort> ServicePorts, IReadOnlyList<RegIpConfig> IpConfigs, string? Note);

public sealed record RegisterRequest(string? Password, bool DryRun, long IfIndex, string? SnHex, int? OntId,
    string? LineProfile, string? SrvProfile, string? Description, int? AuthMethod, int? ManagementMode,
    List<RegServicePort>? ServicePorts, List<RegIpConfig>? IpConfigs, string? ModelFrom);

public sealed record RegStep(string Title, IReadOnlyList<string> Sets, bool? Ok, string? Error);

public sealed record RegisterResult(bool Ok, bool DryRun, int? OntId, string Fsp, string Sn,
    IReadOnlyList<RegStep> Steps, string? Error);

/// <summary>
/// Rejestracja nowego ONT przez SNMP (bez SSH): wiersz w hwGponDeviceOntConfigInfoTable (createAndGo),
/// potem service-porty w hwExtSrvFlowTable i konfiguracja IP ONT. Ustawienia kopiowane z ONT-wzoru.
/// </summary>
public sealed partial class HuaweiGponService
{
    private const int MaxOntId = 127;

    private static string ProfileFromIndex(ObjectIdentifier id, string column)
    {
        var idx = IndexOf(id, column);
        if (idx.Length == 0) return "";
        // Nazwa może być zakodowana z długością na początku albo bez (IMPLIED).
        var chars = idx.Length > 1 && idx[0] == idx.Length - 1 ? idx.Skip(1) : idx;
        return new string(chars.Select(c => c is >= 32 and < 127 ? (char)c : '?').ToArray());
    }

    private static byte[] SnBytes(string snHex) => Convert.FromHexString(snHex);

    private static string SnDisplay(string snHex)
    {
        var b = SnBytes(snHex);
        return b.Take(4).All(x => x is >= 0x20 and < 0x7F)
            ? Encoding.ASCII.GetString(b, 0, 4) + snHex[8..].ToUpperInvariant()
            : snHex.ToUpperInvariant();
    }

    /// <summary>Dane do okna rejestracji: wolny ONT ID na porcie, pary profili z przykładowymi ONT, nazwy tabel ruchu.</summary>
    public async Task<RegOptions> GetRegisterOptionsAsync(OltConfig olt, long ifIndex, string? snHex, CancellationToken ct)
    {
        var ports = await PortMapAsync(olt, ct);
        if (!ports.ContainsKey(ifIndex)) throw new ActionRefusedException("Nieznany port GPON.");
        var snT = _snmp.WalkAsync(olt, HuaweiOids.OntSn, ct);
        var lineT = SafeWalk(olt, HuaweiOids.OntLineProfile, ct);
        var srvT = SafeWalk(olt, HuaweiOids.OntServiceProfile, ct);
        var descT = SafeWalk(olt, HuaweiOids.OntDescription, ct);
        var runT = SafeWalk(olt, HuaweiOids.OntRunStatus, ct);
        var lpT = SafeWalk(olt, HuaweiOids.LineProfileBindNum, ct);
        var spT = SafeWalk(olt, HuaweiOids.SrvProfileBindNum, ct);
        var trT = TrafficIndexMapAsync(olt, ct);
        await Task.WhenAll(snT, lineT, srvT, descT, runT, lpT, spT, trT);

        var line = ByOnt(lineT.Result, HuaweiOids.OntLineProfile);
        var srv = ByOnt(srvT.Result, HuaweiOids.OntServiceProfile);
        var desc = ByOnt(descT.Result, HuaweiOids.OntDescription);
        var run = ByOnt(runT.Result, HuaweiOids.OntRunStatus);

        string? already = null;
        var used = new List<int>();
        var onts = new List<(long If, int Ont, string? Sn)>();
        foreach (var v in snT.Result)
        {
            var idx = IndexOf(v.Id, HuaweiOids.OntSn);
            if (idx.Length < 2) continue;
            var (disp, hex) = ParseSerial(v.Data);
            onts.Add((idx[0], (int)idx[1], disp));
            if (idx[0] == ifIndex) used.Add((int)idx[1]);
            if (snHex is not null && string.Equals(hex, snHex, StringComparison.OrdinalIgnoreCase))
                already = $"{FspOf(ports, idx[0])} ONT {idx[1]}";
        }
        int? free = Enumerable.Range(0, MaxOntId + 1).Cast<int?>().FirstOrDefault(i => !used.Contains(i!.Value));

        var groups = onts
            .Select(o => (o, L: ToText(line.GetValueOrDefault((o.If, o.Ont))), S: ToText(srv.GetValueOrDefault((o.If, o.Ont)))))
            .Where(x => x.L is not null && x.S is not null)
            .GroupBy(x => (x.L!, x.S!))
            .Select(g =>
            {
                // Wzór: najlepiej ONT online z tego samego portu, potem dowolny online, potem dowolny.
                var best = g.OrderByDescending(x => x.o.If == ifIndex)
                    .ThenByDescending(x => ToInt(run.GetValueOrDefault((x.o.If, x.o.Ont))) == 1)
                    .ThenByDescending(x => x.o.Ont).First();
                return new RegProfileOption(g.Key.Item1, g.Key.Item2, g.Count(), g.Count(x => x.o.If == ifIndex),
                    best.o.If, FspOf(ports, best.o.If), best.o.Ont, best.o.Sn,
                    ToText(desc.GetValueOrDefault((best.o.If, best.o.Ont))));
            })
            .OrderByDescending(p => p.Count).ToList();

        var lineNames = lpT.Result.Select(v => ProfileFromIndex(v.Id, HuaweiOids.LineProfileBindNum))
            .Concat(groups.Select(g => g.Line)).Where(n => n.Length > 0).Distinct().OrderBy(n => n).ToList();
        var srvNames = spT.Result.Select(v => ProfileFromIndex(v.Id, HuaweiOids.SrvProfileBindNum))
            .Concat(groups.Select(g => g.Srv)).Where(n => n.Length > 0).Distinct().OrderBy(n => n).ToList();
        var tables = trT.Result.OrderBy(kv => kv.Value).Select(kv => kv.Key).ToList();

        return new RegOptions(ifIndex, FspOf(ports, ifIndex), free, used.OrderBy(i => i).ToList(), groups,
            lineNames, srvNames, tables, already);
    }

    /// <summary>Konfiguracja istniejącego ONT do skopiowania: profile, service-porty i IP.</summary>
    public async Task<RegModel> GetRegisterModelAsync(OltConfig olt, long ifIndex, int ontId, CancellationToken ct)
    {
        var ports = await PortMapAsync(olt, ct);
        if (!ports.TryGetValue(ifIndex, out var pp)) throw new ActionRefusedException("Nieznany port GPON.");
        var s = $".{ifIndex}.{ontId}";
        var r = await _snmp.GetAsync(olt, new[]
        {
            HuaweiOids.OntSn + s, HuaweiOids.OntDescription + s, HuaweiOids.OntLineProfile + s,
            HuaweiOids.OntServiceProfile + s, HuaweiOids.OntAuthMethod + s, HuaweiOids.OntManagementMode + s,
        }, ct);
        if (IsMissing(r[0].Data)) throw new ActionRefusedException("ONT-wzór nie istnieje.");

        var srvMap = await LoadServicePortsAsync(olt, ct);
        var sps = new List<RegServicePort>();
        if (srvMap.TryGetValue((pp.Frame, pp.Slot, pp.Port, ontId), out var list))
        {
            foreach (var sp in list.OrderBy(x => x.Index))
            {
                var cols = new[]
                {
                    HuaweiOids.SrvFlowGemPort, HuaweiOids.SrvFlowVlan, HuaweiOids.SrvFlowUserPara, HuaweiOids.SrvFlowParaType,
                    HuaweiOids.SrvFlowMultiServiceType, HuaweiOids.SrvFlowTagTransform, HuaweiOids.SrvFlowAdminStatus,
                    HuaweiOids.SrvFlowInboundTable, HuaweiOids.SrvFlowOutboundTable, HuaweiOids.SrvFlowRxTrafficIndex,
                    HuaweiOids.SrvFlowTxTrafficIndex, HuaweiOids.SrvFlowInnerVlan, HuaweiOids.SrvFlowDesc,
                };
                var v = await _snmp.GetAsync(olt, cols.Select(c => $"{c}.{sp.Index}"), ct);
                int? I(int i) => IsMissing(v[i].Data) ? null : ToValidInt(v[i].Data);
                string? T(int i) => IsMissing(v[i].Data) ? null : ToText(v[i].Data);
                if (I(0) is not { } gem || I(1) is not { } vlan || I(3) is not { } paraType) continue;
                sps.Add(new RegServicePort(sp.Index, gem, vlan, I(2), paraType, I(4), I(5), I(6), T(7), T(8),
                    I(9), I(10), I(11) is > 0 and <= 4094 ? I(11) : null, T(12)));
            }
        }

        var ips = new List<RegIpConfig>();
        foreach (var m in await SafeWalk(olt, HuaweiOids.OntIpConfigMode + s, ct))
        {
            var idx = IndexOf(m.Id, HuaweiOids.OntIpConfigMode);
            if (idx.Length < 3 || ToValidInt(m.Data) is not { } mode || mode is 3 or -1) continue;
            var ipIdx = (int)idx[2];
            var vp = await _snmp.GetAsync(olt, new[]
            {
                $"{HuaweiOids.OntIpConfigVlan}{s}.{ipIdx}", $"{HuaweiOids.OntIpConfigPriority}{s}.{ipIdx}",
            }, ct);
            ips.Add(new RegIpConfig(ipIdx, mode, IsMissing(vp[0].Data) ? null : ToValidInt(vp[0].Data),
                IsMissing(vp[1].Data) ? null : ToValidInt(vp[1].Data)));
        }

        return new RegModel(ifIndex, FspOf(ports, ifIndex), ontId, ParseSerial(r[0].Data).Display, ToText(r[1].Data),
            ToText(r[2].Data), ToText(r[3].Data), ToValidInt(r[4].Data), ToValidInt(r[5].Data), sps, ips,
            sps.Count == 0 ? "Ten ONT nie ma service-portów – wybierz inny wzór albo dodaj je ręcznie na OLT." : null);
    }

    /// <summary>Nazwa tabeli ruchu → indeks SNMP w hwIpTrafficTable (ten indeks idzie do service-portu).</summary>
    private Task<Dictionary<string, int>> TrafficIndexMapAsync(OltConfig olt, CancellationToken ct) =>
        _cache.GetAsync($"traffic:{olt.Id}", TimeSpan.FromMinutes(10), async () =>
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in await SafeWalk(olt, HuaweiOids.TrafficTableName, CancellationToken.None))
            {
                var idx = IndexOf(v.Id, HuaweiOids.TrafficTableName);
                if (idx.Length == 1 && ToText(v.Data) is { } name) map.TryAdd(name, (int)idx[0]);
            }
            return map;
        });

    /// <summary>Indeksy tabel ruchu dla service-portu: z nazwy (jeśli podana), inaczej skopiowane ze wzoru.</summary>
    private static (int? Rx, int? Tx, string? Error) ResolveTraffic(RegServicePort p, Dictionary<string, int> map)
    {
        int? Pick(string? name, int? fallback, out string? err)
        {
            err = null;
            if (string.IsNullOrWhiteSpace(name)) return fallback;
            if (map.TryGetValue(name.Trim(), out var i)) return i;
            if (map.Count == 0) return fallback;   // OLT nie udostępnia listy – zostaje indeks ze wzoru
            err = $"Nie ma na OLT tabeli ruchu „{name}”.";
            return null;
        }
        // Receive = ruch do klienta (outbound / download), Transmit = od klienta (inbound / upload).
        var rx = Pick(p.OutboundTable, p.RxTrafficIndex, out var e1);
        var tx = Pick(p.InboundTable, p.TxTrafficIndex, out var e2);
        return (rx, tx, e1 ?? e2);
    }

    // ---------------------------------------------------------------- walidacja i wykonanie

    [GeneratedRegex("^[0-9A-Fa-f]{16}$")]
    private static partial Regex SnHexRegex();

    [GeneratedRegex(@"^[\x21-\x7E]{1,64}$")]
    private static partial Regex SafeNameRegex();

    [GeneratedRegex(@"^[\x20-\x7E]{0,64}$")]
    private static partial Regex SafeDescRegex();

    private static string? Validate(RegisterRequest q)
    {
        if (q.SnHex is null || !SnHexRegex().IsMatch(q.SnHex)) return "Nieprawidłowy numer seryjny (oczekiwane 16 znaków hex).";
        if (q.OntId is null or < 0 or > MaxOntId) return $"ONT ID musi być w zakresie 0–{MaxOntId}.";
        if (q.LineProfile is null || !SafeNameRegex().IsMatch(q.LineProfile)) return "Wybierz profil line.";
        if (q.SrvProfile is null || !SafeNameRegex().IsMatch(q.SrvProfile)) return "Wybierz profil srv.";
        if (!SafeDescRegex().IsMatch(q.Description ?? "")) return "Opis: maks. 64 znaki, bez polskich liter i znaków specjalnych.";
        if (q.AuthMethod is not null and not (1 or 2 or 3 or 4)) return "Nieobsługiwany sposób uwierzytelniania.";
        if (q.ManagementMode is not null and not (1 or 2)) return "Nieobsługiwany tryb zarządzania.";
        var sps = q.ServicePorts ?? new();
        if (sps.Count > 8) return "Maksymalnie 8 service-portów.";
        foreach (var p in sps)
        {
            if (p.GemPort is < 0 or > 1023) return $"Gemport {p.GemPort} poza zakresem.";
            if (p.Vlan is < 1 or > 4094) return $"VLAN {p.Vlan} poza zakresem 1–4094.";
            if (p.UserVlan is not null and (< 0 or > 4095)) return $"User VLAN {p.UserVlan} poza zakresem.";
            if (p.InnerVlan is not null and (< 1 or > 4094)) return $"Inner VLAN {p.InnerVlan} poza zakresem.";
            foreach (var t in new[] { p.InboundTable, p.OutboundTable })
                if (!string.IsNullOrEmpty(t) && !SafeNameRegex().IsMatch(t)) return $"Nieprawidłowa nazwa tabeli ruchu: {t}";
            if (!SafeDescRegex().IsMatch(p.Desc ?? "")) return "Opis service-portu: maks. 64 znaki ASCII.";
        }
        foreach (var ip in q.IpConfigs ?? new())
        {
            if (ip.Mode is not (1 or 2 or 4)) return "Nieobsługiwany tryb IP ONT.";
            if (ip.IpIndex is < 0 or > 7) return "Nieprawidłowy indeks IP ONT.";
            if (ip.Vlan is not null and (< 1 or > 4094)) return $"VLAN IP ONT {ip.Vlan} poza zakresem.";
            if (ip.Priority is not null and (< 0 or > 7)) return "Priorytet IP ONT musi być 0–7.";
        }
        return null;
    }

    private static string Show(Variable v)
    {
        var name = HuaweiOidNames.Name(v.Id.ToString());
        var val = v.Data is OctetString os && os.GetRaw().Length == 8 && !os.GetRaw().All(b => b is >= 0x20 and < 0x7F)
            ? "0x" + Convert.ToHexString(os.GetRaw())
            : v.Data.ToString();
        return $"{name} = {val}";
    }

    private static List<Variable> OntRowVars(RegisterRequest q, long ifIndex, int ontId)
    {
        var s = $".{ifIndex}.{ontId}";
        var v = new List<Variable>
        {
            new(new ObjectIdentifier(HuaweiOids.OntAuthMethod + s), new Integer32(q.AuthMethod ?? 1)),
            new(new ObjectIdentifier(HuaweiOids.OntSn + s), new OctetString(SnBytes(q.SnHex!))),
            new(new ObjectIdentifier(HuaweiOids.OntManagementMode + s), new Integer32(q.ManagementMode ?? 1)),
            new(new ObjectIdentifier(HuaweiOids.OntLineProfile + s), new OctetString(q.LineProfile!)),
            new(new ObjectIdentifier(HuaweiOids.OntServiceProfile + s), new OctetString(q.SrvProfile!)),
        };
        if (!string.IsNullOrWhiteSpace(q.Description))
            v.Add(new(new ObjectIdentifier(HuaweiOids.OntDescription + s), new OctetString(q.Description!.Trim())));
        v.Add(new(new ObjectIdentifier(HuaweiOids.OntEntryStatus + s), new Integer32(4)));
        return v;
    }

    /// <summary>
    /// Wiersz service-portu tworzony jednym SET-em, tylko z kolumnami, które OLT przyjmuje przy createAndGo
    /// (tak jak robi to CLI „service-port vlan V gpon F/S/P ont N gemport G multi-service user-vlan U
    /// inbound/outbound traffic-table index”). Tryb tagów, opis i stan administracyjny idą osobno, po utworzeniu.
    /// </summary>
    private static List<Variable> ServicePortVars(RegServicePort p, long index, PonPort pp, int ontId, int? rx, int? tx)
    {
        Variable I(string col, int val) => new(new ObjectIdentifier($"{col}.{index}"), new Integer32(val));
        var v = new List<Variable>
        {
            I(HuaweiOids.SrvFlowFrame, pp.Frame), I(HuaweiOids.SrvFlowSlot, pp.Slot), I(HuaweiOids.SrvFlowPort, pp.Port),
            I(HuaweiOids.SrvFlowOntId, ontId), I(HuaweiOids.SrvFlowGemPort, p.GemPort),
            I(HuaweiOids.SrvFlowParaType, p.ParaType), I(HuaweiOids.SrvFlowVlan, p.Vlan),
        };
        if (rx is { } r) v.Add(I(HuaweiOids.SrvFlowRxTrafficIndex, r));
        if (tx is { } t) v.Add(I(HuaweiOids.SrvFlowTxTrafficIndex, t));
        if (p.MultiServiceType is { } mst) v.Add(I(HuaweiOids.SrvFlowMultiServiceType, mst));
        if (p.UserVlan is { } uv && p.MultiServiceType is not null) v.Add(I(HuaweiOids.SrvFlowUserPara, uv));
        v.Add(I(HuaweiOids.SrvFlowRowStatus, 4));
        return v;
    }

    /// <summary>Ustawienia po utworzeniu service-portu (każde osobnym SET-em, błąd nie cofa service-portu).</summary>
    private static List<Variable> ServicePortExtras(RegServicePort p, long index)
    {
        var v = new List<Variable>();
        // translate (2) to domyślny tryb dla multi-service user-vlan – wysyłamy tylko inny.
        if (p.TagTransform is { } tt && tt != 2) v.Add(new(new ObjectIdentifier($"{HuaweiOids.SrvFlowTagTransform}.{index}"), new Integer32(tt)));
        if (p.InnerVlan is { } iv) v.Add(new(new ObjectIdentifier($"{HuaweiOids.SrvFlowInnerVlan}.{index}"), new Integer32(iv)));
        if (!string.IsNullOrWhiteSpace(p.Desc)) v.Add(new(new ObjectIdentifier($"{HuaweiOids.SrvFlowDesc}.{index}"), new OctetString(p.Desc!.Trim())));
        if (p.AdminStatus is { } ad && ad != 1) v.Add(new(new ObjectIdentifier($"{HuaweiOids.SrvFlowAdminStatus}.{index}"), new Integer32(ad)));
        return v;
    }

    private static List<Variable> IpVars(RegIpConfig ip, long ifIndex, int ontId)
    {
        var s = $".{ifIndex}.{ontId}.{ip.IpIndex}";
        var v = new List<Variable> { new(new ObjectIdentifier(HuaweiOids.OntIpConfigMode + s), new Integer32(ip.Mode)) };
        if (ip.Vlan is { } vl) v.Add(new(new ObjectIdentifier(HuaweiOids.OntIpConfigVlan + s), new Integer32(vl)));
        if (ip.Priority is { } pr) v.Add(new(new ObjectIdentifier(HuaweiOids.OntIpConfigPriority + s), new Integer32(pr)));
        return v;
    }

    /// <summary>
    /// Rejestracja ONT. Przy DryRun tylko sprawdza i zwraca listę operacji SNMP SET, nic nie zapisuje.
    /// Kolejność: ONT (createAndGo) → kontrola SN → service-porty (indeks z hwExtSrvFlowIndexNext) → IP ONT.
    /// </summary>
    public async Task<RegisterResult> RegisterOntAsync(OltConfig olt, RegisterRequest q, CancellationToken ct)
    {
        var ports = await PortMapAsync(olt, ct);
        var fsp = FspOf(ports, q.IfIndex);
        var snShow = q.SnHex is not null && SnHexRegex().IsMatch(q.SnHex) ? SnDisplay(q.SnHex) : q.SnHex ?? "";
        if (!ports.TryGetValue(q.IfIndex, out var pp))
            return new RegisterResult(false, q.DryRun, q.OntId, fsp, snShow, Array.Empty<RegStep>(), "Nieznany port GPON.");
        if (Validate(q) is { } verr)
            return new RegisterResult(false, q.DryRun, q.OntId, fsp, snShow, Array.Empty<RegStep>(), verr);
        var ontId = q.OntId!.Value;
        var steps = new List<RegStep>();

        // Kontrole przed zapisem (zawsze świeże dane z OLT).
        var exists = await _snmp.GetAsync(olt, new[] { $"{HuaweiOids.OntSn}.{q.IfIndex}.{ontId}" }, ct);
        if (!IsMissing(exists[0].Data))
            return new RegisterResult(false, q.DryRun, ontId, fsp, snShow, steps,
                $"ONT ID {ontId} na porcie {fsp} jest już zajęty ({ParseSerial(exists[0].Data).Display}).");
        foreach (var v in await _snmp.WalkAsync(olt, HuaweiOids.OntSn, ct))
        {
            if (!string.Equals(ParseSerial(v.Data).Hex, q.SnHex, StringComparison.OrdinalIgnoreCase)) continue;
            var idx = IndexOf(v.Id, HuaweiOids.OntSn);
            return new RegisterResult(false, q.DryRun, ontId, fsp, snShow, steps,
                $"ONT {snShow} jest już zarejestrowany: {FspOf(ports, idx[0])} ONT {idx[1]}.");
        }

        var ontVars = OntRowVars(q, q.IfIndex, ontId);
        var spList = q.ServicePorts ?? new();
        var ipList = q.IpConfigs ?? new();
        var traffic = spList.Count > 0 ? await TrafficIndexMapAsync(olt, ct) : new Dictionary<string, int>();
        var resolved = spList.Select(p => ResolveTraffic(p, traffic)).ToList();
        if (resolved.FirstOrDefault(r => r.Error is not null).Error is { } terr)
            return new RegisterResult(false, q.DryRun, ontId, fsp, snShow, steps, terr);
        string SpTitle(RegServicePort p, int n) => $"Service-port {n}: VLAN {p.Vlan}, gemport {p.GemPort}" +
            (p.UserVlan is { } u ? $", user VLAN {u}" : "") + (p.Vlan == 1 ? " (uwaga: VLAN 1 to domyślny VLAN OLT)" : "");

        if (q.DryRun)
        {
            steps.Add(new RegStep($"Dodanie ONT {snShow} jako {fsp} ONT {ontId}", ontVars.Select(Show).ToList(), null, null));
            var n = 0;
            foreach (var p in spList)
            {
                n++;
                var (rx, tx, _) = resolved[n - 1];
                var lines = ServicePortVars(p, 999999, pp, ontId, rx, tx).Select(Show).ToList();
                var extra = ServicePortExtras(p, 999999).Select(Show).ToList();
                if (extra.Count > 0) lines.Add("-- potem osobno:");
                lines.AddRange(extra);
                steps.Add(new RegStep(SpTitle(p, n) + " (numer: kolejny wolny z OLT)",
                    lines.Select(l => l.Replace(".999999 ", ".<nowy> ")).ToList(), null, null));
            }
            foreach (var ip in ipList)
                steps.Add(new RegStep($"Adres IP ONT ({IpModeName(ip.Mode)}, VLAN {ip.Vlan?.ToString() ?? "–"})",
                    IpVars(ip, q.IfIndex, ontId).Select(Show).ToList(), null, null));
            return new RegisterResult(true, true, ontId, fsp, snShow, steps, null);
        }

        // 1. ONT
        try
        {
            await _snmp.SetAsync(olt, ontVars, ct);
            var chk = await _snmp.GetAsync(olt, new[] { $"{HuaweiOids.OntSn}.{q.IfIndex}.{ontId}" }, ct);
            if (IsMissing(chk[0].Data) || !string.Equals(ParseSerial(chk[0].Data).Hex, q.SnHex, StringComparison.OrdinalIgnoreCase))
                throw new ActionRefusedException("OLT przyjął polecenie, ale ONT nie pojawił się pod tym ID.");
            steps.Add(new RegStep($"Dodanie ONT {snShow} jako {fsp} ONT {ontId}", ontVars.Select(Show).ToList(), true, null));
        }
        catch (Exception ex) when (ex is SnmpQueryException or ActionRefusedException)
        {
            steps.Add(new RegStep($"Dodanie ONT {snShow} jako {fsp} ONT {ontId}", ontVars.Select(Show).ToList(), false, ex.Message));
            InvalidateAfterRegister(olt, q.IfIndex, ontId);
            return new RegisterResult(false, false, ontId, fsp, snShow, steps, "Nie udało się dodać ONT: " + ex.Message);
        }

        // 2. Service-porty
        var failed = 0;
        var k = 0;
        foreach (var p in spList)
        {
            k++;
            var title = SpTitle(p, k);
            var (rx, tx, _) = resolved[k - 1];
            List<Variable>? vars = null;
            try
            {
                var nx = await _snmp.GetAsync(olt, new[] { HuaweiOids.SrvFlowIndexNext }, ct);
                if (ToValidInt(nx[0].Data) is not { } index || index < 0)
                    throw new ActionRefusedException("OLT nie podał wolnego numeru service-portu (hwExtSrvFlowIndexNext).");
                vars = ServicePortVars(p, index, pp, ontId, rx, tx);
                await _snmp.SetAsync(olt, vars, ct);
                var lines = vars.Select(Show).ToList();
                var warn = new List<string>();
                foreach (var ev in ServicePortExtras(p, index))
                {
                    try { await _snmp.SetAsync(olt, new[] { ev }, ct); lines.Add(Show(ev)); }
                    catch (SnmpQueryException ex) { lines.Add(Show(ev) + "  ← odrzucone: " + ex.Message); warn.Add(HuaweiOidNames.Name(ev.Id.ToString())); }
                }
                steps.Add(new RegStep(title + $" → nr {index}" + (warn.Count > 0 ? " (bez: " + string.Join(", ", warn) + ")" : ""),
                    lines, true, null));
            }
            catch (Exception ex) when (ex is SnmpQueryException or ActionRefusedException)
            {
                failed++;
                steps.Add(new RegStep(title, vars?.Select(Show).ToList() ?? new List<string>(), false, ex.Message));
            }
        }

        // 3. IP ONT
        foreach (var ip in ipList)
        {
            var vars = IpVars(ip, q.IfIndex, ontId);
            var title = $"Adres IP ONT ({IpModeName(ip.Mode)}, VLAN {ip.Vlan?.ToString() ?? "–"})";
            try
            {
                await _snmp.SetAsync(olt, vars, ct);
                steps.Add(new RegStep(title, vars.Select(Show).ToList(), true, null));
            }
            catch (SnmpQueryException ex)
            {
                failed++;
                steps.Add(new RegStep(title, vars.Select(Show).ToList(), false, ex.Message));
            }
        }

        InvalidateAfterRegister(olt, q.IfIndex, ontId);
        return new RegisterResult(failed == 0, false, ontId, fsp, snShow, steps,
            failed == 0 ? null : $"ONT dodany, ale {failed} z kroków konfiguracji się nie udało – uzupełnij je na OLT.");
    }

    private static string IpModeName(int mode) => mode switch { 1 => "DHCP", 2 => "statyczny", 4 => "plik konfiguracyjny", _ => mode.ToString() };

    private void InvalidateAfterRegister(OltConfig olt, long ifIndex, int ontId)
    {
        _cache.Remove($"onts:{olt.Id}");
        _cache.Remove($"srv:{olt.Id}");
        _cache.Remove($"counts:{olt.Id}");
        _cache.Remove($"ont:{olt.Id}:{ifIndex}:{ontId}");
        _cache.RemovePrefix($"unused:{olt.Id}:");
    }
}
