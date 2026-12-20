using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using GponMonitor.Config;
using GponMonitor.Huawei;
using GponMonitor.Security;
using GponMonitor.Snmp;
using Microsoft.AspNetCore.HttpOverrides;

// Narzędzie: generowanie hasha hasła do akcji.
if (args.Length > 0 && args[0] == "--hash-password")
{
    var pwd = args.Length > 1 ? args[1] : ReadPassword();
    if (string.IsNullOrWhiteSpace(pwd) || pwd.Length < 8)
    {
        Console.Error.WriteLine("Hasło musi mieć co najmniej 8 znaków.");
        return 1;
    }
    Console.WriteLine(ActionGuard.HashPassword(pwd));
    return 0;
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<ConfigStore>();
builder.Services.AddSingleton<SharedCache>();
builder.Services.AddSingleton<SnmpDiagnostics>();
builder.Services.AddSingleton<ISnmpClient, SnmpClient>();
builder.Services.AddSingleton<HuaweiGponService>();
builder.Services.AddSingleton<RxPowerStore>();
builder.Services.AddSingleton<GponMonitor.History.HistoryStore>();
builder.Services.AddHostedService<GponMonitor.History.HistoryCollector>();
builder.Services.AddSingleton<ActionGuard>();
builder.Services.AddSingleton<GponMonitor.Alarms.AlarmStore>();
builder.Services.AddSingleton<GponMonitor.Alarms.Mailer>();
builder.Services.AddSingleton<GponMonitor.Alarms.AlarmMonitor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<GponMonitor.Alarms.AlarmMonitor>());
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Encoder = JavaScriptEncoder.Create(UnicodeRanges.All);
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
});
builder.Services.Configure<ForwardedHeadersOptions>(o =>
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto);

var app = builder.Build();
app.Services.GetRequiredService<ConfigStore>(); // błędny plik konfiguracji zatrzyma start z czytelnym komunikatem
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
    CrashLog.Write(app.Environment.ContentRootPath, "AWARIA PROCESU: " + e.ExceptionObject);
TaskScheduler.UnobservedTaskException += (_, e) =>
{
    CrashLog.Write(app.Environment.ContentRootPath, "Nieobsłużony wyjątek zadania: " + e.Exception);
    e.SetObserved();
};
app.Logger.LogInformation("GPON Monitor {Version} uruchomiony",
    typeof(Program).Assembly.GetName().Version?.ToString(3));
app.UseForwardedHeaders();

// Błędy jako JSON z polskim komunikatem.
app.Use(async (ctx, next) =>
{
    try { await next(); }
    catch (OltNotFoundException ex) { await Fail(ctx, 404, ex.Message); }
    catch (ActionRefusedException ex) { await Fail(ctx, 409, ex.Message); }
    catch (SnmpQueryException ex) { await Fail(ctx, 502, ex.Message); }
    catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Błąd obsługi {Path}", ctx.Request.Path);
        CrashLog.Write(app.Environment.ContentRootPath, $"{ctx.Request.Path}: {ex}");
        await Fail(ctx, 500, $"Błąd aplikacji: {ex.GetType().Name}: {ex.Message}");
    }
});

// Strona główna z wstawioną listą podstron „jak na komputerze” (sekcja Ui w devicesconfiguration.json).
// Dzięki temu viewport jest ustawiany w jednym miejscu, zanim cokolwiek się narysuje.
app.Use(async (ctx, next) =>
{
    var path = ctx.Request.Path.Value;
    if ((HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method)) &&
        (path == "/" || string.Equals(path, "/index.html", StringComparison.OrdinalIgnoreCase)))
    {
        var file = app.Environment.WebRootFileProvider.GetFileInfo("index.html");
        if (file.Exists && file.PhysicalPath is not null)
        {
            var ui = app.Services.GetRequiredService<ConfigStore>().CurrentValue.Ui;
            var json = JsonSerializer.Serialize(new
            {
                desktopPaths = ui.EffectiveDesktopPaths,
                desktopWidth = Math.Clamp(ui.DesktopWidth, 320, 4000),
            }).Replace("</", "<\\/");
            var html = await File.ReadAllTextAsync(file.PhysicalPath, ctx.RequestAborted);
            html = System.Text.RegularExpressions.Regex.Replace(html, @"/\*GPON_UI\*/.*?/\*GPON_UI\*/",
                _ => json, System.Text.RegularExpressions.RegexOptions.Singleline);
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache";
            if (HttpMethods.IsGet(ctx.Request.Method)) await ctx.Response.WriteAsync(html, ctx.RequestAborted);
            return;
        }
    }
    await next();
});

