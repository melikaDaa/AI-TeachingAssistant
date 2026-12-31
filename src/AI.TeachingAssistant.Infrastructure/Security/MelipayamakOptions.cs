namespace AI.TeachingAssistant.Infrastructure.Security;

public sealed class MelipayamakOptions
{
    public const string SectionName = "Melipayamak";
    /// <summary>Shared-service webservice endpoint (same backend the Melipayamak console wraps).</summary>
    public string BaseUrl { get; set; } = "https://api.payamak-panel.com/";
    /// <summary>Panel username (also the console login username).</summary>
    public string Username { get; set; } = string.Empty;
    /// <summary>Panel API Key. SendByBaseNumber requires the ApiKey here instead of the panel
    /// password (documented error -110).</summary>
    public string Password { get; set; } = string.Empty;
    /// <summary>Approved pattern (پترن) code — the bodyId of the pre-approved template text
    /// created under "ابزار ویژه → وب‌سرویس خدماتی" in the panel.</summary>
    public long BodyId { get; set; }
}
