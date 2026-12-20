using System.Collections.Concurrent;

namespace GponMonitor.Huawei;

/// <summary>
/// Cache z „pojedynczym lotem”: równoczesne prośby o ten sam klucz czekają na jedno zapytanie do OLT.
/// Błędy nie są zapamiętywane.
/// </summary>
public sealed class SharedCache
{
    private sealed record Entry(Task<object> Task, DateTimeOffset Started)
    {
        public DateTimeOffset? Finished { get; set; }
    }

    private readonly ConcurrentDictionary<string, Entry> _items = new();
    private readonly object _lock = new();

    /// <param name="ttl">Jak długo wynik jest aktualny.</param>
    /// <param name="force">Wymuś nowy odczyt, o ile poprzedni jest starszy niż <paramref name="minAge"/>.</param>
    public async Task<T> GetAsync<T>(string key, TimeSpan ttl, Func<Task<T>> factory,
        bool force = false, TimeSpan? minAge = null) where T : class
    {
        Entry entry;
        lock (_lock)
        {
            var now = DateTimeOffset.UtcNow;
            if (!_items.TryGetValue(key, out entry!) || !IsUsable(entry, now, ttl, force, minAge ?? TimeSpan.Zero))
            {
                // Wpis musi istnieć, zanim fabryka się skończy (może skończyć się od razu na innym wątku).
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Entry? created = null;
                var task = Run(factory, () => created!, start.Task);
                created = new Entry(task, now);
                entry = created;
                start.SetResult();
                _items[key] = entry;
            }
        }
        try
        {
            return (T)await entry.Task;
        }
        catch
        {
            _items.TryRemove(new KeyValuePair<string, Entry>(key, entry));
            throw;
        }
    }

    private static bool IsUsable(Entry e, DateTimeOffset now, TimeSpan ttl, bool force, TimeSpan minAge)
    {
        if (!e.Task.IsCompleted) return true;              // trwa odczyt – dołącz do niego
        if (e.Task.IsFaulted || e.Task.IsCanceled) return false;
        var age = now - (e.Finished ?? e.Started);
        if (force) return age < minAge;
        return age < ttl;
    }

    private static async Task<object> Run<T>(Func<Task<T>> factory, Func<Entry> self, Task start) where T : class
    {
        await start;
        await Task.Yield();
        var r = await factory();
        self().Finished = DateTimeOffset.UtcNow;
        return r;
    }

    public void Remove(string key) => _items.TryRemove(key, out _);

    public void RemovePrefix(string prefix)
    {
        foreach (var k in _items.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            _items.TryRemove(k, out _);
    }

    /// <summary>Wiek wyniku w sekundach (null gdy brak lub w trakcie odczytu).</summary>
    public int? AgeSeconds(string key) =>
        _items.TryGetValue(key, out var e) && e.Finished is { } f ? (int)(DateTimeOffset.UtcNow - f).TotalSeconds : null;
}
