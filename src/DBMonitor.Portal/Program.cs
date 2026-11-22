using System.Security.Claims;
using System.Text.Json;
using System.Threading.RateLimiting;
using DBMonitor.Portal;
using DBMonitor.Contracts;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.RateLimiting;
using DBMonitor.Licensing;

var settingsFile = Environment.GetEnvironmentVariable("DBMONITOR_PORTAL_CONFIG") ?? "portal.json";
var settings = JsonSerializer.Deserialize<PortalSettings>(File.ReadAllText(settingsFile), new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? throw new ArgumentException("Missing portal configuration.");
settings.Validate();
Directory.CreateDirectory(settings.StateDirectory);
if(args.Contains("--initialize-license")){settings.Licensing.Initialize();Console.WriteLine("Offline product trial initialized for one calendar month.");return;}
if(args.Contains("--initialize-access")){AccessStore.Initialize(settings);Console.WriteLine("Access database initialized. Existing administrator password retained.");return;}
if(args.Contains("--recover-access")){
    var at=Array.IndexOf(args,"--recover-access");if(at+1>=args.Length)throw new ArgumentException("请指定要恢复的本地登录名。");
    var protection=DataProtectionProvider.Create(new DirectoryInfo(settings.StateDirectory),o=>o.SetApplicationName("DBMonitor.Portal"));
    var path=Path.Combine(settings.StateDirectory,"recovery-link.json");
    var options=new FileStreamOptions{Mode=FileMode.CreateNew,Access=FileAccess.Write,Share=FileShare.None};
    if(!OperatingSystem.IsWindows())options.UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite;
    using var output=new FileStream(path,options);
    var recovery=new AccessStore(settings,protection).Recover(args[at+1],args.Contains("--reset-mfa"));
    JsonSerializer.Serialize(output,recovery);output.Flush(true);Console.WriteLine("Recovery token saved to the protected state directory: recovery-link.json");return;
}
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory, WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot") });
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 16384);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton<AccessStore>();
var diagnosticLog=new DiagnosticLog(Path.Combine(settings.StateDirectory,"logs"),"portal",central:settings.Control is null?null:e=>settings.Control.AddDiagnostics([e]));
builder.Services.AddSingleton(diagnosticLog);
builder.Services.AddSingleton<SnapshotStore>();
builder.Services.AddSingleton<AlertStore>();
builder.Services.AddSingleton(new DBMonitor.Infrastructure.DatabaseEventStore(settings.ControlDatabasePath??Path.Combine(settings.StateDirectory,"database-events.db")));
builder.Services.AddSingleton<IncidentDiagnostics>();
builder.Services.AddHostedService<IncidentDiagnosisWorker>();
builder.Services.AddHostedService<BackupWorker>();
builder.Services.AddSingleton<AlertSource>();
builder.Services.AddSingleton<AlertEngine>();
builder.Services.AddSingleton<NotificationTransport>();
builder.Services.AddSingleton<INotificationTransport>(sp=>sp.GetRequiredService<NotificationTransport>());
builder.Services.AddSingleton<NotificationDispatcher>();
if(settings.Control is null)builder.Services.AddHostedService<AlertWorker>();else builder.Services.AddHostedService<FleetAlertWorker>();
builder.Services.AddHostedService<NotificationWorker>();
builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(settings.StateDirectory)).SetApplicationName("DBMonitor.Portal");
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
{
    o.Cookie.Name = "__Host-DBMonitor";
    o.Cookie.HttpOnly = true;
    o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.ExpireTimeSpan = TimeSpan.FromHours(8);
    o.SlidingExpiration = false;
    o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = 401; return Task.CompletedTask; };
    o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = 403; return Task.CompletedTask; };
    o.Events.OnValidatePrincipal = async ctx => {
        var access=ctx.HttpContext.RequestServices.GetRequiredService<AccessStore>().Session(ctx.Principal!.SessionId());
        if(access is null||access.User.Status!="active"||access.User.Id!=ctx.Principal!.FindFirstValue(ClaimTypes.NameIdentifier)){ctx.RejectPrincipal();await ctx.HttpContext.SignOutAsync();return;}
        ctx.HttpContext.Items[typeof(AccessContext)]=access;
    };
});
builder.Services.AddAuthorization();
builder.Services.AddAntiforgery(o => { o.HeaderName = "X-CSRF-Token"; o.Cookie.Name = "__Host-DBMonitor-CSRF"; o.Cookie.SecurePolicy = CookieSecurePolicy.Always; o.Cookie.SameSite = SameSiteMode.Strict; });
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.AddPolicy("login",ctx=>RateLimitPartition.GetFixedWindowLimiter(ctx.Connection.RemoteIpAddress?.ToString()??"unknown",_=>new(){PermitLimit=20,Window=TimeSpan.FromMinutes(1),QueueLimit=0,AutoReplenishment=true}));
    o.AddPolicy("credentials",ctx=>RateLimitPartition.GetFixedWindowLimiter(ctx.Connection.RemoteIpAddress?.ToString()??"unknown",_=>new(){PermitLimit=12,Window=TimeSpan.FromMinutes(1),QueueLimit=0,AutoReplenishment=true}));
    o.AddFixedWindowLimiter("notification-test", limiter => { limiter.PermitLimit = 2; limiter.Window = TimeSpan.FromMinutes(1); limiter.QueueLimit = 0; limiter.AutoReplenishment = true; });
    // Bound aggregate history work across all users, including simultaneous 24-hour reads.
    o.AddConcurrencyLimiter("history", limiter => { limiter.PermitLimit = 1; limiter.QueueLimit = 2; limiter.QueueProcessingOrder = QueueProcessingOrder.OldestFirst; });
});
var app = builder.Build();
_=app.Services.GetRequiredService<AccessStore>(); // Fail closed before accepting requests.
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "same-origin";
    context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    context.Response.Headers.CacheControl = "no-store";
    if(context.Request.Path=="/api/alerts/channels") {
        var limit=context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if(limit is {IsReadOnly:false})limit.MaxRequestBodySize=131072;
    }
    try { await next(); }
    catch (LicenseException e) { context.Response.StatusCode = e.Code=="version_conflict"?409:400; await context.Response.WriteAsJsonAsync(new {error=e.Message,code=e.Code}); }
    catch (AntiforgeryValidationException) { context.Response.StatusCode = 400; await context.Response.WriteAsJsonAsync(new { error = "invalid_csrf" }); }
    catch (AccessConflictException exception) { context.Response.StatusCode=409;await context.Response.WriteAsJsonAsync(new{error=exception.Message}); }
    catch (ArgumentException exception) when (context.Request.Path.StartsWithSegments("/api")) { context.Response.StatusCode = 400; await context.Response.WriteAsJsonAsync(new { error = exception.Message }); }
    catch (JsonException) when (context.Request.Path.StartsWithSegments("/api")) { context.Response.StatusCode = 400; await context.Response.WriteAsJsonAsync(new { error = "配置 JSON 格式不正确。" }); }
    catch(OperationCanceledException) when(context.RequestAborted.IsCancellationRequested) { }
    catch(Exception e){diagnosticLog.Emit("request_failed","error",fields:[("errorType",e.GetType().Name)]);if(!context.Response.HasStarted){context.Response.StatusCode=500;await context.Response.WriteAsJsonAsync(new{error="服务暂时不可用，请检查诊断日志。"});}}
});
app.UseAuthentication();
app.UseAuthorization();
app.UseAccess();
// Denied API calls must not consume the shared mail diagnostic/test budget.
app.UseRateLimiter();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGet("/healthz", () => Results.Json(new { status = "ok", service = "DBMonitor Portal", version = ProductVersion.Current }));
app.MapGet("/api/session", (HttpContext context, IAntiforgery antiforgery) => {
    var access=context.Items[typeof(AccessContext)] as AccessContext;
    return Results.Json(new { authenticated = access is not null, user = access?.User.Username, userId=access?.User.Id, permissions=access?.Permissions??[], targetPermissions=access?.Targets.ToDictionary(t=>t.Id,t=>AccessCatalog.Permissions.Where(p=>p.Type=="resource"&&access.Allows(p.Id,t.Id)).Select(p=>p.Id).ToArray()).Where(p=>p.Value.Length>0).ToDictionary(p=>p.Key,p=>p.Value), csrfToken = antiforgery.GetAndStoreTokens(context).RequestToken });
});
app.MapPost("/api/login", async (HttpContext context, IAntiforgery antiforgery,AccessStore store) =>
{
    await antiforgery.ValidateRequestAsync(context);
    LoginRequest? login;
    try { login = await context.Request.ReadFromJsonAsync<LoginRequest>(); }
    catch (JsonException) { return Results.BadRequest(); }
    if(login is null)return Results.Unauthorized();
    var result=store.Login(login.Username,login.Password,login.Code,context.Connection.RemoteIpAddress?.ToString()??"unknown",context.Request.Headers.UserAgent.ToString());
    if(result is null)return Results.Unauthorized();
    var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name,result.Value.User.Username),new Claim(ClaimTypes.NameIdentifier,result.Value.User.Id),new Claim("session",result.Value.Session)], CookieAuthenticationDefaults.AuthenticationScheme));
    await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal);
    return Results.Json(new { authenticated = true });
}).RequireRateLimiting("login");
app.MapPost("/api/logout", async (HttpContext context, IAntiforgery antiforgery,AccessStore store) =>
{
    await antiforgery.ValidateRequestAsync(context);
    store.Logout(context.User.SessionId());
    await context.SignOutAsync();
    return Results.Ok();
}).RequireAuthorization();
app.MapGet("/api/snapshot", async (HttpContext ctx,SnapshotStore store,AccessStore accessStore, CancellationToken cancel) => {
    var snapshot=AccessProjection.Snapshot(await store.Latest(cancel),ctx.Access());
    if(ctx.Access().Any("monitor.context.read"))accessStore.Audit(ctx.Access().User.Id,"diagnostic_snapshot_read","authorized-targets");
    return Results.Json(snapshot);
}).RequireAuthorization();
app.MapGet("/api/history", async (HttpContext ctx,string? target, int? hours, SnapshotStore store, CancellationToken cancel) =>
{
    if(target is null||!ctx.Access().Allows("monitor.read",target))return Results.NotFound();
    if (target is null || !settings.ActiveTargets.Any(t => t.Id == target && t.Kind == "instance") || hours is not (1 or 4 or 24)) return Results.BadRequest();
    return Results.Json(await store.History(target, hours.Value, cancel));
}).RequireAuthorization().RequireRateLimiting("history");
app.MapAlerts();
app.MapBackups(settings);
app.MapManagement(settings,diagnosticLog);
app.MapAccess();
app.MapLicensing(settings);
diagnosticLog.Emit("service_started",fields:[("version",ProductVersion.Current)]);
app.Run();

sealed record LoginRequest(string? Username, string? Password,string? Code=null);