// Typy MIME dla PWA (manifest i service worker).
var contentTypes = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
contentTypes.Mappings[".webmanifest"] = "application/manifest+json";
contentTypes.Mappings[".js"] = "text/javascript";
// Przeglądarka ma zawsze sprawdzać, czy pliki interfejsu się nie zmieniły (po aktualizacji bez Ctrl+F5).
app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = contentTypes,
    OnPrepareResponse = c =>
    {
        c.Context.Response.Headers.CacheControl = "no-cache";
        if (c.File.Name == "sw.js") c.Context.Response.Headers["Service-Worker-Allowed"] = "/";
    },
});

var api = app.MapGroup("/api");

api.MapGet("/olts", (HuaweiGponService svc) => svc.ListOlts());

// Sprawdzenie, czy aplikacja widzi HTTPS (także za reverse proxy przez X-Forwarded-Proto).
api.MapGet("/pwa-check", (HttpContext ctx) => new
{
    scheme = ctx.Request.Scheme,
    secure = ctx.Request.IsHttps,
    host = ctx.Request.Host.Value,
    // UseForwardedHeaders po przyjęciu nagłówka od proxy przenosi pierwotny schemat do X-Original-Proto.
    forwardedProtoApplied = ctx.Request.Headers.ContainsKey("X-Original-Proto"),
    // Nagłówek nadal obecny = przyszedł od proxy spoza listy zaufanych (domyślnie tylko 127.0.0.1 / ::1).
    forwardedProtoIgnored = ctx.Request.Headers["X-Forwarded-Proto"].FirstOrDefault(),
    remoteIp = ctx.Connection.RemoteIpAddress?.ToString(),
});

api.MapGet("/config-status", (ConfigStore c) => new { error = c.Error });

api.MapGet("/settings", (ConfigStore cfg) => new
{
    ontCardRefreshSeconds = Math.Max(5, cfg.CurrentValue.Monitoring.OntCardRefreshSeconds),
    minListRefreshSeconds = cfg.CurrentValue.Monitoring.MinListRefreshSeconds,
});

api.MapGet("/olts/{id}/status", (string id, HuaweiGponService svc, CancellationToken ct) =>
    svc.GetOltStatusAsync(svc.GetOlt(id), ct));

api.MapGet("/olts/{id}/health", (string id, bool? refresh, HuaweiGponService svc, CancellationToken ct) =>
    svc.GetOltHealthAsync(svc.GetOlt(id), refresh == true, ct));

api.MapGet("/olts/{id}/traffic", (string id, HuaweiGponService svc, CancellationToken ct) =>
    svc.GetPortTrafficAsync(svc.GetOlt(id), ct));

api.MapGet("/olts/{id}/health/history", (string id, string kind, string key, int? days, HuaweiGponService svc,
    GponMonitor.History.HistoryStore h, ConfigStore cfg) =>
{
    var olt = svc.GetOlt(id);
    if (kind is not ("board" or "sfp")) return Results.Json(new { error = "Nieznany rodzaj (board / sfp)." }, statusCode: 400);
    var c = cfg.CurrentValue;
    return Results.Json(new
    {
        enabled = c.Monitoring.TempHistoryEnabled,
        intervalMinutes = c.Monitoring.TempHistoryMinutes,
        warnC = c.Alarms.TempWarnC,
        alarmC = c.Alarms.TempAlarmC,
        points = h.GetTemperatures(olt.Id, kind, key, days ?? 7).Select(p => new { t = p.T, v = p.Temp }),
    });
});

