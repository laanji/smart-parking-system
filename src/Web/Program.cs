using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.RateLimiting;
using Domain;
using Infrastructure;
using Web;

var root = Directory.GetCurrentDirectory();
while (!Directory.Exists(Path.Combine(root, "database")))
    root = Directory.GetParent(root)?.FullName ?? throw new InvalidOperationException("Запускайте застосунок із папки проєкту.");
var sourceRoot = root;
var dataRoot = Environment.GetEnvironmentVariable("RUSH_DATA_ROOT");
if (!string.IsNullOrWhiteSpace(dataRoot)) root = Path.GetFullPath(dataRoot);
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, WebRootPath = Path.Combine(sourceRoot, "src", "Web", "wwwroot"), ContentRootPath = Path.Combine(sourceRoot,"src","Web") });
builder.Configuration.AddJsonFile(Path.Combine(root, "src", "Web", "appsettings.json"), false).AddJsonFile(Path.Combine(root, "appsettings.Local.json"), true).AddEnvironmentVariables();
builder.WebHost.UseUrls(builder.Configuration["Urls"] ?? "http://localhost:5080");
builder.Services.ConfigureHttpJsonOptions(o => { o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase; o.SerializerOptions.DictionaryKeyPolicy = JsonNamingPolicy.CamelCase; });
var bootstrap = new SqlStore(builder.Configuration.GetConnectionString("Database")!);
await DatabaseBootstrapper.Initialize(bootstrap,root,builder.Configuration.GetValue<bool>("Demo:Enabled"));
await bootstrap.EnsureAccessHardware();
var store = await RuntimeDatabase.Configure(bootstrap,root);
builder.Services.AddSingleton(store);
builder.Services.AddSingleton<ChangeFeed>();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
{
    o.Cookie.Name = "Parking.Session"; o.Cookie.HttpOnly = true; o.Cookie.SameSite = SameSiteMode.Strict;
    o.ExpireTimeSpan = TimeSpan.FromHours(8); o.SlidingExpiration = true;
    o.Events.OnRedirectToLogin = c => { c.Response.StatusCode = 401; return Task.CompletedTask; };
    o.Events.OnRedirectToAccessDenied = c => { c.Response.StatusCode = 403; return Task.CompletedTask; };
    o.Events.OnValidatePrincipal = async c =>
    {
        var user = await store.FindUser(c.Principal?.FindFirstValue(ClaimTypes.Email) ?? "");
        var current = c.Principal?.FindAll(ClaimTypes.Role).Select(x => x.Value).Order().ToArray() ?? [];
        if (user == null || user.IsBlocked || c.Principal?.FindFirstValue(ClaimTypes.NameIdentifier) != user.Id.ToString() || c.Principal?.FindFirstValue("session-version") != user.SecurityVersion.ToString() || !current.SequenceEqual(user.Roles.Order()))
        { c.RejectPrincipal(); await c.HttpContext.SignOutAsync(); }
        else if(c.Principal?.Identity is ClaimsIdentity identity && identity.Name!=user.FullName)
        { var old=identity.FindFirst(ClaimTypes.Name);if(old!=null)identity.RemoveClaim(old);identity.AddClaim(new(ClaimTypes.Name,user.FullName));c.ShouldRenew=true; }
    };
});
builder.Services.AddAuthorization(o =>
{
    o.AddPolicy("Operator", p => p.RequireRole("Operator", "Administrator"));
    o.AddPolicy("Admin", p => p.RequireRole("Administrator"));
});
builder.Services.AddAntiforgery(o => { o.HeaderName = "X-CSRF"; o.Cookie.Name = "Parking.Csrf"; o.Cookie.SameSite = SameSiteMode.Strict; });
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.AddPolicy("auth", c => RateLimitPartition.GetFixedWindowLimiter(c.Connection.RemoteIpAddress?.ToString() ?? "local", _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});
builder.Services.AddHostedService<StateWorker>();
builder.Services.AddHostedService<BarrierWorker>();
builder.Services.AddHostedService<DemoHeartbeatWorker>();
Directory.CreateDirectory(Path.Combine(root, ".local"));
var keyPath = Path.Combine(root, ".local", "sensor-key.txt");
if (!File.Exists(keyPath)) await File.WriteAllTextAsync(keyPath, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
builder.Services.AddSingleton(new LocalSettings(root, builder.Configuration.GetValue<bool>("Demo:Enabled"), (await File.ReadAllTextAsync(keyPath)).Trim()));

var app = builder.Build();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api") && context.Request.Path != "/api/csrf") context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: https://tile.openstreetmap.org; font-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";
    try { await next(); }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { /* Browser disconnected normally. */ }
    catch (BusinessException e) { context.Response.StatusCode = e.Status; await context.Response.WriteAsJsonAsync(new { error = e.Message }); }
    catch (AntiforgeryValidationException) { context.Response.StatusCode = 400; await context.Response.WriteAsJsonAsync(new { error = "Оновіть сторінку та повторіть дію." }); }
    catch (Exception e) { app.Logger.LogError(e, "Request failed: {Path}", context.Request.Path); context.Response.StatusCode = 500; await context.Response.WriteAsJsonAsync(new { error = "Не вдалося виконати дію. Спробуйте ще раз." }); }
});
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = file =>
{
    // Local development must not mix browser-cached modules from different revisions.
    var path = file.Context.Request.Path;
    if (path.StartsWithSegments("/js") || path.StartsWithSegments("/css") || path == "/index.html")
        file.Context.Response.Headers.CacheControl = "no-store";
} }); app.UseRouting(); app.UseAuthentication(); app.UseAuthorization(); app.UseRateLimiter();
app.Use(async (c, next) =>
{
    if (c.Request.Path.StartsWithSegments("/api") && HttpMethods.IsPost(c.Request.Method) && c.Request.Path != "/api/telemetry" && c.Request.Path != "/api/barrier-telemetry" && c.Request.Path != "/api/device-sessions" && c.Request.Path != "/api/camera-telemetry")
        await c.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(c);
    await next();
});
app.MapGet("/api/csrf", (HttpContext c, IAntiforgery a) => new { token = a.GetAndStoreTokens(c).RequestToken });
app.MapGet("/api/health", async () => { await using var db = await store.Open(); await db.Scalar<int>("SELECT 1"); return Results.Ok(new { status = "ok", database = "SQL Server" }); });
app.MapAuthEndpoints();
app.MapCompletionEndpoints();
app.MapObservabilityEndpoints();
app.MapHardeningEndpoints();
app.MapParkingEndpoints();
app.MapAccessEndpoints();
app.MapOperatorEndpoints();
app.MapCatalogEndpoints();
app.MapDemoEndpoints();
app.MapLeaseEndpoints();
app.MapExtrasEndpoints();
app.MapJourneyEndpoints();
app.MapGet("/api/events", async (HttpContext c, ChangeFeed feed) =>
{
    c.Response.ContentType = "text/event-stream"; c.Response.Headers.CacheControl = "no-cache";
    await foreach (var item in feed.Subscribe(c.RequestAborted))
    { await c.Response.WriteAsync("event: change\ndata: " + item + "\n\n", c.RequestAborted); await c.Response.Body.FlushAsync(c.RequestAborted); }
});
app.Map("/api/{**path}", () => Results.NotFound(new { error = "Маршрут не знайдено." }));
app.MapFallbackToFile("index.html");
app.Logger.LogInformation("Локальний проєкт: {Root}. Демо-акаунти: .local/demo-credentials.txt", root);
await app.RunAsync();
