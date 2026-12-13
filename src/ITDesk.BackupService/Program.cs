using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using ITDesk.BackupService;
using Microsoft.AspNetCore.Http.HttpResults;

// IT-Desk Backup-Dienst. Weboberfläche nur auf diesem Rechner: http://localhost:8765 (vom Arbeitsplatz per SSH-Tunnel:
// ssh -L 8765:localhost:8765 server). Anmelden: „--open“ erzeugt einen Link, der fünf Minuten und nur einmal gilt.
// Notweg: Zugangsschlüssel aus der Datei „token“ im Einstellungsordner („--token“).

if (args is ["--token"] or ["--open"])
{
    // Beides liest den Zugangsschlüssel, den nur root bzw. Administratoren lesen können.
    SettingsStore settings;
    try { settings = new SettingsStore(); }
    catch (UnauthorizedAccessException ex)
    {
        Console.Error.WriteLine(OperatingSystem.IsWindows()
            ? "Kein Zugriff: Bitte in einer Eingabeaufforderung „Als Administrator“ ausführen."
            : "Kein Zugriff: Bitte mit sudo ausführen.");
        Console.Error.WriteLine(ex.Message);
        Environment.Exit(1);
        return;
    }
    if (args is ["--token"]) { Console.WriteLine(settings.Token); return; }

    // Code hinter „#“: Er geht nie an den Server als Adresse und steht deshalb in keinem Protokoll.
    var webPort = settings.Snapshot().WebPort;
    var link = $"http://localhost:{webPort}/#code={new AccessGuard(settings.Token).NewLoginCode()}";
    Console.WriteLine("Anmeldelink (gilt 5 Minuten und nur einmal):");
    Console.WriteLine(link);
    var hasDesktop = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        || Environment.GetEnvironmentVariable("DISPLAY") is { Length: > 0 }
        || Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is { Length: > 0 };
    if (hasDesktop)
    {
        try { Process.Start(new ProcessStartInfo(link) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }
    else
    {
        Console.WriteLine();
        Console.WriteLine($"Vom Arbeitsplatz zuerst den Tunnel öffnen: ssh -L {webPort}:localhost:{webPort} <dieser Server>");
        Console.WriteLine("Dann den Link dort im Browser öffnen.");
    }
    return;
}

var store = new SettingsStore();
var builder = WebApplication.CreateSlimBuilder(args);
builder.Host.UseWindowsService(o => o.ServiceName = "ITDeskBackup");
builder.Host.UseSystemd();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, BackupJson.Default));
builder.Services.AddSingleton(store);
builder.Services.AddSingleton<BackupRunner>();
builder.Services.AddHostedService<Scheduler>();
var port = store.Snapshot().WebPort;
// Nur Loopback: Von außen ist die Oberfläche nicht erreichbar.
builder.WebHost.ConfigureKestrel(k =>
{
    k.Listen(System.Net.IPAddress.Loopback, port);
    k.Listen(System.Net.IPAddress.IPv6Loopback, port);
});

var app = builder.Build();
var guard = new AccessGuard(store.Token);
var version = typeof(BackupRunner).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";

app.Use(async (ctx, next) =>
{
    // Gegen DNS-Rebinding: nur Anfragen an localhost. Die Seite selbst ist ohne Schlüssel abrufbar, die API nicht.
    if (!AccessGuard.IsLocalHost(ctx.Request.Host.Value)) { ctx.Response.StatusCode = 421; return; }
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["X-Frame-Options"] = "DENY";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    ctx.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data:";
    // Anfragen der eigenen Seite tragen den Kopf „X-ITDesk-Request“. Ein fremdes Skript bekäme dafür eine
    // CORS-Vorabfrage, die der Dienst nie erlaubt. Dazu muss der Origin-Kopf, falls vorhanden, zu uns passen.
    var ownPage = ctx.Request.Headers.ContainsKey("X-ITDesk-Request")
        && AccessGuard.IsSameOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value);
    if (ctx.Request.Path.StartsWithSegments("/auth") && !ownPage)
    {
        ctx.Response.StatusCode = 403;
        return;
    }
    if (ctx.Request.Path.StartsWithSegments("/api")
        && !guard.IsAllowed(ctx.Request.Host.Value, ctx.Request.Headers["X-ITDesk-Token"])
        && !(ownPage && guard.IsValidSession(ctx.Request.Cookies[AccessGuard.SessionCookie])))
    {
        ctx.Response.StatusCode = 401;
        return;
    }
    await next();
});

// Anmelden mit Link-Code (aus „--open“) oder Zugangsschlüssel. Ergebnis: Sitzungs-Cookie für 12 Stunden.
app.MapPost("/auth/link", async Task<IResult> (HttpContext ctx) => SignIn(ctx, guard.RedeemLoginCode(await ReadText(ctx))));
app.MapPost("/auth/key", async Task<IResult> (HttpContext ctx) => SignIn(ctx, guard.LoginWithKey(await ReadText(ctx))));
app.MapPost("/auth/logout", (HttpContext ctx) =>
{
    ctx.Response.Cookies.Delete(AccessGuard.SessionCookie, new CookieOptions { Path = "/" });
    return Results.NoContent();
});

