namespace AI.TeachingAssistant.Application.Common;

public sealed class UsageOptions
{
    public const string SectionName = "Usage";
    public bool Enabled { get; set; } = true;
    public int DailyTextUnits { get; set; } = 120;
    public int DailyImageUnits { get; set; } = 24;
    public int TextSectionUnits { get; set; } = 1;
    public int RegenerateUnits { get; set; } = 1;
    public int ImageUnits { get; set; } = 1;
    public int WarningPercent { get; set; } = 80;
    public int ShortWindowRequests { get; set; } = 8;
    public int ShortWindowMinutes { get; set; } = 1;
    public int ResetUtcHour { get; set; }
    public int ReservationLeaseMinutes { get; set; } = 120;
    public int ReconciliationIntervalMinutes { get; set; } = 5;
    public int LeaseHeartbeatSeconds { get; set; } = 30;
    public string WorkerId { get; set; } = string.Empty;

    // ---------- High-5: regeneration limits ----------
    /// <summary>Maximum successful regenerations per teacher per reset day. 0 = unlimited.</summary>
    public int DailyRegenerateLimit { get; set; } = 12;
    /// <summary>Maximum successful regenerations per lesson per reset day. 0 = unlimited.</summary>
    public int LessonRegenerateLimit { get; set; } = 4;

    // ---------- High-7: token and budget ceilings ----------
    /// <summary>Hard ceiling for one provider call. 0 = unlimited.</summary>
    public int MaxPromptTokensPerOperation { get; set; } = 12000;
    public int MaxCompletionTokensPerOperation { get; set; } = 8000;
    public int MaxTotalTokensPerOperation { get; set; } = 20000;
    /// <summary>Rolling daily/monthly ceilings across all operations. 0 = unlimited.</summary>
    public int DailyTokenLimit { get; set; } = 400000;
    public int MonthlyTokenLimit { get; set; } = 8000000;
    /// <summary>Money budgets in micros. 0 = unlimited; unknown prices never count as zero cost.</summary>
    public long DailyBudgetMicros { get; set; }
    public long MonthlyBudgetMicros { get; set; }
    /// <summary>Model whose configured price is used for the pre-call budget reservation.</summary>
    public string PricingModel { get; set; } = string.Empty;

    // ---------- High-4: per-content-type token caps ----------
    public Dictionary<string, int> MaxOutputTokensBySection { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["lesson-plan"] = 2400,
        ["content"] = 2200,
        ["activity"] = 1600,
        ["quiz"] = 2000,
        ["image-prompt"] = 1400,
        ["video-prompt"] = 1400,
    };
    public Dictionary<string, int> MaxInputTokensBySection { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["lesson-plan"] = 6000,
        ["content"] = 6000,
        ["activity"] = 5000,
        ["quiz"] = 6000,
        ["image-prompt"] = 4000,
        ["video-prompt"] = 4000,
    };
    /// <summary>Explicit regenerate overrides. Missing keys reuse the normal section policy.</summary>
    public Dictionary<string, int> RegenerateMaxOutputTokensBySection { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> RegenerateMaxInputTokensBySection { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public int OutputTokensFor(string sectionKey, bool regenerate)
    {
        var value = regenerate && RegenerateMaxOutputTokensBySection.TryGetValue(sectionKey, out var regenerated)
            ? regenerated
            : MaxOutputTokensBySection.TryGetValue(sectionKey, out var configured) ? configured : 2000;
        value = Math.Max(1, value);
        // Per-operation ceiling always wins over a section policy (High-7).
        return MaxCompletionTokensPerOperation > 0 ? Math.Min(value, MaxCompletionTokensPerOperation) : value;
    }

    public int InputTokensFor(string sectionKey, bool regenerate)
    {
        var value = regenerate && RegenerateMaxInputTokensBySection.TryGetValue(sectionKey, out var regenerated)
            ? regenerated
            : MaxInputTokensBySection.TryGetValue(sectionKey, out var configured) ? configured : 4000;
        value = Math.Max(1, value);
        return MaxPromptTokensPerOperation > 0 ? Math.Min(value, MaxPromptTokensPerOperation) : value;
    }

    /// <summary>Combined per-call budget. The output side shrinks so the configured total ceiling
    /// is never exceeded even when both input and output have their own generous caps.</summary>
    public int TotalTokensFor(string sectionKey, bool regenerate)
    {
        var input = InputTokensFor(sectionKey, regenerate);
        var output = OutputTokensFor(sectionKey, regenerate);
        if (MaxTotalTokensPerOperation > 0 && input + output > MaxTotalTokensPerOperation)
            output = Math.Max(1, MaxTotalTokensPerOperation - input);
        return input + output;
    }
}