api.MapGet("/olts/{id}/ports", (string id, HuaweiGponService svc, CancellationToken ct) =>
    svc.GetPonPortsAsync(svc.GetOlt(id), ct));

api.MapGet("/olts/{id}/autofind", (string id, long? ifIndex, HuaweiGponService svc, CancellationToken ct) =>
    svc.GetAutofindAsync(svc.GetOlt(id), ifIndex, ct));

api.MapGet("/olts/{id}/diag", (string id, HuaweiGponService svc, SnmpDiagnostics diag) =>
{
    var olt = svc.GetOlt(id);
    return new
    {
        settings = new { olt.TimeoutMs, olt.Retries, olt.MaxRepetitions, olt.MaxConcurrentRequests },
        operations = diag.Recent(olt.Id),
    };
});

api.MapGet("/olts/{id}/onts", (string id, bool? refresh, HuaweiGponService svc, CancellationToken ct) =>
    svc.GetOntListViewAsync(svc.GetOlt(id), refresh == true, ct));

api.MapGet("/olts/{id}/onts/{ifIndex:long}/{ontId:int}/history",
    (string id, long ifIndex, int ontId, int? days, HuaweiGponService svc, GponMonitor.History.HistoryStore h, ConfigStore cfg) =>
    {
        var olt = svc.GetOlt(id);
        var mon = cfg.CurrentValue.Monitoring;
        return new
        {
            enabled = mon.HistoryEnabled,
            rxLow = mon.RxLowDbm,
            oltRxLow = mon.OltRxLowDbm,
            rxHigh = mon.RxHighDbm,
            points = h.GetHistory(olt.Id, ifIndex, ontId, days ?? 7),
        };
    });

api.MapGet("/olts/{id}/drops", async (string id, double? threshold, int? days, HuaweiGponService svc,
    GponMonitor.History.HistoryStore h, ConfigStore cfg, CancellationToken ct) =>
{
    var olt = svc.GetOlt(id);
    var mon = cfg.CurrentValue.Monitoring;
    var thr = threshold ?? mon.DropThresholdDb;
    var bd = days ?? mon.DropBaselineDays;
    var (at, drops) = h.GetDrops(olt.Id, thr, bd);
    IReadOnlyList<OntListItem> onts = Array.Empty<OntListItem>();
    try { onts = await svc.GetOntListAsync(olt, false, ct); } catch (SnmpQueryException) { }
    var byKey = onts.ToDictionary(o => (o.IfIndex, o.OntId));
    var ports = (await svc.GetPonPortsAsync(olt, ct)).ToDictionary(p => p.IfIndex);
    return new
    {
        enabled = mon.HistoryEnabled,
        threshold = thr,
        baselineDays = bd,
        latestAt = at?.ToString("yyyy-MM-dd HH:mm"),
        items = drops.Select(d =>
        {
            byKey.TryGetValue((d.IfIndex, d.OntId), out var o);
            return new
            {
                d.IfIndex, d.OntId,
                fsp = o?.Fsp ?? (ports.TryGetValue(d.IfIndex, out var p) ? p.Fsp : d.IfIndex.ToString()),
                sn = o?.Sn, description = o?.Description, status = o?.Status,
                d.Baseline, d.Current, d.Drop, d.Samples,
            };
        }),
    };
});

api.MapGet("/olts/{id}/rx", (string id, HuaweiGponService svc) => svc.GetRxView(svc.GetOlt(id)));

api.MapGet("/olts/{id}/onts/{ifIndex:long}/{ontId:int}",
    (string id, long ifIndex, int ontId, HuaweiGponService svc, CancellationToken ct) =>
        svc.GetOntDetailsAsync(svc.GetOlt(id), ifIndex, ontId, ct));

