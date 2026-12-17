using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using AI.TeachingAssistant.Application.Ai;
using AI.TeachingAssistant.Application.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace AI.TeachingAssistant.Infrastructure.Ai;

/// <summary>Configuration for the OpenAI-compatible provider. Comes only from configuration/env vars.</summary>
public sealed class OpenAiCompatibleOptions
{
    public const string SectionName = "AI";

    public string ApiKey { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = "https://api.xkiro.com/v1";
    public string Model { get; set; } = "qwen/qwen3.8-max:free";  // vendor/model — must exist in the gateway catalog

    /// <summary>
    /// Phase 3 controlled failover: used ONLY when the primary model fails with a transient
    /// availability error (timeout / network / 5xx). Same request contract, one bounded
    /// attempt, never for auth/parse/empty failures. Empty (default) = failover disabled.
    /// </summary>
    public string FallbackModel { get; set; } = string.Empty;

    public int TimeoutSeconds { get; set; } = 110;               // xKiro blocks requests at ~95s; keep headroom above it
    public int MaxTokens { get; set; } = 3000;

    /// <summary>
    /// Stable identifier persisted with usage records so cost can later be attributed to the
    /// real gateway ("xkiro", "openai", ...), independent of display names and model ids.
    /// </summary>
    public string ProviderId { get; set; } = "openai-compatible";
}

/// <summary>
/// OpenAI-compatible chat-completions provider. Works with xKiro (https://api.xkiro.com/v1),
/// OpenAI, or any compatible gateway — Base URL and model come from configuration only.
/// The API key never leaves the backend and is never logged.
/// </summary>
public class OpenAiCompatibleProvider : IAIProvider
{
    private static readonly ConcurrentDictionary<string, FailureWindow> FailureWindows = new(StringComparer.Ordinal);
    private readonly HttpClient _http;
    private readonly OpenAiCompatibleOptions _options;
    private readonly ILogger<OpenAiCompatibleProvider>? _logger;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly FailureWindow? _failureWindow;

    public OpenAiCompatibleProvider(HttpClient http, OpenAiCompatibleOptions options, ILogger<OpenAiCompatibleProvider>? logger = null, Func<DateTimeOffset>? utcNow = null, FailureWindow? failureWindow = null)
    {
        _http = http;
        _options = options;
        _logger = logger;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _failureWindow = failureWindow;
    }

    public string Name => $"OpenAI-compatible ({_options.Model})";

    public string ProviderId => _options.ProviderId;

    public async Task<AiResponse> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
            throw new AiProviderException("کلید دسترسی سرویس هوش مصنوعی تنظیم نشده است.");