static async Task<string> ReadText(HttpContext ctx)
{
    using var reader = new StreamReader(ctx.Request.Body);
    var text = await reader.ReadToEndAsync(ctx.RequestAborted);
    return text.Length > 500 ? "" : text.Trim();
}

static IResult SignIn(HttpContext ctx, string? session)
{
    if (session is null) return Results.Unauthorized();
    ctx.Response.Cookies.Append(AccessGuard.SessionCookie, session, new CookieOptions
    {
        HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", MaxAge = AccessGuard.SessionLifetime, IsEssential = true,
    });
    return Results.NoContent();
}

app.MapGet("/", () => Resource("index.html", "text/html; charset=utf-8"));
app.MapGet("/logo.svg", () => Resource("logo.svg", "image/svg+xml"));
app.MapGet("/favicon.svg", () => Resource("favicon.svg", "image/svg+xml"));

static IResult Resource(string name, string type)
{
    using var s = typeof(BackupRunner).Assembly.GetManifestResourceStream(name)!;
    using var r = new StreamReader(s);
    return Results.Content(r.ReadToEnd(), type);
}

var api = app.MapGroup("/api");
api.MapGet("/state", (BackupRunner runner) =>
{
    var settings = store.Snapshot();
    var history = store.History();
    var jobs = settings.Jobs.Select(j => new JobView(j.ForDisplay(),
        j.Enabled ? BackupSchedule.NextRun(j.Times, DateTimeOffset.Now, TimeZoneInfo.Local) : null,
        history.FirstOrDefault(h => h.JobId == j.Id), runner.IsRunning(j.Id))).ToList();
    return TypedResults.Json(new StateView(version, Environment.MachineName, jobs, history.Take(50).ToList()), BackupJson.Default.StateView);
});
api.MapPost("/jobs", async (HttpRequest req) =>
{
    var job = await JsonSerializer.DeserializeAsync(req.Body, BackupJson.Default.BackupJob);
    if (job is null) return Results.BadRequest();
    return TypedResults.Json(store.Save(job), BackupJson.Default.SaveResult);
});
// Sicherungskonto einmalig mit dem Admin-Konto anlegen. Das Admin-Kennwort wird nur für diesen Aufruf benutzt.
api.MapPost("/account", async Task<IResult> (HttpRequest req, CancellationToken ct) =>
{
    var request = await JsonSerializer.DeserializeAsync(req.Body, BackupJson.Default.AccountRequest, ct);
    if (request is null) return Results.BadRequest();
    return TypedResults.Json(await BackupAccount.CreateAsync(request, ct), BackupJson.Default.AccountResult);
});
// Auftrag prüfen wie beim nächsten Lauf (Anmeldung, Rechte, Programme). Leeres Kennwort: das gespeicherte.
api.MapPost("/check", async Task<IResult> (HttpRequest req, CancellationToken ct) =>
{
    var job = await JsonSerializer.DeserializeAsync(req.Body, BackupJson.Default.BackupJob, ct);
    if (job is null) return Results.BadRequest();
    if (job.Id.Length > 0) BackupJob.MergeSecrets(job, store.Find(job.Id));
    return TypedResults.Json(await BackupAccount.CheckAsync(job, ct), BackupJson.Default.CheckResult);
});
api.MapDelete("/jobs/{id}", Results<NoContent, NotFound> (string id) => store.Delete(id) ? TypedResults.NoContent() : TypedResults.NotFound());
api.MapPost("/jobs/{id}/run", (string id, BackupRunner runner, IHostApplicationLifetime life) =>
{
    if (store.Find(id) is not { } job) return Results.NotFound();
    var next = job.Enabled ? BackupSchedule.NextRun(job.Times, DateTimeOffset.Now, TimeZoneInfo.Local) : null;
    _ = Task.Run(() => runner.RunAsync(id, next, life.ApplicationStopping));
    return Results.Accepted();
});

app.Run();

/// <summary>Startet fällige Aufträge. Prüft jede halbe Minute; ein Lauf je geplanter Uhrzeit.</summary>
internal sealed class Scheduler(SettingsStore store, BackupRunner runner) : BackgroundService
{
    // Nächster Lauf je Auftrag, samt der Uhrzeiten, aus denen er berechnet wurde (geänderte Uhrzeiten → neu berechnen).
    private readonly Dictionary<string, (DateTimeOffset Due, string Times)> _next = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = DateTimeOffset.Now;
            var jobs = store.Snapshot().Jobs.Where(j => j.Enabled).ToList();
            foreach (var id in _next.Keys.Except(jobs.Select(j => j.Id)).ToList()) _next.Remove(id);
            foreach (var job in jobs)
            {
                var times = string.Join(',', job.Times);
                if (!_next.TryGetValue(job.Id, out var planned) || planned.Times != times)
                {
                    if (BackupSchedule.NextRun(job.Times, now, TimeZoneInfo.Local) is { } first) _next[job.Id] = (first, times);
                    continue;
                }
                if (now < planned.Due) continue;
                var following = BackupSchedule.NextRun(job.Times, now, TimeZoneInfo.Local);
                if (following is { } f) _next[job.Id] = (f, times); else _next.Remove(job.Id);
                _ = Task.Run(() => runner.RunAsync(job.Id, following, stoppingToken), stoppingToken);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