api.MapPost("/olts/{id}/onts/{ifIndex:long}/{ontId:int}/reset",
    async (string id, long ifIndex, int ontId, ResetRequest req, HttpContext ctx, HuaweiGponService svc,
        ActionGuard guard, CancellationToken ct) =>
    {
        var olt = svc.GetOlt(id);
        if (string.IsNullOrWhiteSpace(olt.WriteCommunity)) return ActionsDisabled(olt);
        var client = ClientKey(ctx);
        if (guard.Check(req.Password, client) is { } err) return Results.Json(new { error = err }, statusCode: 403);
        if (string.IsNullOrWhiteSpace(req.Sn)) return Results.Json(new { error = "Brak SN ONT." }, statusCode: 400);
        try
        {
            await svc.ResetOntAsync(olt, ifIndex, ontId, req.Sn, ct);
            guard.Audit(client, "RESET ONT", $"{olt.Name} ifIndex={ifIndex} ont={ontId} sn={req.Sn} OK");
            return Results.Json(new { message = $"Wysłano polecenie restartu ONT {req.Sn}." });
        }
        catch (Exception ex) when (ex is SnmpQueryException or ActionRefusedException)
        {
            guard.Audit(client, "RESET ONT", $"{olt.Name} ifIndex={ifIndex} ont={ontId} sn={req.Sn} BŁĄD: {ex.Message}");
            throw;
        }
    });

api.MapGet("/olts/{id}/unused", async (string id, int? days, bool? refresh, HuaweiGponService svc, ConfigStore cfg,
    CancellationToken ct) =>
{
    var olt = svc.GetOlt(id);
    var d = days ?? cfg.CurrentValue.Monitoring.UnusedOntDays;
    if (d < 1) d = 1;
    var unused = await svc.GetUnusedOntsAsync(olt, d, refresh == true, ct);
    Dictionary<(int, int, int, int), List<ServicePortInfo>>? srv = null;
    string? srvError = null;
    try { srv = await svc.GetServicePortsAsync(olt, refresh == true, ct); }
    catch (SnmpQueryException ex) { srvError = ex.Message; }
    var ports = (await svc.GetPonPortsAsync(olt, ct)).ToDictionary(p => p.IfIndex);
    return new
    {
        days = d,
        servicePortsError = srvError,
        items = unused.Select(u =>
        {
            int? count = null;
            if (srv is not null && ports.TryGetValue(u.IfIndex, out var p))
                count = srv.TryGetValue((p.Frame, p.Slot, p.Port, u.OntId), out var l) ? l.Count : 0;
            return new { ont = u, servicePorts = count };
        }),
    };
});

api.MapPost("/olts/{id}/onts/delete", async (string id, DeleteRequest req, HttpContext ctx,
    HuaweiGponService svc, ActionGuard guard, CancellationToken ct) =>
{
    var olt = svc.GetOlt(id);
    if (string.IsNullOrWhiteSpace(olt.WriteCommunity)) return ActionsDisabled(olt);
    var client = ClientKey(ctx);
    if (guard.Check(req.Password, client) is { } err) return Results.Json(new { error = err }, statusCode: 403);
    if (!string.Equals(req.Confirm?.Trim(), "USUŃ", StringComparison.Ordinal))
        return Results.Json(new { error = "Wpisz USUŃ, aby potwierdzić kasowanie." }, statusCode: 400);
    if (req.Items is null || req.Items.Count == 0)
        return Results.Json(new { error = "Nie wybrano żadnego ONT." }, statusCode: 400);
    if (req.Items.Count > 200)
        return Results.Json(new { error = "Jednorazowo można skasować maksymalnie 200 ONT." }, statusCode: 400);

    var results = await svc.DeleteOntsAsync(olt,
        req.Items.Select(i => (i.IfIndex, i.OntId, i.Sn ?? "")).ToList(), ct);
    foreach (var r in results)
        guard.Audit(client, "KASOWANIE ONT",
            $"{olt.Name} {r.Fsp} ont={r.OntId} sn={r.Sn} " +
            (r.Ok ? $"OK (service-porty: {r.ServicePortsRemoved})" : $"BŁĄD: {r.Error}"));
    return Results.Json(new { results });
});

