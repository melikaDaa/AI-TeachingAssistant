namespace AI.TeachingAssistant.Infrastructure.Security;

public sealed class SmsIrOptions
{
    public const string SectionName = "SmsIr";
    public string BaseUrl { get; set; } = "https://api.sms.ir/v1/";
    public string ApiKey { get; set; } = string.Empty;
    /// <summary>Verify template id approved in the SMS.ir panel for this sender number.</summary>
    public long TemplateId { get; set; }
    /// <summary>Template parameter that carries the code (SMS.ir default: token).</summary>
    public string TokenParameterName { get; set; } = "token";
}
