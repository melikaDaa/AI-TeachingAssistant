using System.Net;
using AI.TeachingAssistant.Api.Middleware;
using AI.TeachingAssistant.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AI.TeachingAssistant.Tests;

public sealed class ReliabilityHelperTests
{
    [Fact]
    public void Forwarded_headers_proxies_support_comma_separated_literals()
    {
        var proxies = ForwardedHeadersSetup.ParseProxies(" 10.200.24.158 , ::ffff:10.200.25.198 , ");

        Assert.Equal(2, proxies.Count);
        Assert.Equal(IPAddress.Parse("10.200.24.158"), proxies[0]);
        Assert.Equal(IPAddress.Parse("::ffff:10.200.25.198"), proxies[1]);
    }

    [Theory]
    [InlineData("not-an-ip")]
    [InlineData("10.200.24.158/16")]
    public void Forwarded_headers_proxies_reject_invalid_literal_ip(string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => ForwardedHeadersSetup.ParseProxies(value));
        Assert.Contains("ForwardedHeaders:KnownProxies", error.Message);
    }

    [Fact]
    public void Forwarded_headers_networks_parse_ipv4_and_ipv6_cidr()
    {
        var networks = ForwardedHeadersSetup.ParseNetworks("10.200.0.0/16, 2001:db8::/32");

        Assert.Equal(2, networks.Count);
        Assert.True(networks[0].Contains(IPAddress.Parse("10.200.24.158")));
        Assert.False(networks[0].Contains(IPAddress.Parse("10.201.0.1")));
        Assert.True(networks[1].Contains(IPAddress.Parse("2001:db8::1")));
    }

    [Theory]
    [InlineData("10.200.24.158")]
    [InlineData("10.200.0.0/")]
    [InlineData("10.200.0.0/0")]
    [InlineData("10.200.0.0/33")]
    [InlineData("not-an-ip/16")]
    [InlineData("::/0")]
    [InlineData("2001:db8::/129")]
    public void Forwarded_headers_networks_reject_invalid_cidr(string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => ForwardedHeadersSetup.ParseNetworks(value));
        Assert.Contains("ForwardedHeaders:KnownNetworks", error.Message);
    }

    [Fact]
    public void Forwarded_headers_peer_trust_matches_mapped_ipv6_and_cidr_entries()
    {
        var proxies = ForwardedHeadersSetup.ParseProxies("10.200.24.158");
        var networks = ForwardedHeadersSetup.ParseNetworks("10.200.0.0/16");

        Assert.True(ForwardedHeadersSetup.IsTrustedPeer(IPAddress.Parse("10.200.24.158"), proxies, networks));
        Assert.True(ForwardedHeadersSetup.IsTrustedPeer(IPAddress.Parse("::ffff:10.200.24.158"), proxies, networks));
        Assert.True(ForwardedHeadersSetup.IsTrustedPeer(IPAddress.Parse("10.200.25.10"), proxies, networks));
        Assert.False(ForwardedHeadersSetup.IsTrustedPeer(IPAddress.Parse("203.0.113.9"), proxies, networks));
        Assert.False(ForwardedHeadersSetup.IsTrustedPeer(null, proxies, networks));
    }

    [Fact]
    public void Forwarded_headers_networks_accept_empty_configuration()
    {
        Assert.Empty(ForwardedHeadersSetup.ParseNetworks(null));
        Assert.Empty(ForwardedHeadersSetup.ParseProxies("   "));
    }

    [Fact]
    public void Auth_errors_describe_transport_and_gateway_failures_in_persian()
    {
        Assert.Equal(AuthPageErrors.TimeoutMessage, AuthPageErrors.Describe(0, "", "timeout"));
        Assert.Equal(AuthPageErrors.NetworkMessage, AuthPageErrors.Describe(0, "", "network"));
        Assert.Equal(AuthPageErrors.NetworkMessage, AuthPageErrors.Describe(0, "", null));
        Assert.Equal(AuthPageErrors.RateLimitMessage, AuthPageErrors.Describe(429, "", null));
        Assert.Equal(AuthPageErrors.UnavailableMessage, AuthPageErrors.Describe(502, "", null));
        Assert.Equal(AuthPageErrors.UnavailableMessage, AuthPageErrors.Describe(503, "", null));
        Assert.Equal(AuthPageErrors.UnavailableMessage, AuthPageErrors.Describe(504, "", null));
    }

    [Fact]
    public void Auth_errors_prefer_server_message_when_response_is_json()
    {
        Assert.Equal("گذرواژه درست نیست.", AuthPageErrors.Describe(400, "{\"error\":\"گذرواژه درست نیست.\"}", ""));
        Assert.Equal("درخواست انجام نشد. اطلاعات واردشده را بررسی کنید.", AuthPageErrors.Describe(500, "not-json", ""));
    }

    [Fact]
    public void Auth_errors_surface_specific_gateway_messages_before_the_generic_text()
    {
        // A 503 carrying a real server message (e.g. the missing-config hint) must reach the user.
        Assert.Equal("کلید Auth:OtpHashSecret را تنظیم کنید.",
            AuthPageErrors.Describe(503, "{\"error\":\"کلید Auth:OtpHashSecret را تنظیم کنید.\"}", null));
        Assert.Equal("تنظیمات ملی پیامک کامل نیست.",
            AuthPageErrors.Describe(502, "{\"error\":\"تنظیمات ملی پیامک کامل نیست.\"}", null));
        // Empty or unparseable bodies still get the friendly generic text, not a raw placeholder.
        Assert.Equal(AuthPageErrors.UnavailableMessage, AuthPageErrors.Describe(503, "not-json", null));
        Assert.Equal(AuthPageErrors.UnavailableMessage, AuthPageErrors.Describe(502, null, null));
        Assert.Equal(AuthPageErrors.UnavailableMessage, AuthPageErrors.Describe(504, "", null));
    }

    [Fact]
    public void Api_failure_messages_map_expected_client_failures()
    {
        Assert.True(ApiFailureMessages.IsExpected(new MadreseAIApiException("x")));
        Assert.True(ApiFailureMessages.IsExpected(new HttpRequestException("network")));
        Assert.True(ApiFailureMessages.IsExpected(new TaskCanceledException("timeout")));
        Assert.False(ApiFailureMessages.IsExpected(new InvalidOperationException("bug")));

        Assert.Equal("پیام سرویس", ApiFailureMessages.From(new MadreseAIApiException("پیام سرویس")));
        Assert.Equal(ApiFailureMessages.Timeout, ApiFailureMessages.From(new TaskCanceledException()));
        Assert.Equal(ApiFailureMessages.Network, ApiFailureMessages.From(new HttpRequestException()));
    }

    [Fact]
    public async Task Error_middleware_skips_writing_when_client_aborted()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var context = new DefaultHttpContext();
        context.RequestAborted = cts.Token;
        context.Response.Body = new MemoryStream();
        var middleware = new ErrorHandlingMiddleware(
            _ => throw new OperationCanceledException(cts.Token),
            NullLogger<ErrorHandlingMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        Assert.False(context.Response.HasStarted);
        Assert.Equal(0, context.Response.Body.Length);
    }

    [Fact]
    public async Task Error_middleware_maps_non_aborted_timeouts_to_persian_500()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        var middleware = new ErrorHandlingMiddleware(
            _ => throw new OperationCanceledException("upstream timeout"),
            NullLogger<ErrorHandlingMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        using var json = System.Text.Json.JsonDocument.Parse(await reader.ReadToEndAsync());
        Assert.Contains("خطای غیرمنتظره‌ای پیش آمد", json.RootElement.GetProperty("error").GetString());
    }
}
