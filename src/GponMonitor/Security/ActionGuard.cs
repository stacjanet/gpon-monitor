using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using GponMonitor.Config;
using Microsoft.Extensions.Options;

namespace GponMonitor.Security;

/// <summary>Sprawdzanie hasła do akcji, blokada po nieudanych próbach, dziennik akcji.</summary>
public sealed class ActionGuard
{
    private const int Iterations = 210_000;
    private readonly ConfigStore _cfg;
    private readonly ILogger<ActionGuard> _log;
    private readonly string _auditPath;
    private readonly ConcurrentDictionary<string, (int Fails, DateTimeOffset? LockedUntil)> _attempts = new();
    private readonly object _fileLock = new();

    public ActionGuard(ConfigStore cfg, ILogger<ActionGuard> log, IHostEnvironment env)
    {
        _cfg = cfg;
        _log = log;
        var dir = Path.Combine(env.ContentRootPath, "logs");
        Directory.CreateDirectory(dir);
        _auditPath = Path.Combine(dir, "actions.log");
    }

    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"PBKDF2-SHA256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool VerifyHash(string password, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "PBKDF2-SHA256" || !int.TryParse(parts[1], out var it)) return false;
        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, it, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException) { return false; }
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_cfg.CurrentValue.Security.ActionPasswordHash);

    /// <summary>Zwraca null gdy OK, w przeciwnym razie komunikat błędu.</summary>
    public string? Check(string? password, string clientKey)
    {
        var sec = _cfg.CurrentValue.Security;
        if (!IsConfigured) return "Hasło do akcji nie jest skonfigurowane (Security.ActionPasswordHash).";
        var now = DateTimeOffset.UtcNow;
        var st = _attempts.GetValueOrDefault(clientKey);
        if (st.LockedUntil is { } until && until > now)
            return $"Zbyt wiele błędnych prób. Spróbuj ponownie po {until.ToLocalTime():HH:mm}.";

        if (!string.IsNullOrEmpty(password) && VerifyHash(password, sec.ActionPasswordHash))
        {
            _attempts.TryRemove(clientKey, out _);
            return null;
        }
        var fails = (st.LockedUntil is not null ? 0 : st.Fails) + 1;
        DateTimeOffset? lockUntil = fails >= sec.MaxFailedAttempts ? now.AddMinutes(sec.LockoutMinutes) : null;
        _attempts[clientKey] = (lockUntil is null ? fails : 0, lockUntil);
        Audit(clientKey, "BŁĘDNE HASŁO", "");
        return lockUntil is null ? "Błędne hasło." : $"Błędne hasło. Akcje zablokowane na {sec.LockoutMinutes} min.";
    }

    public void Audit(string client, string action, string details)
    {
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}\t{client}\t{action}\t{details}";
        _log.LogInformation("AKCJA {Line}", line);
        lock (_fileLock)
        {
            File.AppendAllText(_auditPath, line + Environment.NewLine, new UTF8Encoding(false));
        }
    }
}
