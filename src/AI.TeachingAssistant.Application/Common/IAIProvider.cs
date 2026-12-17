namespace AI.TeachingAssistant.Application.Common;

/// <summary>Request to the AI provider. Carries only text; no provider specifics.</summary>
public sealed record AiRequest(
    string SystemPrompt,
    string UserPrompt,
    int MaxTokens = 2000,
    double Temperature = 0.7,
    int MaxInputTokens = 0);

/// <summary>
/// Token accounting reported by the provider for one call. Nullable on <see cref="AiResponse"/>
/// because not every provider/gateway returns usage (the offline mock never does);
/// it is never invented when the provider omits it.
/// </summary>
public sealed record AiUsage(int PromptTokens, int CompletionTokens, int TotalTokens);

/// <summary>
/// Raw text response from the AI provider, with optional token accounting and the
/// identity of the provider/model that actually answered. <see cref="FinishReason"/> is the
/// gateway's own stop reason (null when the gateway omits it) so truncation can be detected
/// instead of being mistaken for normal content.
/// </summary>
public sealed record AiResponse(
    string Content,
    AiUsage? Usage = null,
    string? Provider = null,
    string? Model = null,
    string? FinishReason = null,
    int RequestedMaxTokens = 0);

/// <summary>
/// Thrown when an AI call fails (timeout, network, rate limit, empty response, ...).
/// <see cref="IsTransient"/> marks failures worth one retry (timeout, network, 429, 5xx);
/// deterministic failures (missing key, auth) fail immediately.
/// </summary>
public class AiProviderException : Exception
{
    public bool IsTransient { get; }
    public AiProviderFailureKind FailureKind { get; }

    public AiProviderException(string message, Exception? inner = null, bool isTransient = false,
        AiProviderFailureKind failureKind = AiProviderFailureKind.Other)
        : base(message, inner) { IsTransient = isTransient; FailureKind = failureKind; }
}

public enum AiProviderFailureKind { Other, Network, Timeout, Server, RateLimited }

/// <summary>
/// Provider-agnostic AI abstraction. The application only ever talks to this interface, so the
/// concrete provider (mock, OpenAI-compatible, Gemini, Iranian gateways, ...) is replaceable.
/// Implementations must be thread-safe.
/// </summary>
public interface IAIProvider
{
    /// <summary>Human-friendly provider name for logs and diagnostics.</summary>
    string Name { get; }

    /// <summary>
    /// Stable provider identifier persisted with usage records (e.g. "mock", "xkiro"),
    /// independent of display names or model choices. A default keeps lightweight test doubles
    /// source-compatible; real providers override it with a meaningful id.
    /// </summary>
    string ProviderId => "unknown";

    Task<AiResponse> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default);
}
