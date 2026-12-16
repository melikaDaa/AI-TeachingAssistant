namespace AI.TeachingAssistant.Application.Common;

/// <summary>
/// Configurable price of one model: micros of account currency per input/output token.
/// Values come only from configuration (<c>AI:Pricing:Models</c>); nothing is hard-coded and
/// no price is ever invented. An empty catalog means "every model is unpriced".
/// </summary>
public sealed class AiPriceEntry
{
    public string Model { get; set; } = string.Empty;

    /// <summary>Micros per input (prompt) token. Zero means free/unpriced.</summary>
    public decimal InputMicrosPerToken { get; set; }

    /// <summary>Micros per output (completion) token. Zero means free/unpriced.</summary>
    public decimal OutputMicrosPerToken { get; set; }
}

/// <summary>
/// Price table bound from configuration. Matching is ordinal, case-insensitive on the model id
/// exactly as it appears in the gateway response or provider configuration.
/// </summary>
public sealed class AiPriceCatalog
{
    public const string SectionName = "AI:Pricing";

    public List<AiPriceEntry> Models { get; set; } = new();

    public AiPriceEntry? Find(string? model) =>
        string.IsNullOrWhiteSpace(model)
            ? null
            : Models.FirstOrDefault(x => string.Equals(x.Model, model, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Estimated cost in micros for a completed call. Returns <c>(null, false)</c> when the model
    /// is unknown or no token usage was reported — an unknown price is never presented as zero.
    /// </summary>
    public (long? Micros, bool Known) Estimate(string? model, int promptTokens, int completionTokens)
    {
        var entry = Find(model);
        if (entry is null || (promptTokens <= 0 && completionTokens <= 0)) return (null, false);
        var micros = promptTokens * entry.InputMicrosPerToken + completionTokens * entry.OutputMicrosPerToken;
        if (micros < 0) return (null, false);
        return ((long)Math.Round(micros, 0, MidpointRounding.AwayFromZero), true);
    }
}
