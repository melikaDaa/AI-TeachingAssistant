using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AI.TeachingAssistant.Web.Services;

public static class AuthPageErrors
{
    public const string TimeoutMessage = "زمان پاسخ‌گویی سرور طولانی شد. لطفاً اتصال اینترنت را بررسی کنید و دوباره تلاش کنید.";
    public const string NetworkMessage = "ارتباط با سرور برقرار نشد. لطفاً اتصال اینترنت را بررسی کنید و دوباره تلاش کنید.";
    public const string RateLimitMessage = "درخواست‌های زیادی ارسال شده است. لطفاً کمی صبر کنید و دوباره تلاش کنید.";
    public const string UnavailableMessage = "سرور موقتاً در دسترس نیست. لطفاً چند لحظه صبر کنید و دوباره تلاش کنید.";
    public const string GenericFailureMessage = "درخواست انجام نشد. اطلاعات واردشده را بررسی کنید.";

    /// <summary>
    /// Maps a browser-side auth request result (status + optional JS error tag) to a friendly Persian message.
    /// Status 0 means the request never produced an HTTP response (offline or timeout).
    /// </summary>
    public static string Describe(int status, string? body, string? error)
    {
        if (status == 0)
            return string.Equals(error, "timeout", StringComparison.OrdinalIgnoreCase) ? TimeoutMessage : NetworkMessage;
        if (status == 429)
            return RateLimitMessage;
        if (status is 502 or 503 or 504)
        {
            // Surface the server's specific Persian message (e.g. a missing-config hint) when
            // present; only fall back to the generic text when the body carries no error.
            var text = Read(body);
            return text == GenericFailureMessage ? UnavailableMessage : text;
        }
        return Read(body);
    }

    public static string Read(string? body)
    {
        try
        {
            var result = JsonSerializer.Deserialize<ErrorResponse>(body ?? "", JsonOptions);
            return result?.Error ?? GenericFailureMessage;
        }
        catch { return GenericFailureMessage; }
    }

    public static async Task<string> ReadAsync(HttpResponseMessage response)
    {
        try
        {
            var result = await response.Content.ReadFromJsonAsync<ErrorResponse>(JsonOptions);
            return result?.Error ?? "درخواست انجام نشد. اطلاعات واردشده را بررسی کنید.";
        }
        catch { return "درخواست انجام نشد. اطلاعات واردشده را بررسی کنید."; }
    }
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private sealed record ErrorResponse(string? Error);
}
