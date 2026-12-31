using AI.TeachingAssistant.Infrastructure;
using AI.TeachingAssistant.Infrastructure.Persistence;
using AI.TeachingAssistant.Web.Components;
using AI.TeachingAssistant.Api;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Authentication.Cookies;
using AI.TeachingAssistant.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.HttpOverrides;
using System.IO.Compression;

var builder = WebApplication.CreateBuilder(args);

// Trust forwarded scheme/client IP only from explicitly configured ingress proxies.
// Proxies are configured as literal IPs (KnownProxies) and/or CIDR ranges (KnownNetworks).
// Without this, Request.IsHttps remains false for the container's HTTP hop and production
// account endpoints reject the request.
var (trustedProxyIps, trustedNetworks) = ForwardedHeadersSetup.Read(builder.Configuration);
if (!IsLocalHttpDevelopment(builder.Environment) && trustedProxyIps.Count == 0 && trustedNetworks.Count == 0)
    throw new InvalidOperationException(
        "Production requires ForwardedHeaders:KnownProxies and/or ForwardedHeaders:KnownNetworks to contain the trusted ingress proxy address(es).");

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;
    // Replace the framework's loopback defaults with a strict allowlist so only configured
    // ingress proxies are trusted in a deployed environment.
    options.KnownProxies.Clear();
    options.KnownIPNetworks.Clear();
    foreach (var proxy in trustedProxyIps)
        options.KnownProxies.Add(proxy);
    foreach (var network in trustedNetworks)
        options.KnownIPNetworks.Add(network);
});

builder.Services.AddResponseCompression(options =>
{
    // Render terminates TLS at its proxy, so the request reaches the app with Request.Scheme=https
    // through forwarded headers; HTTPS compression must be enabled explicitly.
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
    options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(
        new[] { "image/svg+xml", "application/manifest+json" });
});

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddCascadingAuthenticationState();
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-CSRF-TOKEN";
    options.Cookie.Name = "MadreseAI.Antiforgery";
    options.Cookie.HttpOnly = true;
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
        ? CookieSecurePolicy.SameAsRequest
        : CookieSecurePolicy.Always;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.Path = "/";
});
builder.Services.AddScoped<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider, CookieAuthenticationStateProvider>();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
{
    options.Cookie.Name = IsLocalHttpDevelopment(builder.Environment)
        ? "MadreseAI.Auth"
        : "__Host-MadreseAI.Auth";
    options.Cookie.HttpOnly = true;
    options.Cookie.SecurePolicy = IsLocalHttpDevelopment(builder.Environment)
        ? CookieSecurePolicy.SameAsRequest
        : CookieSecurePolicy.Always;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.Path = "/";
    options.Cookie.IsEssential = true;
    options.SlidingExpiration = true;
    options.ExpireTimeSpan = TimeSpan.FromDays(14);
    options.LoginPath = "/account/login";
    options.Events.OnRedirectToLogin = context =>
    {
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }
        context.Response.Redirect(options.LoginPath + "?returnUrl=" + Uri.EscapeDataString(context.Request.Path + context.Request.QueryString));
        return Task.CompletedTask;
    };
    options.Events.OnRedirectToAccessDenied = context =>
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    };
});
builder.Services.AddAuthorization(options =>
    options.FallbackPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build());
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<InternalAssertionHandler>();

// Serve the REST API from the same host so one `dotnet run` runs the whole MVP.
// Controllers live in the Api project; register that assembly for controller discovery.
builder.Services.AddControllers()
    .AddApplicationPart(typeof(AI.TeachingAssistant.Api.Controllers.LessonsController).Assembly);
// Defense in depth: every /api controller except the account/images paths must show the
// middleware-validated assertion marker, even if middleware ordering is changed later.
builder.Services.Configure<Microsoft.AspNetCore.Mvc.MvcOptions>(options =>
    options.Filters.Add(new AI.TeachingAssistant.Api.RequireInternalAssertionFilter()));

builder.Services.AddMadreseyarRateLimiting();

// Friendly Persian validation errors instead of the default English ProblemDetails.
builder.Services.Configure<Microsoft.AspNetCore.Mvc.ApiBehaviorOptions>(options =>
{
    options.InvalidModelStateResponseFactory = context =>
    {
        var errors = context.ModelState.Values
            .SelectMany(v => v.Errors)
            .Select(e => e.ErrorMessage)
            .ToList();
        var message = errors.Count > 0 && errors.All(e => IsPersian(e))
            ? string.Join(" ", errors)
            : "لطفاً اطلاعات وارد شده را بررسی و دوباره تلاش کنید.";
        return new Microsoft.AspNetCore.Mvc.BadRequestObjectResult(new { error = message });
    };
});

static bool IsPersian(string text) => text.Any(c => c > 0x0600 && c < 0x06FF);
static bool IsLocalHttpDevelopment(IWebHostEnvironment environment) =>
    environment.IsDevelopment() || environment.IsEnvironment("LocalHttpDevelopment");

