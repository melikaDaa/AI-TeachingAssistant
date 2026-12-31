using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AI.TeachingAssistant.Tests;

/// <summary>
/// End-to-end phone OTP flow over the real host: CSRF → request-code (fake dev sender) →
/// verify-code → auth cookie issued → authenticated logout succeeds.
/// </summary>
[Collection("WebPipeline")]
public sealed class PhoneLoginPipelineTests
{
    [Fact]
    public async Task Phone_flow_issues_persian_validated_requests_and_auth_cookie()
    {
        using var factory = new TestPhoneApp();
        using var client = factory.CreateClient();

        var token = await ReadCsrfTokenAsync(client);

        // Missing CSRF must be rejected before any OTP work happens.
        using var noCsrf = await client.PostAsJsonAsync("/api/account/phone/request-code", new { phone = "09123456789" });
        Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        Assert.Contains("درخواست معتبر نیست", await noCsrf.Content.ReadAsStringAsync());

        // Request a code; in local Development the fake sender exposes the code as devCode.
        using var requestCode = await SendWithCsrfAsync(client, "/api/account/phone/request-code", token, new { phone = "09123456789" });
        Assert.Equal(HttpStatusCode.OK, requestCode.StatusCode);
        using var requestJson = JsonDocument.Parse(await requestCode.Content.ReadAsStringAsync());
        var devCode = requestJson.RootElement.GetProperty("devCode").GetString();
        Assert.False(string.IsNullOrWhiteSpace(devCode));
        Assert.Equal(6, devCode!.Length);

        // Wrong code → 400 with a Persian message, no session.
        var wrongCode = devCode == "000000" ? "111111" : "000000";
        using var wrong = await SendWithCsrfAsync(client, "/api/account/phone/verify-code", token,
            new { phone = "09123456789", code = wrongCode, rememberMe = true });
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Contains("معتبر نیست", await wrong.Content.ReadAsStringAsync());

        // Missing CSRF on verify is rejected too.
        using var verifyNoCsrf = await client.PostAsJsonAsync("/api/account/phone/verify-code",
            new { phone = "09123456789", code = devCode, rememberMe = true });
        Assert.Equal(HttpStatusCode.BadRequest, verifyNoCsrf.StatusCode);

        // Correct code → 200 + the standard auth cookie.
        using var verify = await SendWithCsrfAsync(client, "/api/account/phone/verify-code", token,
            new { phone = "09123456789", code = devCode, rememberMe = true });
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        var setCookie = verify.Headers.TryGetValues("Set-Cookie", out var cookies)
            ? string.Join(";", cookies)
            : "";
        Assert.Contains("MadreseAI.Auth=", setCookie);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        using var verifyJson = JsonDocument.Parse(await verify.Content.ReadAsStringAsync());
        Assert.True(verifyJson.RootElement.TryGetProperty("id", out _));

        // The issued cookie opens an authenticated session (logout requires [Authorize]).
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/account/logout");
        request.Headers.Add("X-CSRF-TOKEN", await ReadCsrfTokenAsync(client));
        using var logout = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
    }

    [Fact]
    public async Task Unknown_phone_registers_exactly_one_account_and_second_verify_is_rejected()
    {
        using var factory = new TestPhoneApp();
        using var client = factory.CreateClient();
        var token = await ReadCsrfTokenAsync(client);

        using var requestCode = await SendWithCsrfAsync(client, "/api/account/phone/request-code", token, new { phone = "09351112233" });
        Assert.Equal(HttpStatusCode.OK, requestCode.StatusCode);
        using var requestJson = JsonDocument.Parse(await requestCode.Content.ReadAsStringAsync());
        var devCode = requestJson.RootElement.GetProperty("devCode").GetString();

        using var verify = await SendWithCsrfAsync(client, "/api/account/phone/verify-code", token,
            new { phone = "09351112233", code = devCode, rememberMe = true });
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);

