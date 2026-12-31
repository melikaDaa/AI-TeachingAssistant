using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using AI.TeachingAssistant.Application.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AI.TeachingAssistant.Infrastructure.Security;

/// <summary>Melipayamak shared service-line pattern adapter (SendByBaseNumber:
/// POST {BaseUrl}post/send.asmx/SendByBaseNumber with a JSON body {username, password(ApiKey),
/// text:[…], to, bodyId}; the approved template text is filled server-side and sent from the
/// shared service line, so it reaches blacklisted numbers too).
/// Contract per https://melipayamak.com/api/sendbybasenumber/ (the method the Melipayamak
/// console exposes as "ارسال از خط خدماتی با الگو"). Secrets and OTP values are never logged.</summary>
public sealed class MelipayamakOtpSender : IPhoneOtpSender
{
    private readonly HttpClient _http;
    private readonly MelipayamakOptions _options;
    private readonly ILogger<MelipayamakOtpSender> _logger;

    public MelipayamakOtpSender(HttpClient http, IOptions<MelipayamakOptions> options, ILogger<MelipayamakOtpSender> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
    }

    public async Task SendAsync(string phoneNumber, string code, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.Username) || string.IsNullOrWhiteSpace(_options.Password) ||
            _options.BodyId <= 0 ||
            _http.BaseAddress is null || !string.Equals(_http.BaseAddress.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new MelipayamakDeliveryException("Melipayamak configuration is incomplete or insecure.", false);

        // Melipayamak expects 0912… (leading zero, no +98 / 0098).
        var mobile = ToMelipayamakMobile(phoneNumber);
        if (mobile is null)
            throw new MelipayamakDeliveryException("Phone number format is not supported by Melipayamak.", false);

        // ASMX non-WSDL invocation: JSON in, {"d": "<ReturnValue>"} out.
        var payload = JsonSerializer.Serialize(new
        {
            username = _options.Username,
            password = _options.Password,
            text = new[] { code },
            to = mobile,
            bodyId = _options.BodyId,
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, "post/send.asmx/SendByBaseNumber")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("Melipayamak OTP network error: {ErrorType}", ex.GetType().Name);
            throw new MelipayamakDeliveryException("Melipayamak is temporarily unavailable.", true);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Melipayamak OTP request timed out.");
            throw new MelipayamakDeliveryException("Melipayamak request timed out.", true);
        }

        using (response)
        {
            var returnValue = await TryReadReturnValueAsync(response, cancellationToken);
            // Official contract (melipayamak.com/api/sendbybasenumber/): success = recId of more
            // than 15 digits. Every documented outcome (bad credentials 0, insufficient credit 2,
            // system updating 6, filtered text 7, unapproved bodyId -4, ApiKey required -110, …)
            // is smaller than that and must not be mistaken for a recId.
            if (!response.IsSuccessStatusCode || returnValue is not >= MinimumRecId)
            {
                var httpCode = (int)response.StatusCode;
                var retryable = httpCode is 408 or 429 || httpCode >= 500 || returnValue is null or 6;
                var knownError = returnValue is not null && IsKnownError(returnValue.Value);
                _logger.LogWarning(
                    "Melipayamak rejected OTP delivery. HttpStatus={HttpStatus}, ReturnValue={ReturnValue}, KnownError={KnownError}",
                    httpCode, returnValue, knownError);
                throw new MelipayamakDeliveryException("Melipayamak did not accept the OTP request.", retryable);
            }
        }
    }

    /// <summary>Documented success is a recId of more than 15 digits (10^15 and above).</summary>
    private const long MinimumRecId = 1_000_000_000_000_000;

    /// <summary>Melipayamak documented SendByBaseNumber error codes
    /// (see melipayamak.com/api/sendbybasenumber/).</summary>
    private static bool IsKnownError(long value) => value is
        0 or 2 or 6 or 7 or 10 or 11 or 12 or 16 or 17 or 18 or 19 or
        -1 or -2 or -3 or -4 or -5 or -6 or -7 or -10 or -108 or -109 or -110 or -111;

    /// <summary>Melipayamak samples use 0912… (leading zero, no +98 or 0098 prefix).</summary>
    private static string? ToMelipayamakMobile(string phoneNumber)
    {
        if (phoneNumber.StartsWith("+98", StringComparison.Ordinal)) return "0" + phoneNumber[3..];
        if (phoneNumber.StartsWith("0098", StringComparison.Ordinal)) return "0" + phoneNumber[4..];
        if (phoneNumber.StartsWith('0')) return phoneNumber;
        if (phoneNumber.StartsWith('9')) return "0" + phoneNumber;
        return null;
    }

    private static async Task<long?> TryReadReturnValueAsync(HttpResponseMessage response, CancellationToken ct)
    {
        string body;
        try
        {
            body = await response.Content.ReadAsStringAsync(ct);
        }
        catch (IOException) { return null; }
        body = body.Trim();
        if (body.Length == 0) return null;

        // Raw recId/error text (e.g. "123456" or "-110").
        if (long.TryParse(body, out var raw)) return raw;

        // SOAP/XML envelope: <SendByBaseNumberResult>…</SendByBaseNumberResult>.
        if (body.StartsWith('<'))
        {
            try
            {
                var document = XDocument.Parse(body);
                var result = document.Descendants()
                    .FirstOrDefault(e => e.Name.LocalName is "SendByBaseNumberResult" or "SendByBaseNumber4Result");
                return result is not null && long.TryParse(result.Value.Trim(), out var fromXml) ? fromXml : null;
            }
            catch (System.Xml.XmlException) { return null; }
        }

        // JSON: ASMX wrapper {"d": "<recId>"} or {"ReturnValue": <number|string>}.
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            // Non-object roots ("OK", "[1,2]", "true", 1.5) make TryGetProperty throw
            // InvalidOperationException; treat them like any other unparseable body.
            if (root.ValueKind != JsonValueKind.Object) return null;
            foreach (var name in new[] { "d", "ReturnValue" })
            {
                if (!root.TryGetProperty(name, out var node)) continue;
                if (node.ValueKind == JsonValueKind.Number && node.TryGetInt64(out var numeric)) return numeric;
                if (node.ValueKind == JsonValueKind.String && long.TryParse(node.GetString(), out var parsed)) return parsed;
            }
            return null;
        }
        catch (JsonException) { return null; }
    }
}

public sealed class MelipayamakDeliveryException(string message, bool isTransient) : Exception(message)
{
    public bool IsTransient { get; } = isTransient;
}