api.MapPost("/olts/{id}/onts/{ifIndex:long}/{ontId:int}/delete",
    async (string id, long ifIndex, int ontId, DeleteOneRequest req, HttpContext ctx, HuaweiGponService svc,
        ActionGuard guard, CancellationToken ct) =>
    {
        var olt = svc.GetOlt(id);
        if (string.IsNullOrWhiteSpace(olt.WriteCommunity)) return ActionsDisabled(olt);
        var client = ClientKey(ctx);
        if (guard.Check(req.Password, client) is { } err) return Results.Json(new { error = err }, statusCode: 403);
        if (!string.Equals(req.Confirm?.Trim(), "USUŃ", StringComparison.Ordinal))
            return Results.Json(new { error = "Wpisz USUŃ, aby potwierdzić kasowanie." }, statusCode: 400);
        if (string.IsNullOrWhiteSpace(req.Sn)) return Results.Json(new { error = "Brak SN ONT." }, statusCode: 400);
        var r = (await svc.DeleteOntsAsync(olt, new[] { (ifIndex, ontId, req.Sn) }, ct, allowOnline: true))[0];
        guard.Audit(client, "KASOWANIE ONT (karta)",
            $"{olt.Name} {r.Fsp} ont={r.OntId} sn={r.Sn} " +
            (r.Ok ? $"OK (service-porty: {r.ServicePortsRemoved})" : $"BŁĄD: {r.Error}"));
        return r.Ok
            ? Results.Json(new { message = $"Usunięto ONT {r.Sn} ({r.Fsp} ONT {r.OntId}) i {r.ServicePortsRemoved} service-port(y)." })
            : Results.Json(new { error = $"Nie usunięto ONT: {r.Error}" + (r.ServicePortsRemoved > 0 ? $" (usunięte service-porty: {r.ServicePortsRemoved})" : "") }, statusCode: 409);
    });

// ---------------------------------------------------------------- rejestracja ONT (autofind)

api.MapGet("/olts/{id}/register/options", (string id, long ifIndex, string? sn, HuaweiGponService svc, CancellationToken ct) =>
    svc.GetRegisterOptionsAsync(svc.GetOlt(id), ifIndex, sn, ct));

api.MapGet("/olts/{id}/register/model", (string id, long ifIndex, int ontId, HuaweiGponService svc, CancellationToken ct) =>
    svc.GetRegisterModelAsync(svc.GetOlt(id), ifIndex, ontId, ct));

api.MapPost("/olts/{id}/register", async (string id, RegisterRequest req, HttpContext ctx,
    HuaweiGponService svc, ActionGuard guard, CancellationToken ct) =>
{
    var olt = svc.GetOlt(id);
    if (string.IsNullOrWhiteSpace(olt.WriteCommunity)) return ActionsDisabled(olt);
    var client = ClientKey(ctx);
    if (!req.DryRun && guard.Check(req.Password, client) is { } err) return Results.Json(new { error = err }, statusCode: 403);
    var r = await svc.RegisterOntAsync(olt, req, ct);
    if (!req.DryRun)
    {
        guard.Audit(client, "REJESTRACJA ONT",
            $"{olt.Name} {r.Fsp} ont={r.OntId} sn={r.Sn} line={req.LineProfile} srv={req.SrvProfile} " +
            $"wzór={req.ModelFrom} opis={req.Description} " + (r.Ok ? "OK" : "BŁĄD: " + r.Error));
        foreach (var st in r.Steps)
            guard.Audit(client, "REJESTRACJA ONT krok",
                $"{olt.Name} {r.Sn}: {st.Title} → {(st.Ok == true ? "OK" : "BŁĄD: " + st.Error)} | {string.Join("; ", st.Sets)}");
    }
    return Results.Json(r);
});

// ---------------------------------------------------------------- alarmy (awarie masowe)

object AlarmView(GponMonitor.Alarms.AlarmRecord r) => new
{
    r.Id, r.Olt, r.OltName, r.Kind, r.IfIndex, r.Fsp,
    started = r.Started.ToString("yyyy-MM-dd HH:mm"),
    ended = r.Ended?.ToString("yyyy-MM-dd HH:mm"),
    duration = GponMonitor.Alarms.AlarmMonitor.Duration((r.Ended ?? DateTimeOffset.Now) - r.Started),
    r.Total, r.Down, r.MaxDown, r.Power, r.Onts, r.Mail, r.Note,
};