// The UI calls this same host's REST API in-process through MadreseAIApiClient.
// When `InternalApi:BaseUrl` is not configured, derive the address from what this
// host actually listens on (launchSettings port locally, ASPNETCORE_URLS in Docker)
// instead of assuming port 80, which only exists inside the container.
static string ResolveInternalApiBaseUrl(IConfiguration configuration)
{
    var configured = configuration["InternalApi:BaseUrl"];
    if (!string.IsNullOrWhiteSpace(configured))
        return configured;

    foreach (var entry in (configuration["urls"] ?? "")
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        var scheme = "http";
        var rest = entry;
        var schemeEnd = entry.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd > 0)
        {
            scheme = entry[..schemeEnd];
            rest = entry[(schemeEnd + 3)..];
        }

        string host;
        string portText;
        if (rest.StartsWith('[')) // IPv6 literal, e.g. [::]:5000
        {
            var close = rest.IndexOf(']');
            if (close <= 0) continue;
            host = rest[..(close + 1)];
            var after = rest[(close + 1)..];
            portText = after.StartsWith(':') ? after[1..] : "";
        }
        else
        {
            var portStart = rest.LastIndexOf(':');
            host = portStart > 0 ? rest[..portStart] : rest;
            portText = portStart > 0 ? rest[(portStart + 1)..] : "";
        }

        // Kestrel wildcard binds aren't client addresses; this call stays in-process.
        if (host is "+" or "*" or "0.0.0.0" or "[::]" or "::")
            host = "127.0.0.1";
        if (!int.TryParse(portText, out var port) || port <= 0)
            port = Uri.UriSchemeHttps.Equals(scheme, StringComparison.OrdinalIgnoreCase) ? 443 : 80;

        var candidate = $"{scheme}://{host}:{port}/";
        if (Uri.IsWellFormedUriString(candidate, UriKind.Absolute))
            return candidate;
    }

    return "http://127.0.0.1:5000/";
}

builder.Services.AddTeachingAssistantInfrastructure(builder.Configuration, builder.Environment.IsDevelopment());

// SQLite relative paths are resolved against the process working directory, which
// differs between `dotnet run`, IDE launches and published deployments. Anchor the
// default local database to the Web content root so startup migrations and requests
// always use the same file. Explicitly configured absolute paths remain untouched.
var configuredConnectionString = builder.Configuration.GetConnectionString("Default");
if (string.IsNullOrWhiteSpace(configuredConnectionString) ||
    string.Equals(configuredConnectionString.Trim(), "Data Source=madreseai.db", StringComparison.OrdinalIgnoreCase))
{
    var webDatabasePath = Path.Combine(builder.Environment.ContentRootPath, "madreseai.db");
    builder.Services.AddDbContext<AI.TeachingAssistant.Infrastructure.Persistence.AppDbContext>(options =>
        options.UseSqlite($"Data Source={webDatabasePath}"));
}

builder.Services.AddHttpClient<AI.TeachingAssistant.Web.Services.MadreseAIApiClient>(http =>
{
    http.BaseAddress = new Uri(ResolveInternalApiBaseUrl(builder.Configuration));
    http.Timeout = TimeSpan.FromSeconds(30);
}).AddHttpMessageHandler<AI.TeachingAssistant.Web.Services.InternalAssertionHandler>();

var app = builder.Build();

// Same Persian error envelope as the standalone Api host (spec §18). Registered outermost so
// failures in forwarded-header/HTTPS/authentication/rate-limit middleware still return the
// documented JSON error instead of a bare Kestrel 500.
app.UseMiddleware<AI.TeachingAssistant.Api.Middleware.ErrorHandlingMiddleware>();

// Lesson/profile/usage JSON and error envelopes are private teacher data marked no-store.
// Endpoints may override this (for example /api/images sets "private, no-store").
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api"))
        context.Response.Headers.CacheControl = "no-store";
    await next();
});

// Must run before HTTPS guards, authentication, and rate-limit partitioning. Capture the
// incoming forwarded headers and peer before ForwardedHeadersMiddleware consumes/removes them.
const string forwardedEvidenceKey = "Madreseyar.ForwardedEvidence";
app.Use(async (context, next) =>
{
    var headers = context.Request.Headers;
    if (headers.ContainsKey("X-Forwarded-Proto") || headers.ContainsKey("X-Forwarded-For"))
    {
        var peer = context.Connection.RemoteIpAddress;
        context.Items[forwardedEvidenceKey] = new ForwardedEvidence(
            peer,
            ForwardedHeadersSetup.IsTrustedPeer(peer, trustedProxyIps, trustedNetworks));
    }
    await next();
});
app.UseForwardedHeaders();

