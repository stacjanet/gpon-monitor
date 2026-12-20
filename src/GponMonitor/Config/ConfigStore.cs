namespace GponMonitor.Config;

/// <summary>
/// Wczytuje devicesconfiguration.json i przeładowuje go po zmianie pliku.
/// Gdy nowa wersja pliku jest błędna (np. zdublowany klucz, brak przecinka), zostaje ostatnia poprawna
/// konfiguracja, a błąd jest logowany i pokazywany w interfejsie.
/// </summary>
public sealed class ConfigStore
{
    private readonly string _path;
    private readonly ILogger<ConfigStore> _log;
    private readonly object _lock = new();
    private DevicesConfiguration _current;
    private DateTime _mtime;
    private DateTime _nextCheck;
    private string? _error;

    public ConfigStore(IHostEnvironment env, ILogger<ConfigStore> log)
    {
        _path = Path.Combine(env.ContentRootPath, "devicesconfiguration.json");
        _log = log;
        // Przy starcie błędny plik ma zatrzymać aplikację z czytelnym komunikatem w journalctl.
        _current = Load(out _mtime);
        _log.LogInformation("Wczytano {Count} OLT z {Path}", _current.Olts.Count, _path);
    }

    private DevicesConfiguration Load(out DateTime mtime)
    {
        mtime = File.GetLastWriteTimeUtc(_path);
        var cfg = new ConfigurationBuilder().AddJsonFile(_path, optional: false, reloadOnChange: false).Build();
        var result = new DevicesConfiguration();
        cfg.Bind(result);
        var dup = result.Olts.GroupBy(o => o.Id, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (dup is not null) throw new InvalidDataException($"Id OLT '{dup.Key}' występuje więcej niż raz.");
        var noId = result.Olts.FirstOrDefault(o => string.IsNullOrWhiteSpace(o.Id) || string.IsNullOrWhiteSpace(o.Host));
        if (noId is not null) throw new InvalidDataException($"OLT '{noId.Name}' nie ma ustawionego Id albo Host.");
        return result;
    }

    public DevicesConfiguration CurrentValue
    {
        get
        {
            lock (_lock)
            {
                var now = DateTime.UtcNow;
                if (now < _nextCheck) return _current;
                _nextCheck = now.AddSeconds(2);
                DateTime mtime;
                try { mtime = File.GetLastWriteTimeUtc(_path); }
                catch (IOException) { return _current; }
                if (mtime == _mtime) return _current;
                try
                {
                    _current = Load(out _mtime);
                    _error = null;
                    _log.LogInformation("Przeładowano konfigurację: {Count} OLT", _current.Olts.Count);
                }
                catch (Exception ex)
                {
                    _mtime = mtime;
                    _error = "Błąd w devicesconfiguration.json – zmiany NIE zostały wczytane, działa poprzednia konfiguracja. "
                             + (ex.InnerException ?? ex).Message;
                    _log.LogError("{Error}", _error);
                }
                return _current;
            }
        }
    }

    /// <summary>null = ostatnia wersja pliku wczytana poprawnie.</summary>
    public string? Error
    {
        get { _ = CurrentValue; lock (_lock) return _error; }
    }
}
