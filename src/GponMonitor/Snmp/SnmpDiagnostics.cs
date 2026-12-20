using System.Collections.Concurrent;
using System.Text;

namespace GponMonitor.Snmp;

public sealed record SnmpOperation(
    DateTimeOffset At, string Olt, string Kind, string Target, int Rows, int Pdus, long Ms, long SlowestPduMs,
    long QueueMs, string? Error);

/// <summary>
/// Zapis czasów zapytań SNMP: ostatnie operacje w pamięci (zakładka Diagnostyka),
/// dziennik aplikacji (journalctl) i plik logs/snmp.log (rotowany przy 5 MB).
/// </summary>
public sealed class SnmpDiagnostics
{
    private const int Keep = 300;
    private const long MaxFileBytes = 5 * 1024 * 1024;
    private readonly ConcurrentDictionary<string, ConcurrentQueue<SnmpOperation>> _ops = new();
    private readonly ILogger<SnmpDiagnostics> _log;
    private readonly string _file;
    private readonly object _fileLock = new();

    public SnmpDiagnostics(ILogger<SnmpDiagnostics> log, IHostEnvironment env)
    {
        _log = log;
        var dir = Path.Combine(env.ContentRootPath, "logs");
        Directory.CreateDirectory(dir);
        _file = Path.Combine(dir, "snmp.log");
    }

    public void Record(SnmpOperation op)
    {
        var q = _ops.GetOrAdd(op.Olt, _ => new ConcurrentQueue<SnmpOperation>());
        q.Enqueue(op);
        while (q.Count > Keep && q.TryDequeue(out _)) { }

        var msg = op.Error is null
            ? $"{op.Olt}\t{op.Kind}\t{op.Target}\twiersze={op.Rows}\tpdu={op.Pdus}\tczas={op.Ms}ms\tnajwolniejsze_pdu={op.SlowestPduMs}ms\tkolejka={op.QueueMs}ms"
            : $"{op.Olt}\t{op.Kind}\t{op.Target}\tBŁĄD po {op.Ms}ms: {op.Error}";
        if (op.Error is not null) _log.LogWarning("SNMP {Msg}", msg);
        else if (op.Ms >= 3000) _log.LogInformation("SNMP {Msg}", msg);
        else _log.LogDebug("SNMP {Msg}", msg);

        lock (_fileLock)
        {
            try
            {
                var fi = new FileInfo(_file);
                if (fi.Exists && fi.Length > MaxFileBytes) File.Move(_file, _file + ".1", overwrite: true);
                File.AppendAllText(_file, $"{op.At:yyyy-MM-dd HH:mm:ss.fff}\t{msg}{Environment.NewLine}", new UTF8Encoding(false));
            }
            catch (IOException) { /* log nie może zatrzymać monitoringu */ }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Zapis operacji złożonej (np. cała lista ONT) – bez liczenia PDU.</summary>
    public void RecordTotal(string olt, string what, int rows, long ms, string? error = null) =>
        Record(new SnmpOperation(DateTimeOffset.Now, olt, "RAZEM", what, rows, 0, ms, 0, 0, error));

    public IReadOnlyList<SnmpOperation> Recent(string olt) =>
        _ops.TryGetValue(olt, out var q) ? q.Reverse().ToList() : Array.Empty<SnmpOperation>();
}