api.MapGet("/alarms/summary", (GponMonitor.Alarms.AlarmStore store) =>
{
    var active = store.Active();
    return new { active = active.Count, onts = active.Sum(a => a.Onts.Count(o => !o.Back)) };
});

api.MapGet("/alarms", (int? days, GponMonitor.Alarms.AlarmStore store, GponMonitor.Alarms.AlarmMonitor mon,
    ConfigStore cfg) =>
{
    var a = cfg.CurrentValue.Alarms;
    return new
    {
        enabled = a.Enabled,
        settings = new
        {
            checkIntervalSeconds = Math.Max(30, a.CheckIntervalSeconds), a.WindowMinutes, a.MinOnts, a.MinPercent,
            a.ClearPercent, a.OltUnreachableChecks, ignoreDownCauses = a.IgnoredCauses, a.NotifyRecovery,
        },
        mail = new
        {
            configured = a.Smtp.IsConfigured, host = a.Smtp.Host, port = a.Smtp.Port,
            to = a.Smtp.To.Where(t => !string.IsNullOrWhiteSpace(t)),
        },
        olts = mon.Status(),
        active = store.Active().Select(AlarmView),
        history = store.Recent(days ?? 30).Select(AlarmView),
    };
});

api.MapPost("/alarms/test-mail", async (ResetRequest req, HttpContext ctx, ActionGuard guard,
    GponMonitor.Alarms.Mailer mailer, CancellationToken ct) =>
{
    var client = ClientKey(ctx);
    if (guard.Check(req.Password, client) is { } err) return Results.Json(new { error = err }, statusCode: 403);
    try
    {
        await mailer.SendAsync("Test powiadomień",
            $"To jest testowa wiadomość z GPON Monitor ({DateTimeOffset.Now:yyyy-MM-dd HH:mm}).\n" +
            "Jeśli ją widzisz, powiadomienia o awariach masowych będą docierać na ten adres.\n", ct);
        guard.Audit(client, "TEST E-MAIL", "OK");
        return Results.Json(new { message = "Wysłano testowy e-mail na: " + string.Join(", ", mailer.Smtp.To) });
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        guard.Audit(client, "TEST E-MAIL", "BŁĄD: " + ex.Message);
        return Results.Json(new { error = "Nie udało się wysłać: " + ex.Message }, statusCode: 502);
    }
});

app.Run();
return 0;

static IResult ActionsDisabled(OltConfig olt) =>
    Results.Json(new { error = $"Akcje dla {olt.Name} są wyłączone (brak WriteCommunity)." }, statusCode: 403);

static string ClientKey(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString() ?? "nieznany";

static async Task Fail(HttpContext ctx, int status, string message)
{
    if (ctx.Response.HasStarted) return;
    ctx.Response.StatusCode = status;
    await ctx.Response.WriteAsJsonAsync(new { error = message });
}

static string ReadPassword()
{
    Console.Write("Podaj hasło do akcji: ");
    var sb = new System.Text.StringBuilder();
    while (true)
    {
        var k = Console.ReadKey(intercept: true);
        if (k.Key == ConsoleKey.Enter) break;
        if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; continue; }
        sb.Append(k.KeyChar);
    }
    Console.WriteLine();
    return sb.ToString();
}

static class CrashLog
{
    private static readonly object Lock = new();
    public static void Write(string root, string text)
    {
        try
        {
            lock (Lock)
            {
                var dir = Path.Combine(root, "logs");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "crash.log"),
                    $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}\t{text}{Environment.NewLine}");
            }
        }
        catch { /* nic więcej nie da się zrobić */ }
    }
}

public sealed record ResetRequest(string? Password, string? Sn);
public sealed record DeleteItem(long IfIndex, int OntId, string? Sn);
public sealed record DeleteOneRequest(string? Password, string? Confirm, string? Sn);
public sealed record DeleteRequest(string? Password, string? Confirm, List<DeleteItem>? Items);
