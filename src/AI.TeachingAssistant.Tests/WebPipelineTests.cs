using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AI.TeachingAssistant.Tests;

[Collection("WebPipeline")]
public sealed class WebPipelineTests
{
    private static TestWebApp CreateFactory(
        string? knownProxies = null,
        string? knownNetworks = null,
        string environment = "Production",
        bool captureLogs = false)
        => new(knownProxies, knownNetworks, environment, captureLogs);

    [Fact]
    public async Task Health_live_returns_ok_without_authentication()
    {
        using var factory = CreateFactory(knownProxies: "10.200.24.158");
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health/live");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("ok", json.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Root_page_shell_serves_local_font_persian_error_ui_and_no_external_font_cdn()
    {
        using var factory = CreateFactory(knownProxies: "10.200.24.158");
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("fonts/Vazirmatn-Variable.woff2", html);
        Assert.Contains("assets/madrese-assistant.webp", html);
        Assert.Contains("_framework/blazor.web.js", html);
        Assert.Contains("autostart=\"false\"", html);
        Assert.Contains("id=\"madrese-connecting\"", html);
        Assert.Contains("madreseAppReady", html);
        Assert.Contains("id=\"blazor-error-ui\"", html);
        Assert.Contains("id=\"components-reconnect-modal\"", html);
        Assert.Contains("madreseAuthRequest", html);
        Assert.Contains("madreseLogout", html);
        Assert.DoesNotContain("cdn.jsdelivr.net", html);
    }

    [Fact]
    public async Task Static_css_is_compressed_and_revalidated_while_font_and_logo_cache_for_a_week()
    {
        using var factory = CreateFactory(knownProxies: "10.200.24.158");
        using var client = factory.CreateClient();

        using var cssRequest = new HttpRequestMessage(HttpMethod.Get, "/app.css");
        cssRequest.Headers.AcceptEncoding.ParseAdd("gzip");
        using var cssResponse = await client.SendAsync(cssRequest);
        Assert.Equal(HttpStatusCode.OK, cssResponse.StatusCode);
        Assert.Contains("gzip", cssResponse.Content.Headers.ContentEncoding);
        Assert.Contains("no-cache", cssResponse.Headers.CacheControl!.ToString());
        Assert.Contains("must-revalidate", cssResponse.Headers.CacheControl!.ToString());

        using var fontResponse = await client.GetAsync("/fonts/Vazirmatn-Variable.woff2");
        Assert.Equal(HttpStatusCode.OK, fontResponse.StatusCode);
        Assert.Contains("max-age=604800", fontResponse.Headers.CacheControl!.ToString());
        Assert.True(fontResponse.Content.Headers.ContentLength > 50_000);

        using var logoResponse = await client.GetAsync("/assets/madrese-assistant.webp");
        Assert.Equal(HttpStatusCode.OK, logoResponse.StatusCode);
        Assert.Contains("max-age=604800", logoResponse.Headers.CacheControl!.ToString());
        Assert.Equal("image/webp", logoResponse.Content.Headers.ContentType!.MediaType);
        Assert.True(logoResponse.Content.Headers.ContentLength is > 1_000 and < 100_000);
    }

    [Fact]
    public async Task Trusted_literal_proxy_forwarded_proto_marks_request_https()
    {
        using var factory = CreateFactory(knownProxies: "10.200.24.158", captureLogs: true);

        var context = await SendAccountCsrfAsync(factory, "10.200.24.158");

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Contains("\"token\"", await ReadBodyAsync(context));
        Assert.DoesNotContain(factory.SnapshotLogs(),
            line => line.Contains("untrusted proxy", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("did not forward", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Trusted_cidr_forwarded_proto_marks_request_https()
    {
        using var factory = CreateFactory(knownNetworks: "10.200.0.0/16", captureLogs: true);

        var context = await SendAccountCsrfAsync(factory, "10.200.24.158");

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Contains("\"token\"", await ReadBodyAsync(context));
    }

    [Fact]
    public async Task Trusted_proxy_without_forwarded_proto_is_rejected_and_logged()
    {
        using var factory = CreateFactory(knownProxies: "10.200.24.158", captureLogs: true);

        var context = await SendAccountCsrfAsync(factory, "10.200.24.158", forwardedProto: null);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.Contains(factory.SnapshotLogs(),
            line => line.Contains("did not forward X-Forwarded-Proto", StringComparison.OrdinalIgnoreCase) &&
                    line.Contains("10.200.24.158"));
    }

    [Fact]
    public async Task Untrusted_proxy_forwarded_proto_is_ignored_rejected_and_logged_once_per_minute()
    {
        using var factory = CreateFactory(knownProxies: "10.200.24.158", captureLogs: true);

        var first = await SendAccountCsrfAsync(factory, "203.0.113.9");
        Assert.Equal(StatusCodes.Status400BadRequest, first.Response.StatusCode);
        Assert.Contains("HTTPS", await ReadBodyAsync(first));

        var second = await SendAccountCsrfAsync(factory, "203.0.113.9");
        Assert.Equal(StatusCodes.Status400BadRequest, second.Response.StatusCode);
        await ReadBodyAsync(second);

        Assert.Equal(1, factory.SnapshotLogs()
            .Count(line => line.Contains("untrusted proxy", StringComparison.OrdinalIgnoreCase) &&
                           line.Contains("203.0.113.9")));
    }

    [Fact]
    public void Production_startup_fails_without_trusted_proxy_configuration()
    {
        using var factory = CreateFactory(knownProxies: null, knownNetworks: null);

        var error = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());

        Assert.Contains("ForwardedHeaders", error.Message);
    }

    [Fact]
    public async Task Auth_action_rate_limit_is_not_overridden_by_general_limit()
    {
        using var factory = CreateFactory(environment: "Development");
        using var client = factory.CreateClient();

        using var csrfResponse = await client.GetAsync("/api/account/csrf");
        Assert.Equal(HttpStatusCode.OK, csrfResponse.StatusCode);
        using var csrfJson = JsonDocument.Parse(await csrfResponse.Content.ReadAsStringAsync());
        var token = csrfJson.RootElement.GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));

        HttpStatusCode? first = null;
        HttpStatusCode? eleventh = null;
        string? eleventhBody = null;
        for (var i = 1; i <= 11; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/account/login")
            {
                Content = JsonContent.Create(new
                {
                    identifier = "nobody@example.test",
                    password = "wrong-password-123",
                    rememberMe = false,
                }),
            };
            request.Headers.Add("X-CSRF-TOKEN", token);
            using var response = await client.SendAsync(request);
            if (i == 1) first = response.StatusCode;
            if (i == 11)
            {
                eleventh = response.StatusCode;
                eleventhBody = await response.Content.ReadAsStringAsync();
            }
        }

        Assert.Equal(HttpStatusCode.Unauthorized, first);
        Assert.Equal(HttpStatusCode.TooManyRequests, eleventh);
        Assert.Contains("درخواست‌های زیادی", eleventhBody);
    }

    [Fact]
    public async Task Csrf_general_action_policy_returns_persian_429_with_retry_after()
    {
        using var factory = CreateFactory(environment: "Development");
        using var client = factory.CreateClient();

        for (var i = 1; i <= 300; i++)
        {
            using var ok = await client.GetAsync("/api/account/csrf");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        using var limited = await client.GetAsync("/api/account/csrf");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("60", limited.Headers.RetryAfter?.ToString());
        Assert.Contains("درخواست‌های زیادی", await limited.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Api_responses_are_marked_no_store()
    {
        using var factory = CreateFactory(environment: "Development");
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/account/csrf");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
    }

    private static async Task<HttpContext> SendAccountCsrfAsync(
        TestWebApp factory,
        string remoteIp,
        string? forwardedProto = "https")
    {
        return await factory.Server.SendAsync(context =>
        {
            context.Request.Method = HttpMethods.Get;
            context.Request.Path = "/api/account/csrf";
            context.Request.Scheme = "http";
            context.Request.Host = new HostString("madreseyar-staging.onrender.com");
            context.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
            if (forwardedProto is not null)
                context.Request.Headers["X-Forwarded-Proto"] = forwardedProto;
            context.Request.Headers["X-Forwarded-For"] = "198.51.100.10";
        });
    }

    private static async Task<string> ReadBodyAsync(HttpContext context)
    {
        // TestServer owns the response stream; it is forward-only and cannot be rewound.
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        return await reader.ReadToEndAsync();
    }

    private sealed class TestWebApp : WebApplicationFactory<AI.TeachingAssistant.Web.WebEntryPoint>
    {
        private readonly string? _knownProxies;
        private readonly string? _knownNetworks;
        private readonly string _environment;
        private readonly bool _captureLogs;
        private readonly List<string> _logs = new();
        private readonly string _dbPath = Path.Combine(
            Path.GetTempPath(), $"madreseai-web-tests-{Guid.NewGuid():N}.db");

        public TestWebApp(string? knownProxies, string? knownNetworks, string environment, bool captureLogs)
        {
            _knownProxies = knownProxies;
            _knownNetworks = knownNetworks;
            _environment = environment;
            _captureLogs = captureLogs;
        }

        public IReadOnlyList<string> SnapshotLogs()
        {
            lock (_logs) return _logs.ToArray();
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(_environment);
            // UseSetting flows into host configuration before Program's startup code reads builder.Configuration;
            // ConfigureAppConfiguration callbacks are applied later and are not visible to those early reads.
            builder.UseSetting("ConnectionStrings:Default", $"Data Source={_dbPath}");
            builder.UseSetting("InternalAssertion:Secret", "test-only-internal-assertion-secret-0123456789");
            builder.UseSetting("AI:Provider", "xkiro");
            builder.UseSetting("AI:ApiKey", "test-only-placeholder-key");
            builder.UseSetting("ForwardedHeaders:KnownProxies", _knownProxies ?? string.Empty);
            builder.UseSetting("ForwardedHeaders:KnownNetworks", _knownNetworks ?? string.Empty);
            builder.UseSetting("Logging:LogLevel:Default", "Warning");

            if (_captureLogs)
            {
                builder.ConfigureServices(services =>
                    services.AddSingleton<ILoggerProvider>(new CollectingLoggerProvider(_logs)));
            }
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            try
            {
                using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath}");
                Microsoft.Data.Sqlite.SqliteConnection.ClearPool(connection);
                foreach (var suffix in new[] { "", "-wal", "-shm" })
                {
                    var path = _dbPath + suffix;
                    if (File.Exists(path)) File.Delete(path);
                }
            }
            catch
            {
                // Best-effort test cleanup; temp files are harmless.
            }
        }
    }

    private sealed class CollectingLoggerProvider(List<string> logs) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CollectingLogger(logs);
        public void Dispose() { }

        private sealed class CollectingLogger(List<string> logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (!IsEnabled(logLevel)) return;
                var message = formatter(state, exception);
                lock (logs) logs.Add(message);
            }
        }
    }
}
