using GponMonitor.Config;
using GponMonitor.Huawei;
using GponMonitor.Snmp;
using Lextm.SharpSnmpLib;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace GponMonitor.Tests;

/// <summary>Rejestracja ONT na sztucznym agencie SNMP (słownik OID → wartość), który zapisuje SET-y.</summary>
public class RegistrationTests : IDisposable
{
    private sealed class Env : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class FakeSnmp : ISnmpClient
    {
        public readonly SortedDictionary<string, ISnmpData> Data = new(Comparer<string>.Create(Cmp));
        public readonly List<List<Variable>> Sets = new();
        public Func<IReadOnlyList<Variable>, string?>? FailSet;

        private static int Cmp(string a, string b)
        {
            var x = a.Split('.').Select(uint.Parse).ToArray();
            var y = b.Split('.').Select(uint.Parse).ToArray();
            for (var i = 0; i < Math.Min(x.Length, y.Length); i++)
                if (x[i] != y[i]) return x[i].CompareTo(y[i]);
            return x.Length.CompareTo(y.Length);
        }

        public Task<IReadOnlyList<Variable>> GetAsync(OltConfig olt, IEnumerable<string> oids, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<Variable>>(oids.Select(o => new Variable(new ObjectIdentifier(o),
                Data.TryGetValue(o, out var d) ? d : new NoSuchInstance())).ToList());

        public Task<IReadOnlyList<Variable>> WalkAsync(OltConfig olt, string rootOid, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<Variable>>(Data.Where(kv => kv.Key.StartsWith(rootOid + ".", StringComparison.Ordinal))
                .Select(kv => new Variable(new ObjectIdentifier(kv.Key), kv.Value)).ToList());

        public Task SetAsync(OltConfig olt, IEnumerable<Variable> variables, CancellationToken ct = default)
        {
            var list = variables.ToList();
            if (FailSet?.Invoke(list) is { } err) throw new SnmpQueryException(err);
            Sets.Add(list);
            foreach (var v in list) Data[v.Id.ToString()] = v.Data;
            if (list.Any(v => v.Id.ToString().StartsWith(HuaweiOids.SrvFlowRowStatus + ".")))
            {
                var next = ((Integer32)Data[HuaweiOids.SrvFlowIndexNext]).ToInt32();
                Data[HuaweiOids.SrvFlowIndexNext] = new Integer32(next + 1);
            }
            return Task.CompletedTask;
        }
    }

    private const string G = "1.3.6.1.4.1.2011.6.128.1.1.2";
    private const long If0 = 0xFA000000 + 1 * 8192;   // 0/1/0
    private const string NewSn = "48575443ABCD1000";
    private readonly string _dir;
    private readonly FakeSnmp _snmp = new();
    private readonly HuaweiGponService _svc;
    private readonly OltConfig _olt;

    public RegistrationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "gpon-reg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "devicesconfiguration.json"), """
            { "Olts": [ { "Id": "t", "Name": "T", "Model": "MA5800", "Host": "127.0.0.1",
                          "ReadCommunity": "public", "WriteCommunity": "private" } ],
              "Monitoring": { "HistoryEnabled": false, "RxPowerInList": false } }
            """);
        var env = new Env { ContentRootPath = _dir };
        var cfg = new ConfigStore(env, NullLogger<ConfigStore>.Instance);
        var diag = new SnmpDiagnostics(NullLogger<SnmpDiagnostics>.Instance, env);
        var hist = new GponMonitor.History.HistoryStore(env, cfg, NullLogger<GponMonitor.History.HistoryStore>.Instance);
        var rx = new RxPowerStore(_snmp, diag, cfg, NullLogger<RxPowerStore>.Instance, hist);
        _svc = new HuaweiGponService(_snmp, new SharedCache(), cfg, NullLogger<HuaweiGponService>.Instance, diag, rx);
        _olt = cfg.CurrentValue.Olts[0];

        var d = _snmp.Data;
        d[$"{G}.21.1.10.{If0}"] = new Integer32(1);
        d[$"1.3.6.1.2.1.2.2.1.2.{If0}"] = new OctetString("GPON 0/1/0");
        // Istniejące ONT 0 i 1 (wzór = ONT 1), ONT 2 wolny.
        foreach (var ont in new[] { 0, 1 })
        {
            var s = $".{If0}.{ont}";
            d[HuaweiOids.OntSn + s] = new OctetString(Convert.FromHexString($"4857544300000{ont:X3}"));
            d[HuaweiOids.OntLineProfile + s] = new OctetString("LP_INTERNET");
            d[HuaweiOids.OntServiceProfile + s] = new OctetString("SRV_HG8245");
            d[HuaweiOids.OntDescription + s] = new OctetString($"Klient_{ont}");
            d[HuaweiOids.OntRunStatus + s] = new Integer32(1);
            d[HuaweiOids.OntAuthMethod + s] = new Integer32(1);
            d[HuaweiOids.OntManagementMode + s] = new Integer32(1);
        }
        d[$"{HuaweiOids.OntIpConfigMode}.{If0}.1.0"] = new Integer32(1);
        d[$"{HuaweiOids.OntIpConfigVlan}.{If0}.1.0"] = new Integer32(99);
        d[$"{HuaweiOids.OntIpConfigPriority}.{If0}.1.0"] = new Integer32(5);
        // Service-porty wzoru: 7 (Internet) i 8 (MGMT).
        foreach (var (idx, gem, vlan, table) in new[] { (7, 1, 100, "NET_300M"), (8, 2, 99, "MGMT") })
        {
            void I(string c, int v) => d[$"{c}.{idx}"] = new Integer32(v);
            I(HuaweiOids.SrvFlowFrame, 0); I(HuaweiOids.SrvFlowSlot, 1); I(HuaweiOids.SrvFlowPort, 0); I(HuaweiOids.SrvFlowOntId, 1);
            I(HuaweiOids.SrvFlowGemPort, gem); I(HuaweiOids.SrvFlowParaType, 4); I(HuaweiOids.SrvFlowVlan, vlan);
            I(HuaweiOids.SrvFlowMultiServiceType, 2); I(HuaweiOids.SrvFlowUserPara, vlan); I(HuaweiOids.SrvFlowAdminStatus, 1);
            I(HuaweiOids.SrvFlowTagTransform, 2); I(HuaweiOids.SrvFlowInnerVlan, -1);
            I(HuaweiOids.SrvFlowRxTrafficIndex, 6); I(HuaweiOids.SrvFlowTxTrafficIndex, 6);
            d[$"{HuaweiOids.SrvFlowInboundTable}.{idx}"] = new OctetString(table);
            d[$"{HuaweiOids.SrvFlowOutboundTable}.{idx}"] = new OctetString(table);
            d[$"{HuaweiOids.SrvFlowDesc}.{idx}"] = new OctetString("");
        }
        d[HuaweiOids.SrvFlowIndexNext] = new Integer32(20);
        d[HuaweiOids.TrafficTableName + ".7"] = new OctetString("NET_300M");
        d[HuaweiOids.TrafficTableName + ".8"] = new OctetString("MGMT");
        d[HuaweiOids.TrafficTableName + ".9"] = new OctetString("UP_100M");
        d[HuaweiOids.LineProfileBindNum + ".11." + string.Join(".", "LP_INTERNET".Select(c => (int)c))] = new Integer32(2);
        d[HuaweiOids.LineProfileBindNum + ".6." + string.Join(".", "LP_NEW".Select(c => (int)c))] = new Integer32(0);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private async Task<RegisterRequest> RequestFromModel(bool dryRun)
    {
        var m = await _svc.GetRegisterModelAsync(_olt, If0, 1, default);
        return new RegisterRequest("x", dryRun, If0, NewSn, 2, m.LineProfile, m.SrvProfile, "Nowak_Lipno_Polna_5",
            m.AuthMethod, m.ManagementMode, m.ServicePorts.ToList(), m.IpConfigs.ToList(), "wzór");
    }

    [Fact]
    public async Task Options_ListProfilesFreeIdAndTables()
    {
        var o = await _svc.GetRegisterOptionsAsync(_olt, If0, NewSn, default);
        Assert.Equal(2, o.FreeOntId);
        Assert.Null(o.AlreadyRegistered);
        var p = Assert.Single(o.Profiles);
        Assert.Equal(("LP_INTERNET", "SRV_HG8245", 2), (p.Line, p.Srv, p.Count));
        Assert.Contains("LP_NEW", o.LineProfiles);
        Assert.Equal(new[] { "NET_300M", "MGMT", "UP_100M" }, o.TrafficTables);
    }

    [Fact]
    public async Task Model_CopiesServicePortsAndIp()
    {
        var m = await _svc.GetRegisterModelAsync(_olt, If0, 1, default);
        Assert.Equal(2, m.ServicePorts.Count);
        Assert.Equal((1, 100, 100, 4, "NET_300M"), (m.ServicePorts[0].GemPort, m.ServicePorts[0].Vlan,
            m.ServicePorts[0].UserVlan!.Value, m.ServicePorts[0].ParaType, m.ServicePorts[0].InboundTable!));
        Assert.Null(m.ServicePorts[0].InnerVlan);
        var ip = Assert.Single(m.IpConfigs);
        Assert.Equal((0, 1, 99, 5), (ip.IpIndex, ip.Mode, ip.Vlan!.Value, ip.Priority!.Value));
    }

    [Fact]
    public async Task DryRun_WritesNothing()
    {
        var r = await _svc.RegisterOntAsync(_olt, await RequestFromModel(true), default);
        Assert.True(r.Ok, r.Error);
        Assert.Equal(4, r.Steps.Count);
        Assert.Empty(_snmp.Sets);
        Assert.Contains(r.Steps[0].Sets, s => s.StartsWith("OntEntryStatus") && s.EndsWith("= 4"));
    }

    [Fact]
    public async Task Register_CreatesOntThenServicePortsThenIp()
    {
        var r = await _svc.RegisterOntAsync(_olt, await RequestFromModel(false), default);
        Assert.True(r.Ok, r.Error);
        Assert.Equal(4, _snmp.Sets.Count);
        var ont = _snmp.Sets[0];
        Assert.EndsWith("= 4", "x = " + ont[^1].Data);
        Assert.Equal($"{HuaweiOids.OntEntryStatus}.{If0}.2", ont[^1].Id.ToString());
        Assert.Equal(NewSn, Convert.ToHexString(((OctetString)_snmp.Data[$"{HuaweiOids.OntSn}.{If0}.2"]).GetRaw()));
        Assert.Equal("LP_INTERNET", _snmp.Data[$"{HuaweiOids.OntLineProfile}.{If0}.2"].ToString());
        // service-porty pod kolejnymi indeksami z hwExtSrvFlowIndexNext, z ONT ID nowego ONT
        Assert.Equal(2, ((Integer32)_snmp.Data[$"{HuaweiOids.SrvFlowOntId}.20"]).ToInt32());
        Assert.Equal(99, ((Integer32)_snmp.Data[$"{HuaweiOids.SrvFlowVlan}.21"]).ToInt32());
        // jak CLI/net47: bez nazw tabel, trybu tagów i stanu w SET tworzącym; tabele ruchu jako indeksy SNMP
        var create = _snmp.Sets[1].Select(v => v.Id.ToString()).ToList();
        Assert.DoesNotContain($"{HuaweiOids.SrvFlowInboundTable}.20", create);
        Assert.DoesNotContain($"{HuaweiOids.SrvFlowTagTransform}.20", create);
        Assert.DoesNotContain($"{HuaweiOids.SrvFlowAdminStatus}.20", create);
        Assert.Equal(7, ((Integer32)_snmp.Data[$"{HuaweiOids.SrvFlowRxTrafficIndex}.20"]).ToInt32());
        Assert.False(_snmp.Data.ContainsKey($"{HuaweiOids.SrvFlowInnerVlan}.20"));
        Assert.Equal($"{HuaweiOids.SrvFlowRowStatus}.20", _snmp.Sets[1][^1].Id.ToString());
        Assert.Equal(99, ((Integer32)_snmp.Data[$"{HuaweiOids.OntIpConfigVlan}.{If0}.2.0"]).ToInt32());
    }

    [Fact]
    public async Task Register_RefusesTakenIdAndRegisteredSn()
    {
        var q = await RequestFromModel(false);
        var r = await _svc.RegisterOntAsync(_olt, q with { OntId = 1 }, default);
        Assert.False(r.Ok);
        Assert.Contains("zajęty", r.Error);
        r = await _svc.RegisterOntAsync(_olt, q with { SnHex = "48575443000000" + "01" }, default);
        Assert.False(r.Ok);
        Assert.Contains("już zarejestrowany", r.Error);
        Assert.Empty(_snmp.Sets);
    }

    [Fact]
    public async Task Register_ChangedPackageMapsNameToIndex_UnknownNameRefused()
    {
        var q = await RequestFromModel(false);
        var sp0 = q.ServicePorts![0] with { InboundTable = "UP_100M" };
        var r = await _svc.RegisterOntAsync(_olt, q with { ServicePorts = new() { sp0 } }, default);
        Assert.True(r.Ok, r.Error);
        Assert.Equal(9, ((Integer32)_snmp.Data[$"{HuaweiOids.SrvFlowTxTrafficIndex}.20"]).ToInt32());
        var bad = q with { OntId = 3, SnHex = "48575443ABCD1001", ServicePorts = new() { sp0 with { InboundTable = "BRAK" } } };
        r = await _svc.RegisterOntAsync(_olt, bad, default);
        Assert.False(r.Ok);
        Assert.Contains("BRAK", r.Error);
    }

    [Fact]
    public async Task DeleteOnline_OnlyWhenAllowed_RemovesServicePortsFirst()
    {
        var t = new[] { (If0, 1, "HWTC00000001") };
        var r = await _svc.DeleteOntsAsync(_olt, t, default);
        Assert.False(r[0].Ok);                       // online – lista nieużywanych nie kasuje
        r = await _svc.DeleteOntsAsync(_olt, t, default, allowOnline: true);
        Assert.True(r[0].Ok, r[0].Error);
        Assert.Equal(2, r[0].ServicePortsRemoved);
        Assert.Equal(3, _snmp.Sets.Count);
        Assert.Equal($"{HuaweiOids.OntEntryStatus}.{If0}.1", _snmp.Sets[2][0].Id.ToString());
    }

    [Fact]
    public async Task Register_RejectsPolishDescription()
    {
        var q = await RequestFromModel(true);
        var r = await _svc.RegisterOntAsync(_olt, q with { Description = "Łukasz Żółw" }, default);
        Assert.False(r.Ok);
        Assert.Contains("polskich", r.Error);
    }

    [Fact]
    public async Task Register_ServicePortFailureIsReportedOntStays()
    {
        _snmp.FailSet = l => l.Any(v => v.Id.ToString() == $"{HuaweiOids.SrvFlowRowStatus}.21") ? "commitFailed" : null;
        var r = await _svc.RegisterOntAsync(_olt, await RequestFromModel(false), default);
        Assert.False(r.Ok);
        Assert.Contains("1 z kroków", r.Error);
        Assert.Equal(new bool?[] { true, true, false, true }, r.Steps.Select(s => s.Ok).ToArray());
    }

    [Fact]
    public async Task Register_OntFailureStopsEverything()
    {
        _snmp.FailSet = l => l.Any(v => v.Id.ToString().StartsWith(HuaweiOids.OntEntryStatus)) ? "inconsistentValue" : null;
        var r = await _svc.RegisterOntAsync(_olt, await RequestFromModel(false), default);
        Assert.False(r.Ok);
        Assert.Single(r.Steps);
        Assert.Empty(_snmp.Sets);
    }
}
