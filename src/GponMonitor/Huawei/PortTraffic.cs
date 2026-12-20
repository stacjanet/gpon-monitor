using System.Collections.Concurrent;
using GponMonitor.Config;
using GponMonitor.Snmp;
using Lextm.SharpSnmpLib;
using static GponMonitor.Huawei.HuaweiParsers;

namespace GponMonitor.Huawei;

public sealed record PortTraffic(long IfIndex, string Fsp, bool? Up, double? DownMbps, double? UpMbps,
    double? DownPercent, double? UpPercent);

public sealed record TrafficView(string At, double? IntervalSeconds, int PollSeconds, int DownCapacityMbps,
    int UpCapacityMbps, IReadOnlyList<PortTraffic> Ports, string? Note);

/// <summary>
/// Ruch na portach PON z liczników IF-MIB (ifHCOutOctets = w dół do ONT, ifHCInOctets = w górę od ONT).
/// Prędkość = różnica liczników między dwoma odczytami. Czytane tylko na żądanie (otwarta zakładka).
/// </summary>
public sealed partial class HuaweiGponService
{
    private const string IfHcIn = "1.3.6.1.2.1.31.1.1.1.6";
    private const string IfHcOut = "1.3.6.1.2.1.31.1.1.1.10";
    private const string IfIn32 = "1.3.6.1.2.1.2.2.1.10";
    private const string IfOut32 = "1.3.6.1.2.1.2.2.1.16";

    private sealed record CounterSample(DateTimeOffset At, Dictionary<long, (ulong In, ulong Out, bool Hc)> Values);
    private static readonly ConcurrentDictionary<string, CounterSample> TrafficSamples = new();

    private static ulong? ToCounter(ISnmpData d) => d.TypeCode switch
    {
        SnmpType.Counter64 => ((Counter64)d).ToUInt64(),
        SnmpType.Counter32 => ((Counter32)d).ToUInt32(),
        SnmpType.Gauge32 => ((Gauge32)d).ToUInt32(),
        SnmpType.Integer32 => (ulong)Math.Max(0, ((Integer32)d).ToInt32()),
        _ => null,
    };

    private async Task<Dictionary<long, (ulong In, ulong Out, bool Hc)>> ReadCountersAsync(OltConfig olt,
        IReadOnlyList<PonPort> ports, CancellationToken ct)
    {
        var result = new Dictionary<long, (ulong, ulong, bool)>();
        var missing = new List<long>();
        foreach (var chunk in ports.Chunk(10))
        {
            var oids = chunk.SelectMany(p => new[] { $"{IfHcIn}.{p.IfIndex}", $"{IfHcOut}.{p.IfIndex}" }).ToList();
            var r = await _snmp.GetAsync(olt, oids, ct);
            for (var i = 0; i < chunk.Length; i++)
            {
                if (ToCounter(r[2 * i].Data) is { } a && ToCounter(r[2 * i + 1].Data) is { } b) result[chunk[i].IfIndex] = (a, b, true);
                else missing.Add(chunk[i].IfIndex);
            }
        }
        // Starsze firmware bez liczników 64-bitowych – liczniki 32-bitowe (przekręcają się przy dużym ruchu).
        foreach (var chunk in missing.Chunk(10))
        {
            var oids = chunk.SelectMany(i => new[] { $"{IfIn32}.{i}", $"{IfOut32}.{i}" }).ToList();
            var r = await _snmp.GetAsync(olt, oids, ct);
            for (var i = 0; i < chunk.Length; i++)
                if (ToCounter(r[2 * i].Data) is { } a && ToCounter(r[2 * i + 1].Data) is { } b) result[chunk[i]] = (a, b, false);
        }
        return result;
    }

    private static double? Rate(ulong now, ulong prev, bool hc, double seconds)
    {
        double delta;
        if (now >= prev) delta = now - prev;
        else if (!hc) delta = (4294967296.0 - prev) + now;   // przekręcenie licznika 32-bit
        else return null;                                    // reset licznika
        return delta * 8 / seconds / 1_000_000;
    }

    public Task<TrafficView> GetPortTrafficAsync(OltConfig olt, CancellationToken ct)
    {
        var poll = Math.Clamp(Mon.TrafficPollSeconds, 2, 300);
        // Wspólny odczyt dla wszystkich otwartych przeglądarek.
        return _cache.GetAsync($"traffic-live:{olt.Id}", TimeSpan.FromSeconds(Math.Max(1, poll - 1)),
            () => LoadPortTrafficAsync(olt, poll, CancellationToken.None));
    }

    private async Task<TrafficView> LoadPortTrafficAsync(OltConfig olt, int poll, CancellationToken ct)
    {
        var ports = await GetPonPortsAsync(olt, ct);
        var now = DateTimeOffset.Now;
        var values = await ReadCountersAsync(olt, ports, ct);
        TrafficSamples.TryGetValue(olt.Id, out var prev);
        TrafficSamples[olt.Id] = new CounterSample(now, values);
        double? secs = prev is null ? null : (now - prev.At).TotalSeconds;
        // Zbyt stary poprzedni odczyt (zakładka była zamknięta) da średnią z długiego okresu – pomijamy.
        if (secs is > 600 or < 0.5) secs = null;
        int down = Math.Max(1, Mon.PonDownMbps), up = Math.Max(1, Mon.PonUpMbps);
        var list = ports.Select(p =>
        {
            double? d = null, u = null;
            if (secs is { } s && values.TryGetValue(p.IfIndex, out var c) && prev!.Values.TryGetValue(p.IfIndex, out var o) && c.Hc == o.Hc)
            {
                d = Rate(c.Out, o.Out, c.Hc, s);
                u = Rate(c.In, o.In, c.Hc, s);
            }
            return new PortTraffic(p.IfIndex, p.Fsp, p.Up, d is { } x ? Math.Round(x, 2) : null, u is { } y ? Math.Round(y, 2) : null,
                d is { } dd ? Math.Round(dd / down * 100, 1) : null, u is { } uu ? Math.Round(uu / up * 100, 1) : null);
        }).ToList();
        string? note = values.Count == 0 ? "OLT nie zwrócił liczników ruchu dla portów PON (IF-MIB ifHCInOctets/ifHCOutOctets)."
            : secs is null ? "Pierwszy odczyt – prędkości pojawią się po następnym." : null;
        return new TrafficView(now.ToString("HH:mm:ss"), secs is { } ss ? Math.Round(ss, 1) : null, poll, down, up, list, note);
    }
}
