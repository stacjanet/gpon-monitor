using System.Net;
using System.Net.Sockets;
using GponMonitor.Config;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using GponMonitor.Huawei;

namespace GponMonitor.Snmp;

public sealed class SnmpQueryException : Exception
{
    public SnmpQueryException(string message, Exception? inner = null, bool isTimeout = false) : base(message, inner)
        => IsTimeout = isTimeout;

    public bool IsTimeout { get; }
}

public interface ISnmpClient
{
    Task<IReadOnlyList<Variable>> GetAsync(OltConfig olt, IEnumerable<string> oids, CancellationToken ct = default);
    Task<IReadOnlyList<Variable>> WalkAsync(OltConfig olt, string rootOid, CancellationToken ct = default);
    Task SetAsync(OltConfig olt, IEnumerable<Variable> variables, CancellationToken ct = default);
}

/// <summary>Klient SNMP v2c (GET, GETBULK walk, SET) z timeoutem i ponowieniami.</summary>
public sealed class SnmpClient : ISnmpClient
{
    private static int _requestId = Environment.TickCount & 0x3FFFFFFF;
    private readonly ILogger<SnmpClient> _log;
    private readonly SnmpDiagnostics _diag;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (int Max, SemaphoreSlim Sem)> _limits = new();

    public SnmpClient(ILogger<SnmpClient> log, SnmpDiagnostics diag)
    {
        _log = log;
        _diag = diag;
    }

    /// <summary>Statystyka bieżącej operacji (GET / WALK / SET).</summary>
    private sealed class OpStats
    {
        public int Pdus;
        public long SlowestMs;
        public long QueueMs;
        public int Shrinks;
    }

    private static int NextId() => Interlocked.Increment(ref _requestId) & 0x7FFFFFFF;

    private static async Task<IPEndPoint> ResolveAsync(OltConfig olt, CancellationToken ct)
    {
        if (IPAddress.TryParse(olt.Host, out var ip)) return new IPEndPoint(ip, olt.SnmpPort);
        var addrs = await Dns.GetHostAddressesAsync(olt.Host, ct);
        var v4 = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addrs.First();
        return new IPEndPoint(v4, olt.SnmpPort);
    }

    private SemaphoreSlim LimitFor(OltConfig olt)
    {
        var max = Math.Clamp(olt.MaxConcurrentRequests, 1, 16);
        var key = $"{olt.Host}:{olt.SnmpPort}";
        var entry = _limits.AddOrUpdate(key, _ => (max, new SemaphoreSlim(max, max)),
            (_, old) => old.Max == max ? old : (max, new SemaphoreSlim(max, max)));
        return entry.Sem;
    }

    private async Task<ISnmpMessage> SendAsync(OltConfig olt, Func<ISnmpMessage> build, CancellationToken ct,
        OpStats stats, bool allowRetry = true)
    {
        var sem = LimitFor(olt);
        var wait = System.Diagnostics.Stopwatch.StartNew();
        await sem.WaitAsync(ct);
        stats.QueueMs += wait.ElapsedMilliseconds;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try { return await SendCoreAsync(olt, build, ct, allowRetry); }
        finally
        {
            sem.Release();
            stats.Pdus++;
            stats.SlowestMs = Math.Max(stats.SlowestMs, sw.ElapsedMilliseconds);
        }
    }

