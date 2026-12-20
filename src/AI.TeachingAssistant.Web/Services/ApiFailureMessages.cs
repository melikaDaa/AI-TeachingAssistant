namespace AI.TeachingAssistant.Web.Services;

/// <summary>Friendly Persian messages for expected API/transport failures in Blazor pages.</summary>
public static class ApiFailureMessages
{
    public const string Timeout = "زمان پاسخ‌گویی سامانه طولانی شد. لطفاً اتصال اینترنت را بررسی کنید و دوباره تلاش کنید.";
    public const string Network = "ارتباط با سامانه برقرار نشد. لطفاً اتصال اینترنت را بررسی کنید و دوباره تلاش کنید.";
    public const string Generic = "در انجام درخواست مشکلی پیش آمد. لطفاً دوباره تلاش کنید.";

    /// <summary>True for failures that should be shown in page error state rather than crash the circuit.</summary>
    public static bool IsExpected(Exception exception) =>
        exception is MadreseAIApiException or HttpRequestException or OperationCanceledException;

    public static string From(Exception exception) => exception switch
    {
        MadreseAIApiException => exception.Message,
        OperationCanceledException => Timeout,
        HttpRequestException => Network,
        _ => Generic,
    };
}
