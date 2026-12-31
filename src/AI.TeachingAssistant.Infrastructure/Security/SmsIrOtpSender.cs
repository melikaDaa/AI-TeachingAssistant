using System.Net;
using System.Text;
using System.Text.Json;
using AI.TeachingAssistant.Application.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AI.TeachingAssistant.Infrastructure.Security;

/// <summary>SMS.ir Verify adapter (POST api.sms.ir/v1/send/verify, X-API-KEY header, body status==1 success).
/// Contract per https://sms.ir/rest-api/. Secrets and OTP values are never logged.</summary>
public sealed class SmsIrOtpSender : IPhoneOtpSender
{
    private readonly HttpClient _http;
    private readonly SmsIrOptions _options;
    private readonly ILogger<SmsIrOtpSender> _logger;

    public SmsIrOtpSender(HttpClient http, IOptions<SmsIrOptions> options, ILogger<SmsIrOtpSender> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
    }

    public async Task SendAsync(string phoneNumber, string code, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey) || _options.TemplateId <= 0 ||
            string.IsNullOrWhiteSpace(_options.TokenParameterName) ||
            _http.BaseAddress is null || !string.Equals(_http.BaseAddress.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new SmsIrDeliveryException("SMS.ir configuration is incomplete or insecure.", false);

        // The service stores E.164/local forms; SMS.ir Verify expects 912… (no leading 0 / +98 / 0098).
        var mobile = ToSmsIrMobile(phoneNumber);
        using var request = new HttpRequestMessage(HttpMethod.Post, "send/verify")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    mobile,
                    templateId = _options.TemplateId,
                    parameters = new[] { new { name = _options.TokenParameterName, value = code } },
                }),
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.TryAddWithoutValidation("X-API-KEY", _options.ApiKey);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("SMS.ir OTP network error: {ErrorType}", ex.GetType().Name);
            throw new SmsIrDeliveryException("SMS.ir is temporarily unavailable.", true);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("SMS.ir OTP request timed out.");
            throw new SmsIrDeliveryException("SMS.ir request timed out.", true);
        }

        using (response)
        {
            var (status, serviceMessage) = await TryReadStatusAsync(response, cancellationToken);
            // Official contract: HTTP 200 + body {"status":1}. Codes 0/20 are the transient
            // system/rate cases; every other documented code (bad key 10-14, template 113/117, …)
            // needs configuration or panel action, not a retry.
            if (!response.IsSuccessStatusCode || status != 1)
            {
                var httpCode = (int)response.StatusCode;
                var retryable = httpCode is 408 or 429 || httpCode >= 500 ||
                    status is null or 0 or 20;
                _logger.LogWarning("SMS.ir rejected OTP delivery. HttpStatus={HttpStatus}, ServiceStatus={ServiceStatus}, ServiceMessage={ServiceMessage}",
                    httpCode, status, serviceMessage);
                throw new SmsIrDeliveryException("SMS.ir did not accept the OTP request.", retryable);
            }
        }
    }

    /// <summary>SMS.ir Verify sample payloads use 912…/919… (no leading 0, +98 or 0098 prefix).</summary>
    private static string ToSmsIrMobile(string phoneNumber)
    {
        // +98 912 345 6789 → 9123456789 (country code already followed by the leading 9).
        if (phoneNumber.StartsWith("+98", StringComparison.Ordinal)) return phoneNumber[3..];
        if (phoneNumber.StartsWith("0098", StringComparison.Ordinal)) return phoneNumber[4..];
        if (phoneNumber.StartsWith('0')) return phoneNumber[1..];
        return phoneNumber;
    }

    private static async Task<(long? Status, string? Message)> TryReadStatusAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = document.RootElement;
            var status = root.TryGetProperty("status", out var statusNode) && statusNode.TryGetInt64(out var value)
                ? value
                : (long?)null;
            var message = root.TryGetProperty("message", out var messageNode) &&
                messageNode.ValueKind == JsonValueKind.String
                ? messageNode.GetString()
                : null;
            return (status, message);
        }
        catch (JsonException) { return (null, null); }
    }
}

public sealed class SmsIrDeliveryException(string message, bool isTransient) : Exception(message)
{
    public bool IsTransient { get; } = isTransient;
}