    private async Task<T> Measure<T>(OltConfig olt, string kind, string target, Func<OpStats, Task<T>> body,
        Func<T, int> rows)
    {
        var stats = new OpStats();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var r = await body(stats);
            if (stats.Shrinks > 0) target += $" (timeout – porcja GETBULK zmniejszona {stats.Shrinks}×)";
            _diag.Record(new SnmpOperation(DateTimeOffset.Now, olt.Id, kind, target, rows(r), stats.Pdus,
                sw.ElapsedMilliseconds, stats.SlowestMs, stats.QueueMs, null));
            return r;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _diag.Record(new SnmpOperation(DateTimeOffset.Now, olt.Id, kind, target, 0, stats.Pdus,
                sw.ElapsedMilliseconds, stats.SlowestMs, stats.QueueMs, ex.Message));
            throw;
        }
    }

    private static string Short(string oid) => HuaweiOidNames.Name(oid);

    private async Task<ISnmpMessage> SendCoreAsync(OltConfig olt, Func<ISnmpMessage> build, CancellationToken ct, bool allowRetry)
    {
        var ep = await ResolveAsync(olt, ct);
        Exception? last = null;
        for (var attempt = 0; attempt <= (allowRetry ? Math.Max(0, olt.Retries) : 0); attempt++)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(olt.TimeoutMs);
            try
            {
                var msg = build();
                var resp = await msg.GetResponseAsync(ep, cts.Token);
                var pdu = resp.Pdu();
                var err = pdu.ErrorStatus.ToInt32();
                if (err != 0)
                {
                    throw new SnmpQueryException($"OLT {olt.Name} zwrócił błąd SNMP {(ErrorCode)err} (indeks {pdu.ErrorIndex.ToInt32()})");
                }
                return resp;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                last = new SnmpQueryException($"Brak odpowiedzi SNMP z {olt.Name} ({olt.Host}) w ciągu {olt.TimeoutMs} ms", isTimeout: true);
                _log.LogDebug("SNMP timeout {Host} attempt {Attempt}", olt.Host, attempt);
            }
            catch (SnmpQueryException) { throw; }
            catch (Exception ex) when (ex is not SnmpQueryException)
            {
                last = new SnmpQueryException($"Błąd komunikacji SNMP z {olt.Name}: {ex.Message}", ex);
            }
        }
        throw last ?? new SnmpQueryException("Nieznany błąd SNMP");
    }

    public Task<IReadOnlyList<Variable>> GetAsync(OltConfig olt, IEnumerable<string> oids, CancellationToken ct = default)
    {
        var list = oids.ToList();
        return Measure(olt, "GET", list.Count == 1 ? Short(list[0]) : $"{list.Count} zmiennych",
            st => GetCoreAsync(olt, list, st, ct), r => r.Count);
    }

    private async Task<IReadOnlyList<Variable>> GetCoreAsync(OltConfig olt, List<string> oids, OpStats st, CancellationToken ct)
    {
        var all = oids.Select(o => new Variable(new ObjectIdentifier(o))).ToList();
        var result = new List<Variable>(all.Count);
        // Huawei nie lubi zbyt dużych PDU – dzielimy po 20 zmiennych.
        foreach (var chunk in all.Chunk(20))
        {
            var resp = await SendAsync(olt, () => new GetRequestMessage(NextId(), VersionCode.V2,
                new OctetString(olt.ReadCommunity), chunk.ToList()), ct, st);
            result.AddRange(resp.Pdu().Variables);
        }
        return result;
    }

    public Task<IReadOnlyList<Variable>> WalkAsync(OltConfig olt, string rootOid, CancellationToken ct = default) =>
        Measure(olt, "WALK", Short(rootOid), st => WalkCoreAsync(olt, rootOid, st, ct), r => r.Count);

    private async Task<IReadOnlyList<Variable>> WalkCoreAsync(OltConfig olt, string rootOid, OpStats st, CancellationToken ct)
    {
        var root = new ObjectIdentifier(rootOid);
        var rootPrefix = rootOid.TrimStart('.') + ".";
        var result = new List<Variable>();
        var current = root;
        var guard = 0;
        var rep = Math.Clamp(olt.MaxRepetitions, 1, 100);
        while (true)
        {
            if (++guard > 50_000 || result.Count > 500_000)
                throw new SnmpQueryException($"Walk {Short(rootOid)} na {olt.Name} przerwany: zbyt wiele danych ({result.Count} wierszy).");
            var start = current;
            ISnmpMessage resp;
            try
            {
                var r = rep;
                resp = await SendAsync(olt, () => new GetBulkRequestMessage(NextId(), VersionCode.V2,
                    new OctetString(olt.ReadCommunity), 0, r, new List<Variable> { new(start) }), ct, st);
            }
            catch (SnmpQueryException ex) when (ex.IsTimeout && rep > 5 && st.Shrinks < 2)
            {
                // Wolny agent SNMP (np. starsze MA56xx) nie zdąża z dużym GETBULK – zmniejsz porcję i spróbuj dalej.
                rep = Math.Max(5, rep / 2);
                st.Shrinks++;
                continue;
            }
            var vars = resp.Pdu().Variables;
            if (vars.Count == 0) break;
            var done = false;
            foreach (var v in vars)
            {
                var t = v.Data.TypeCode;
                if (t is SnmpType.EndOfMibView or SnmpType.NoSuchObject or SnmpType.NoSuchInstance ||
                    !v.Id.ToString().StartsWith(rootPrefix, StringComparison.Ordinal))
                {
                    done = true;
                    break;
                }
                // Niektóre firmware potrafią zwrócić OID nie większy od poprzedniego – bez tej kontroli walk kręciłby się w kółko.
                if (v.Id.CompareTo(current) <= 0)
                    throw new SnmpQueryException($"OLT {olt.Name} zwrócił OID poza kolejnością w {Short(rootOid)} ({v.Id} po {current}).");
                result.Add(v);
                current = v.Id;
            }
            if (done) break;
        }
        return result;
    }

    public async Task SetAsync(OltConfig olt, IEnumerable<Variable> variables, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(olt.WriteCommunity))
            throw new SnmpQueryException($"Dla OLT {olt.Name} nie skonfigurowano WriteCommunity – akcje są wyłączone.");
        var list = variables.ToList();
        await Measure(olt, "SET", string.Join(", ", list.Select(v => Short(v.Id.ToString()) + "=" + v.Data)), async st =>
        {
            await SendAsync(olt, () => new SetRequestMessage(NextId(), VersionCode.V2,
                new OctetString(olt.WriteCommunity!), list), ct, st, allowRetry: false);
            return true;
        }, _ => list.Count);
    }
}
