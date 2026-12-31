using System.Net;
using System.Text;
using AI.TeachingAssistant.Infrastructure.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AI.TeachingAssistant.Tests;

public sealed class SmsIrOtpSenderTests
{
    [Fact]
    public async Task Verify_posts_mobile_template_and_token_with_x_api_key_header_to_documented_endpoint()
    {
        var handler = new CaptureHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"status\":1,\"message\":\"موفق\",\"data\":{\"messageId\":89545112,\"cost\":1.0}}", Encoding.UTF8, "application/json")
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.sms.ir/v1/") };
        var sender = Create(http);
        await sender.SendAsync("+989123456789", "482193");

        Assert.Equal("POST", handler.Method);
        Assert.Equal("https://api.sms.ir/v1/send/verify", handler.Uri);
        Assert.Equal("application/json", handler.ContentType);
        Assert.Equal("test-api-key", handler.ApiKeyHeader);
        Assert.Contains("\"mobile\":\"9123456789\"", handler.Body);
        Assert.Contains("\"templateId\":105234", handler.Body);
        Assert.Contains("\"name\":\"token\"", handler.Body);
        Assert.Contains("\"value\":\"482193\"", handler.Body);
    }

    [Theory]
    [InlineData("09123456789", "9123456789")]
    [InlineData("+989351112233", "9351112233")]
    [InlineData("00989191234567", "9191234567")]
    [InlineData("9121110000", "9121110000")]
    public async Task Mobile_is_sent_in_smsir_no_prefix_form(string input, string expected)
    {
        var handler = new CaptureHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"status\":1}", Encoding.UTF8, "application/json")
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.sms.ir/v1/") };
        await Create(http).SendAsync(input, "482193");
        Assert.Contains($"\"mobile\":\"{expected}\"", handler.Body);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "{\"status\":117,\"message\":\"متن ارسال شده مورد تایید نمی باشد\"}", false)]
    [InlineData(HttpStatusCode.Unauthorized, "{\"status\":10,\"message\":\"کلید وب سرویس نامعتبر است\"}", false)]
    [InlineData(HttpStatusCode.OK, "{\"status\":0,\"message\":\"مشکلی در سامانه رخ داده است\"}", true)]
    [InlineData(HttpStatusCode.OK, "{\"status\":20,\"message\":\"تعداد درخواست بیش از حد مجاز است\"}", true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{\"status\":1}", true)]
    [InlineData(HttpStatusCode.OK, "<html>gateway error</html>", true)]
    public async Task Rejected_responses_are_not_reported_as_success(HttpStatusCode httpStatus, string body, bool transient)
    {
        var handler = new CaptureHandler(new HttpResponseMessage(httpStatus)
        {
            Content = new StringContent(body, Encoding.UTF8, httpStatus == HttpStatusCode.OK && body.StartsWith('{') ? "application/json" : "text/html")
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.sms.ir/v1/") };
        var error = await Assert.ThrowsAsync<SmsIrDeliveryException>(() => Create(http).SendAsync("09123456789", "482193"));
        Assert.Equal(transient, error.IsTransient);
    }

    [Fact]
    public async Task Network_errors_are_transient_and_do_not_leak_secrets()
    {
        var handler = new ThrowingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.sms.ir/v1/") };
        var error = await Assert.ThrowsAsync<SmsIrDeliveryException>(() => Create(http).SendAsync("09123456789", "482193"));
        Assert.True(error.IsTransient);
        Assert.DoesNotContain("secret", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("test-api-key", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", 105234)]
    [InlineData("test-api-key", 0)]
    public async Task Missing_configuration_fails_before_network_call(string apiKey, long templateId)
    {
        var handler = new CaptureHandler(new HttpResponseMessage(HttpStatusCode.OK));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.sms.ir/v1/") };
        var error = await Assert.ThrowsAsync<SmsIrDeliveryException>(() => Create(http, apiKey, templateId).SendAsync("09123456789", "482193"));
        Assert.False(error.IsTransient);
        Assert.Equal(0, handler.Calls);
    }

    private static SmsIrOtpSender Create(HttpClient http, string key = "test-api-key", long templateId = 105234) =>
        new(http, Options.Create(new SmsIrOptions { ApiKey = key, TemplateId = templateId }), NullLogger<SmsIrOtpSender>.Instance);

    private sealed class CaptureHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string? Method { get; private set; }
        public string? Uri { get; private set; }
        public string? ContentType { get; private set; }
        public string? ApiKeyHeader { get; private set; }
        public string Body { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Method = request.Method.Method;
            Uri = request.RequestUri?.ToString();
            ContentType = request.Content?.Headers.ContentType?.MediaType;
            ApiKeyHeader = request.Headers.TryGetValues("X-API-KEY", out var values) ? values.FirstOrDefault() : null;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return response;
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("api key must not leak"));
    }
}
