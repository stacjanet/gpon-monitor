using GponMonitor.Config;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace GponMonitor.Alarms;

/// <summary>Wysyłka e-maili przez SMTP (MailKit).</summary>
public sealed class Mailer
{
    private readonly ConfigStore _cfg;

    public Mailer(ConfigStore cfg) => _cfg = cfg;

    public SmtpConfig Smtp => _cfg.CurrentValue.Alarms.Smtp;

    public async Task SendAsync(string subject, string body, CancellationToken ct)
    {
        var s = Smtp;
        if (!s.IsConfigured)
            throw new InvalidOperationException("SMTP nie jest skonfigurowany (Alarms.Smtp: Host, From, To).");
        var msg = new MimeMessage();
        msg.From.Add(MailboxAddress.Parse(s.From));
        foreach (var to in s.To.Where(t => !string.IsNullOrWhiteSpace(t))) msg.To.Add(MailboxAddress.Parse(to.Trim()));
        msg.Subject = string.IsNullOrWhiteSpace(s.SubjectPrefix) ? subject : $"{s.SubjectPrefix.Trim()} {subject}";
        msg.Body = new TextPart("plain") { Text = body };

        using var client = new SmtpClient { Timeout = Math.Max(5, s.TimeoutSeconds) * 1000 };
        var sec = s.Security?.Trim().ToLowerInvariant() switch
        {
            "none" => SecureSocketOptions.None,
            "sslonconnect" or "ssl" or "tls" => SecureSocketOptions.SslOnConnect,
            "auto" => SecureSocketOptions.Auto,
            _ => SecureSocketOptions.StartTls,
        };
        await client.ConnectAsync(s.Host, s.Port, sec, ct);
        if (!string.IsNullOrEmpty(s.Username))
            await client.AuthenticateAsync(s.Username, s.Password ?? "", ct);
        await client.SendAsync(msg, ct);
        await client.DisconnectAsync(true, ct);
    }
}