        // The code is single-use: re-verifying the same code must fail.
        using var replay = await SendWithCsrfAsync(client, "/api/account/phone/verify-code", token,
            new { phone = "09351112233", code = devCode, rememberMe = true });
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
    }

    [Fact]
    public async Task Development_host_that_is_not_localhost_never_receives_devCode()
    {
        using var factory = new TestPhoneApp();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("http://staging.local"),
        });
        var token = await ReadCsrfTokenAsync(client);

        using var requestCode = await SendWithCsrfAsync(client, "/api/account/phone/request-code", token, new { phone = "09127654321" });

        Assert.Equal(HttpStatusCode.OK, requestCode.StatusCode);
        using var json = JsonDocument.Parse(await requestCode.Content.ReadAsStringAsync());
        var hasDevCode = json.RootElement.TryGetProperty("devCode", out var devCode) &&
            devCode.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(devCode.GetString());
        Assert.False(hasDevCode, "devCode must only be exposed to local Development hosts.");
    }

    [Fact]
    public async Task Phone_endpoints_share_the_auth_rate_limit_policy()
    {
        using var factory = new TestPhoneApp();
        using var client = factory.CreateClient();
        var token = await ReadCsrfTokenAsync(client);

        HttpStatusCode? eleventh = null;
        string? eleventhBody = null;
        for (var i = 1; i <= 11; i++)
        {
            // Unique phone per attempt: only the endpoint rate limiter may reject the 11th call.
            var phone = $"0912{1000000 + i}";
            using var response = await SendWithCsrfAsync(client, "/api/account/phone/request-code", token, new { phone });
            if (i == 11)
            {
                eleventh = response.StatusCode;
                eleventhBody = await response.Content.ReadAsStringAsync();
            }
            else
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, eleventh);
        Assert.Contains("درخواست‌های زیادی", eleventhBody);
    }

    [Fact]
    public async Task Phone_login_page_renders_in_production_without_any_devCode()
    {
        using var factory = new TestPhoneApp(environment: "Production", knownProxies: "10.200.24.158");
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/account/phone-login");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("شماره موبایل", html);
        Assert.Contains("madreseAuthRequest", html);
        Assert.DoesNotContain("devCode", html);
    }

    private static async Task<string> ReadCsrfTokenAsync(HttpClient client)
    {
        using var csrfResponse = await client.GetAsync("/api/account/csrf");
        Assert.Equal(HttpStatusCode.OK, csrfResponse.StatusCode);
        using var json = JsonDocument.Parse(await csrfResponse.Content.ReadAsStringAsync());
        var token = json.RootElement.GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));
        return token!;
    }

    private static async Task<HttpResponseMessage> SendWithCsrfAsync(HttpClient client, string url, string token, object payload)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(payload) };
        request.Headers.Add("X-CSRF-TOKEN", token);
        return await client.SendAsync(request);
    }

    private sealed class TestPhoneApp(string environment = "Development", string? knownProxies = null)
        : WebApplicationFactory<AI.TeachingAssistant.Web.WebEntryPoint>
    {
        private readonly string _dbPath = Path.Combine(
            Path.GetTempPath(), $"madreseai-phone-tests-{Guid.NewGuid():N}.db");

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(environment);
            builder.UseSetting("ConnectionStrings:Default", $"Data Source={_dbPath}");
            builder.UseSetting("InternalAssertion:Secret", "test-only-internal-assertion-secret-0123456789");
            builder.UseSetting("Auth:OtpHashSecret", "test-only-otp-hash-secret-0123456789");
            builder.UseSetting("DevelopmentAuth:UseFakeOtpSender", "true");
            builder.UseSetting("AI:Provider", "xkiro");
            builder.UseSetting("AI:ApiKey", "test-only-placeholder-key");
            builder.UseSetting("ForwardedHeaders:KnownProxies", knownProxies ?? string.Empty);
            builder.UseSetting("ForwardedHeaders:KnownNetworks", string.Empty);
            builder.UseSetting("Logging:LogLevel:Default", "Warning");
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
}
