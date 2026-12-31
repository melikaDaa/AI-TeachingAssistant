using System.Net;
using System.Text;
using AI.TeachingAssistant.Infrastructure.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AI.TeachingAssistant.Tests;

public sealed class MelipayamakOtpSenderTests
{
    private const string Endpoint = "https://api.payamak-panel.com/post/send.asmx/SendByBaseNumber";

    [Fact]
    public async Task Pattern_send_posts_json_with_credentials_variables_and_body_id()
    {
        var handler = new CaptureHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"d\":\"1234567890123456\"}", Encoding.UTF8, "application/json")
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.payamak-panel.com/") };
        var sender = Create(http);
        await sender.SendAsync("09123456789", "482193");

        Assert.Equal("POST", handler.Method);
        Assert.Equal(Endpoint, handler.Uri);
        Assert.Equal("application/json", handler.ContentType);
        Assert.Contains("\"username\":\"testuser\"", handler.Body);
        Assert.Contains("\"password\":\"testpass\"", handler.Body);
        Assert.Contains("\"to\":\"09123456789\"", handler.Body);
        Assert.Contains("\"text\":[\"482193\"]", handler.Body);
        Assert.Contains("\"bodyId\":4242", handler.Body);
    }

    [Theory]
    [InlineData("09123456789", "09123456789")]
    [InlineData("+989351112233", "09351112233")]
    [InlineData("00989191234567", "09191234567")]
    [InlineData("9121110000", "09121110000")]
    public async Task Mobile_is_sent_in_melipayamak_leading_zero_form(string input, string expected)
    {
        var handler = new CaptureHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"d\":\"1234567890123456\"}", Encoding.UTF8, "application/json")
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.payamak-panel.com/") };
        await Create(http).SendAsync(input, "482193");
        Assert.Contains($"\"to\":\"{expected}\"", handler.Body);
    }

    [Theory]
    // ASMX JSON wrapper {"d": "<ReturnValue>"} — documented SendByBaseNumber outcomes.
    [InlineData(HttpStatusCode.OK, "{\"d\":\"0\"}", false)]       // bad credentials / ApiKey
    [InlineData(HttpStatusCode.OK, "{\"d\":\"2\"}", false)]       // insufficient credit
    [InlineData(HttpStatusCode.OK, "{\"d\":\"6\"}", true)]        // system updating
    [InlineData(HttpStatusCode.OK, "{\"d\":\"7\"}", false)]       // filtered word
    [InlineData(HttpStatusCode.OK, "{\"d\":\"11\"}", false)]      // not sent
    [InlineData(HttpStatusCode.OK, "{\"d\":\"-4\"}", false)]      // bodyId not approved
    [InlineData(HttpStatusCode.OK, "{\"d\":\"-110\"}", false)]    // ApiKey required instead of password
    [InlineData(HttpStatusCode.OK, "{\"d\":\"-109\"}", false)]    // allowed IP must be configured
    [InlineData(HttpStatusCode.BadRequest, "{\"d\":\"-4\"}", false)]        // 4xx + documented error -> non-transient
    [InlineData(HttpStatusCode.ServiceUnavailable, "{\"d\":\"1234567890123456\"}", true)]
    [InlineData(HttpStatusCode.OK, "<html>gateway error</html>", true)]
    public async Task Rejected_responses_are_not_reported_as_success(HttpStatusCode httpStatus, string body, bool transient)
    {
        var handler = new CaptureHandler(new HttpResponseMessage(httpStatus)
        {
            Content = new StringContent(body, Encoding.UTF8,
                httpStatus == HttpStatusCode.OK && body.StartsWith('{') ? "application/json" : "text/html")
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.payamak-panel.com/") };
        var error = await Assert.ThrowsAsync<MelipayamakDeliveryException>(() => Create(http).SendAsync("09123456789", "482193"));
        Assert.Equal(transient, error.IsTransient);
    }

    [Fact]
    public async Task Network_errors_are_transient_and_do_not_leak_secrets()
    {
        var handler = new ThrowingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.payamak-panel.com/") };
        var error = await Assert.ThrowsAsync<MelipayamakDeliveryException>(() => Create(http).SendAsync("09123456789", "482193"));
        Assert.True(error.IsTransient);
        Assert.DoesNotContain("testpass", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("testuser", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "testpass", 4242)]
    [InlineData("testuser", "", 4242)]
    [InlineData("testuser", "testpass", 0)]
    public async Task Missing_configuration_fails_before_network_call(string username, string password, long bodyId)
    {
        var handler = new CaptureHandler(new HttpResponseMessage(HttpStatusCode.OK));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.payamak-panel.com/") };
        var error = await Assert.ThrowsAsync<MelipayamakDeliveryException>(
            () => Create(http, username, password, bodyId).SendAsync("09123456789", "482193"));
        Assert.False(error.IsTransient);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Plain_xml_as_envelope_is_parsed_as_success()
    {
        // ASMX may answer with the SOAP/XML envelope when JSON negotiation is not applied.
        var xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                  "<soap:Envelope xmlns:soap=\"http://schemas.xmlsoap.org/soap/envelope/\">" +
                  "<soap:Body><SendByBaseNumberResponse xmlns=\"http://tempuri.org/\">" +
                  "<SendByBaseNumberResult>9876543210987654</SendByBaseNumberResult>" +
                  "</SendByBaseNumberResponse></soap:Body></soap:Envelope>";
        var handler = new CaptureHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(xml, Encoding.UTF8, "text/xml")
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.payamak-panel.com/") };
        await Create(http).SendAsync("09123456789", "482193");
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Raw_numeric_rec_id_is_parsed_as_success()
    {
        var handler = new CaptureHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("1234567890123456", Encoding.UTF8, "text/plain")
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.payamak-panel.com/") };
        await Create(http).SendAsync("09123456789", "482193");
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    // Documented success is a recId of more than 15 digits; smaller positives are never trusted.
    [InlineData("123456", false)]   // below the documented recId size -> failure, not success
    [InlineData("1", false)]        // undocumented small positive
    [InlineData("-110", false)]     // ApiKey required instead of password
    [InlineData("6", true)]         // system updating
    public async Task Raw_values_below_the_rec_id_threshold_are_not_success(string rawBody, bool transient)
    {
        var handler = new CaptureHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(rawBody, Encoding.UTF8, "text/plain")
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.payamak-panel.com/") };
        var error = await Assert.ThrowsAsync<MelipayamakDeliveryException>(() => Create(http).SendAsync("09123456789", "482193"));
        Assert.Equal(transient, error.IsTransient);
    }

    [Theory]
    [InlineData("{\"ReturnValue\":\"-110\"}", false)]     // ApiKey required
    [InlineData("{\"ReturnValue\":\"6\"}", true)]         // system updating
    [InlineData("{\"other\":1}", true)]                   // unparseable -> transient
    [InlineData("\"ok\"", true)]                          // non-object JSON root must not throw
    [InlineData("[1,2]", true)]                           // non-object JSON root must not throw
    [InlineData("true", true)]                            // non-object JSON root must not throw
    public async Task Alternate_response_shapes_are_classified_correctly(string body, bool transient)
    {
        var handler = new CaptureHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.payamak-panel.com/") };
        var error = await Assert.ThrowsAsync<MelipayamakDeliveryException>(() => Create(http).SendAsync("09123456789", "482193"));
        Assert.Equal(transient, error.IsTransient);
    }

    [Fact]
    public async Task Rest_style_return_value_envelope_is_parsed_as_success()
    {
        var handler = new CaptureHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"ReturnValue\":\"9876543210987654\"}", Encoding.UTF8, "application/json")
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.payamak-panel.com/") };
        await Create(http).SendAsync("09123456789", "482193");
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Insecure_or_missing_base_address_fails_before_network_call()
    {
        var handler = new CaptureHandler(new HttpResponseMessage(HttpStatusCode.OK));
        using var httpInsecure = new HttpClient(handler) { BaseAddress = new Uri("http://api.payamak-panel.com/") };
        var insecureError = await Assert.ThrowsAsync<MelipayamakDeliveryException>(
            () => Create(httpInsecure).SendAsync("09123456789", "482193"));
        Assert.False(insecureError.IsTransient);

        using var httpMissing = new HttpClient(handler); // no BaseAddress at all
        var missingError = await Assert.ThrowsAsync<MelipayamakDeliveryException>(
            () => Create(httpMissing).SendAsync("09123456789", "482193"));
        Assert.False(missingError.IsTransient);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Timeouts_are_transient()
    {
        var handler = new TimingOutHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.payamak-panel.com/") };
        var error = await Assert.ThrowsAsync<MelipayamakDeliveryException>(() => Create(http).SendAsync("09123456789", "482193"));
        Assert.True(error.IsTransient);
    }

    private static MelipayamakOtpSender Create(HttpClient http, string username = "testuser", string password = "testpass", long bodyId = 4242) =>
        new(http, Options.Create(new MelipayamakOptions { Username = username, Password = password, BodyId = bodyId }), NullLogger<MelipayamakOtpSender>.Instance);

    private sealed class CaptureHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string? Method { get; private set; }
        public string? Uri { get; private set; }
        public string? ContentType { get; private set; }
        public string Body { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Method = request.Method.Method;
            Uri = request.RequestUri?.ToString();
            ContentType = request.Content?.Headers.ContentType?.MediaType;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return response;
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("credentials must not leak"));
    }

    private sealed class TimingOutHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(new TaskCanceledException("simulated timeout"));
    }
}