        // Avoid retaining raw endpoint/model strings indefinitely in the process-wide state map.
        var key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"{_options.BaseUrl.TrimEnd('/')}|{_options.Model}")));
        var window = _failureWindow ?? FailureWindows.GetOrAdd(key, _ => new FailureWindow());
        var fallbackEligible = window.IsOpen(_utcNow());
        try
        {
            return await CompleteWithModelAsync(_options.Model, request, cancellationToken);
        }
        catch (AiProviderException ex) when (IsQualifyingFailure(ex))
        {
            window.RecordFailure(_utcNow());
            if (!CanFallback || (!fallbackEligible && !window.IsOpen(_utcNow()))) throw;
            // Controlled failover only after five network/timeout/5xx failures in ten minutes;
            // 429, caller cancellation and deterministic failures are excluded. One same-request
            // attempt is made against the configured secondary xKiro model — never Mock.
            _logger?.LogWarning(
                "AI failover: primary model {Primary} failed ({Category}); retrying once via fallback model {Fallback}",
                _options.Model,
                ex.IsTransient ? "transient" : "other",
                _options.FallbackModel);
            return await CompleteWithModelAsync(_options.FallbackModel, request, cancellationToken);
        }
    }

    private static bool IsQualifyingFailure(AiProviderException ex) => ex.FailureKind is
        AiProviderFailureKind.Network or AiProviderFailureKind.Timeout or AiProviderFailureKind.Server;

    public sealed class FailureWindow
    {
        private readonly object _gate = new();
        private readonly Queue<DateTimeOffset> _failures = new();
        public bool IsOpen(DateTimeOffset now) { lock (_gate) { Prune(now); return _failures.Count >= 5; } }
        public void RecordFailure(DateTimeOffset now) { lock (_gate) { Prune(now); _failures.Enqueue(now); } }
        public int Count(DateTimeOffset now) { lock (_gate) { Prune(now); return _failures.Count; } }
        private void Prune(DateTimeOffset now) { while (_failures.Count > 0 && now - _failures.Peek() >= TimeSpan.FromMinutes(10)) _failures.Dequeue(); }
    }

    private bool CanFallback =>
        !string.IsNullOrWhiteSpace(_options.FallbackModel) &&
        !string.Equals(_options.FallbackModel, _options.Model, StringComparison.Ordinal);

    /// <summary>One bounded chat-completions attempt against a specific model.</summary>
    private async Task<AiResponse> CompleteWithModelAsync(string model, AiRequest request, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));

        // Diagnostics only: sizes/lengths are logged, never prompt content.
        _logger?.LogInformation(
            "AI request via {Model}: systemChars={System} userChars={User} maxTokens={Max}",
            model, request.SystemPrompt.Length, request.UserPrompt.Length, request.MaxTokens);

        ChatRequest body;
        try
        {
            body = new ChatRequest(
                Model: model,
                Messages: new[]
                {
                    new ChatMessage("system", request.SystemPrompt),
                    new ChatMessage("user", request.UserPrompt),
                },
                Temperature: request.Temperature,
                MaxTokens: Math.Min(request.MaxTokens, _options.MaxTokens));
            _logger?.LogDebug("AI request construction completed for model {Model}", model);
        }
        catch (Exception ex)
        {
            LogDiagnosticException(ex, "request construction", model, "before-send");
            throw;
        }

        _logger?.LogDebug("AI request payload prepared for model {Model}; temperature={Temperature} maxTokens={MaxTokens}",
            model, body.Temperature, body.MaxTokens);

        var startedAt = DateTime.UtcNow;
        HttpResponseMessage response;
        HttpRequestMessage? http = null;
        var sendStarted = false;
        try
        {
            http = new HttpRequestMessage(HttpMethod.Post, "chat/completions");
            _logger?.LogDebug("AI request object created for model {Model}", model);

            _logger?.LogDebug("Serializing AI request for model {Model}", model);
            http.Content = JsonContent.Create(body);
            _logger?.LogDebug("AI request serialization completed for model {Model}", model);

            // Per-request auth header: DefaultRequestHeaders on a pooled typed client is shared
            // across concurrent calls and must never be mutated.
            http.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
            _logger?.LogInformation("Sending AI HTTP request for model {Model}", model);
            sendStarted = true;
            response = await _http.SendAsync(http, timeoutCts.Token);
            _logger?.LogInformation("AI HTTP response received for model {Model}: status={Status} contentType={ContentType} elapsedMs={ElapsedMs}",
                model,
                (int)response.StatusCode,
                response.Content.Headers.ContentType?.MediaType ?? "<missing>",
                (long)(DateTime.UtcNow - startedAt).TotalMilliseconds);
        }
        catch (FormatException ex)
        {
            LogDiagnosticException(ex, sendStarted ? "SendAsync" : "request serialization/setup", model,
                sendStarted ? "send-started-no-response" : "before-send");
            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger?.LogWarning("AI timeout during SendAsync for model {Model}; sendState={SendState}", model,
                sendStarted ? "send-started-no-response" : "before-send");
            throw new AiProviderException("پاسخ سرویس هوش مصنوعی بیش از حد طول کشید.", isTransient: true, failureKind: AiProviderFailureKind.Timeout);
        }
        catch (HttpRequestException ex)
        {
            LogDiagnosticException(ex, "SendAsync", model, sendStarted ? "send-started-no-response" : "before-send");
            throw new AiProviderException("ارتباط با سرویس هوش مصنوعی برقرار نشد. لطفاً دوباره تلاش کنید.", isTransient: true, failureKind: AiProviderFailureKind.Network);
        }
        catch (Exception ex)
        {
            LogDiagnosticException(ex, sendStarted ? "SendAsync" : "request serialization/setup", model,
                sendStarted ? "send-started-no-response" : "before-send");
            throw;
        }
        finally
        {
            http?.Dispose();
        }

        // Status and media type are safe metadata and are recorded for all responses,
        // including authentication and rate-limit failures.
        var responseContentType = response.Content.Headers.ContentType?.MediaType ?? "<missing>";
        if ((int)response.StatusCode == 401 || (int)response.StatusCode == 403)
        {
            _logger?.LogWarning("AI HTTP response rejected: status={Status} contentType={ContentType}", (int)response.StatusCode, responseContentType);
            throw new AiProviderException("احراز هویت سرویس هوش مصنوعی ناموفق بود.");
        }
        if ((int)response.StatusCode == 429)
        {
            _logger?.LogWarning("AI HTTP response rate limited: status={Status} contentType={ContentType}", (int)response.StatusCode, responseContentType);
            throw new AiProviderException("تعداد درخواست‌ها بیش از حد مجاز است. لطفاً کمی بعد دوباره تلاش کنید.", isTransient: true, failureKind: AiProviderFailureKind.RateLimited);
        }
        if (!response.IsSuccessStatusCode)
        {
            _logger?.LogError(
                "AI provider returned {Status} contentType={ContentType} after {Ms} ms",
                (int)response.StatusCode,
                responseContentType,
                (long)(DateTime.UtcNow - startedAt).TotalMilliseconds);
            // Client errors (e.g. unsupported model/request) are deterministic; only
            // server-side failures qualify for the configured fallback/retry path.
            throw new AiProviderException(
                "سرویس هوش مصنوعی در پاسخ‌دهی به مشکل خورد. لطفاً دوباره تلاش کنید.",
                isTransient: (int)response.StatusCode >= 500,
                failureKind: (int)response.StatusCode >= 500 ? AiProviderFailureKind.Server : AiProviderFailureKind.Other);
        }

        ChatResponse? payload;
        _logger?.LogDebug("Deserializing AI HTTP response for model {Model}", model);
        try
        {
            payload = await response.Content.ReadFromJsonAsync<ChatResponse>(cancellationToken: timeoutCts.Token);
            _logger?.LogDebug("AI response deserialization completed for model {Model}", model);
        }
        catch (System.Text.Json.JsonException ex)
        {
            LogDiagnosticException(ex, "response deserialization", model, "response-received");
            throw new AiProviderException("پاسخ سرویس هوش مصنوعی با ساختار مورد انتظار سازگار نبود.");
        }
        catch (Exception ex)
        {
            LogDiagnosticException(ex, "response deserialization", model, "response-received");
            throw;
        }

        var content = payload?.Choices?.FirstOrDefault()?.Message?.Content;
        if (string.IsNullOrWhiteSpace(content))
            throw new AiProviderException("پاسخ سرویس هوش مصنوعی با ساختار مورد انتظار سازگار نبود.");

        // Token accounting: OpenAI-compatible gateways report per-call usage. Logged and
        // returned to the caller, never fabricated when the gateway omits the field.
        var usage = payload?.Usage;
        if (usage is not null)
            _logger?.LogInformation(
                "AI response in {Ms} ms: promptTokens={Prompt} completionTokens={Completion} totalTokens={Total}",
                (long)(DateTime.UtcNow - startedAt).TotalMilliseconds,
                usage.PromptTokens, usage.CompletionTokens, usage.TotalTokens);
        else
            _logger?.LogInformation(
                "AI response in {Ms} ms: token usage not reported by provider",
                (long)(DateTime.UtcNow - startedAt).TotalMilliseconds);

        var finishReason = payload?.Choices?.FirstOrDefault()?.FinishReason;
        if (IsTruncated(finishReason))
            _logger?.LogWarning(
                "AI response for model {Model} was truncated by the token budget (finish_reason={Reason}); requested max_tokens={Max}, completionTokens={Completion}",
                model, finishReason, body.MaxTokens, usage?.CompletionTokens ?? 0);

        // The gateway echoes the model it actually served, which may differ from the configured
        // one after a failover; persist that truth rather than the requested value.
        return new AiResponse(
            content,
            usage is null ? null : new AiUsage(usage.PromptTokens ?? 0, usage.CompletionTokens ?? 0, usage.TotalTokens ?? 0),
            Provider: ProviderId,
            Model: string.IsNullOrWhiteSpace(payload?.Model) ? model : payload!.Model,
            FinishReason: finishReason,
            RequestedMaxTokens: body.MaxTokens);
    }

    /// <summary>True when the gateway stopped because it hit the token budget, not because the answer was complete.</summary>
    internal static bool IsTruncated(string? finishReason) => AiCallMetrics.IsTruncatedFinishReason(finishReason);

    private void LogDiagnosticException(Exception exception, string stage, string model, string sendState)
    {
        // Explicitly render exception details server-side. Never include request/response
        // bodies, prompts, credentials, authorization headers, or user-provided content.
        _logger?.LogError("AI diagnostic failure: stage={Stage} model={Model} sendState={SendState} exception={ExceptionDetails}",
            stage, model, sendState, exception.ToString());
    }

    private sealed record ChatRequest(string Model, ChatMessage[] Messages, double Temperature, int MaxTokens);
    private sealed record ChatMessage(string Role, string Content);

    private sealed class ChatResponse
    {
        [JsonPropertyName("model")]
        public string? Model { get; set; }

        [JsonPropertyName("choices")]
        public List<ChatChoice>? Choices { get; set; }

        [JsonPropertyName("usage")]
        public ChatUsage? Usage { get; set; }
    }

    private sealed class ChatChoice
    {
        [JsonPropertyName("message")]
        public ChatMessage? Message { get; set; }

        [JsonPropertyName("finish_reason")]
        public string? FinishReason { get; set; }
    }

    private sealed class ChatUsage
    {
        [JsonPropertyName("prompt_tokens")]
        public int? PromptTokens { get; set; }

        [JsonPropertyName("completion_tokens")]
        public int? CompletionTokens { get; set; }

        [JsonPropertyName("total_tokens")]
        public int? TotalTokens { get; set; }
    }
}