// Misconfigured proxy trust is otherwise invisible: untrusted peers have their headers ignored,
// and a trusted proxy that omits X-Forwarded-Proto leaves Request.IsHttps false (account calls
// then fail with a misleading HTTPS message). Log a throttled warning so deployment issues are
// diagnosable without logging every request. Note: ForwardLimit=1 resolves only one hop; if an
// upstream CDN/proxy sits in front of Render, verify the apparent client IP for rate limiting
// (see docs/deployment-readiness.md) before changing the forwarding limit.
var lastForwardedWarningUtc = DateTimeOffset.MinValue;
var forwardedWarningLock = new object();
app.Use(async (context, next) =>
{
    if (context.Items.TryGetValue(forwardedEvidenceKey, out var value) && value is ForwardedEvidence evidence)
    {
        string? warning = null;
        if (!evidence.PeerTrusted)
        {
            warning = "Received forwarded headers from untrusted proxy {RemoteIp}; they were ignored. " +
                      "Add the ingress proxy to ForwardedHeaders:KnownProxies or ForwardedHeaders:KnownNetworks (CIDR).";
        }
        else if (!context.Request.IsHttps)
        {
            warning = "Request from trusted proxy {RemoteIp} did not forward X-Forwarded-Proto: https; " +
                      "Request.IsHttps remains false and HTTPS-only account endpoints will reject it.";
        }

        if (warning is not null)
        {
            var shouldWarn = false;
            lock (forwardedWarningLock)
            {
                var now = DateTimeOffset.UtcNow;
                if (now - lastForwardedWarningUtc >= TimeSpan.FromMinutes(1))
                {
                    lastForwardedWarningUtc = now;
                    shouldWarn = true;
                }
            }
            if (shouldWarn)
            {
                app.Logger.LogWarning(warning, evidence.Peer?.ToString() ?? "unknown");
            }
        }
    }

    await next();
});

app.UseResponseCompression();

// The in-process Web→API bridge (InternalAssertionHandler/Middleware) needs a shared
// HMAC secret. Without it every UI data call (profile, lessons, generation) fails with
// 401/500 while login still works — surface the misconfiguration immediately.
if (string.IsNullOrWhiteSpace(builder.Configuration["InternalAssertion:Secret"]))
{
    app.Logger.LogError(
        "InternalAssertion:Secret is not configured, so every UI data call (profile, lessons, generation) will fail. " +
        "Fix locally with: dotnet user-secrets set \"InternalAssertion:Secret\" \"<long-random-value>\" " +
        "--project src/AI.TeachingAssistant.Web/AI.TeachingAssistant.Web.csproj " +
        "(production: set the InternalAssertion__Secret environment variable).");
}

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    // Print the effective DB file BEFORE migrating so a mis-pointed connection string is
    // visible in the very first startup lines even if migration then fails.
    DatabaseTargetLogger.LogEffectiveDatabase(app.Logger, db, app.Environment.IsDevelopment());
    await DatabaseInitializer.InitializeAsync(db);
}

app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        // The UI ships a single mutable app.css (and other non-fingerprinted assets).
        // Without explicit cache headers browsers apply heuristic freshness and can keep
        // a stale stylesheet across UI updates — which silently breaks responsive nav.
        // Force revalidation (cheap 304s via ETag) so updated CSS always wins.
        var name = ctx.File.Name;
        var extension = Path.GetExtension(name).ToLowerInvariant();
        if (extension is ".css" or ".js" or ".svg")
        {
            ctx.Context.Response.Headers.CacheControl = "no-cache, must-revalidate";
        }
        else if (extension is ".woff2" or ".woff" or ".webp" or ".png" or ".jpg" or ".jpeg" or ".ico" or ".gif")
        {
            // Fonts and logo images change rarely and are not fingerprinted; a short public cache
            // avoids re-downloading them on every visit without making updates permanently stale.
            ctx.Context.Response.Headers.CacheControl = "public, max-age=604800";
        }
    }
});
app.UseRouting();
// In production, reject plain-HTTP account requests before antiforgery attempts to
// issue a Secure cookie (which otherwise fails inside GetAndStoreTokens).
app.Use(async (context, next) =>
{
    if (!IsLocalHttpDevelopment(builder.Environment) &&
        context.Request.Path.StartsWithSegments("/api/account") &&
        !context.Request.IsHttps)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { error = "برای ورود و ثبت‌نام از اتصال HTTPS استفاده کنید." });
        return;
    }

    await next();
});
app.UseAuthentication();
// The assertion middleware must run BEFORE UseAuthorization: it validates the bridge's HMAC
// and marks the request authenticated, otherwise the authenticated-user fallback policy
// challenges cookie-less in-process API calls with 401 before controllers ever run.
app.UseMiddleware<AI.TeachingAssistant.Api.Middleware.InternalAssertionMiddleware>();
app.UseAuthorization();
app.UseAntiforgery();
app.UseRateLimiter();

app.MapControllers();
app.MapStaticAssets().AllowAnonymous();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .AllowAnonymous();
app.MapGet("/health/live", () => Results.Ok(new { status = "ok" })).AllowAnonymous();

app.Run();

/// <summary>Snapshot captured before ForwardedHeadersMiddleware rewrites headers/peer.</summary>
internal sealed record ForwardedEvidence(System.Net.IPAddress? Peer, bool PeerTrusted);
