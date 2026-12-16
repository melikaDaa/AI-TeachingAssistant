namespace AI.TeachingAssistant.Application.Common;

/// <summary>
/// One section's real AI consumption, aggregated across every provider attempt of that section.
/// This is the single measurement record carried from the provider up to usage persistence —
/// no parallel accounting path exists. All numbers come from the provider's own <c>usage</c>;
/// nothing is estimated here when the provider omits it (the offline mock reports none).
/// </summary>
public sealed record AiCallMetrics(
    int PromptTokens = 0,
    int CompletionTokens = 0,
    int TotalTokens = 0,
    int Attempts = 0,
    long DurationMs = 0,
    string? Provider = null,
    string? Model = null,
    string? FinishReason = null,
    int RequestedMaxTokens = 0,
    bool Truncated = false,
    int? LessonId = null,
    long? GenerationJobId = null,
    string? Operation = null)
{
    public IReadOnlyList<AiModelUsage> ModelUsage { get; init; } = Array.Empty<AiModelUsage>();
    /// <summary>Configured input-token ceiling applied to this call (0 when uncapped).</summary>
    public int RequestedMaxInputTokens { get; init; }
    /// <summary>True when the gateway reported a token budget at all.</summary>
    public bool HasUsage => TotalTokens > 0 || PromptTokens > 0 || CompletionTokens > 0;

    /// <summary>
    /// Canonical truncation test for OpenAI-compatible stop reasons. Kept here so the
    /// application layer can act on it without depending on a concrete provider.
    /// </summary>
    public static bool IsTruncatedFinishReason(string? finishReason) =>
        string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(finishReason, "max_tokens", StringComparison.OrdinalIgnoreCase);
}

public sealed record AiModelUsage(string? Provider, string? Model, int PromptTokens, int CompletionTokens, int TotalTokens);
