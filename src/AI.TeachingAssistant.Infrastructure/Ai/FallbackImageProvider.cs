using System.Runtime.ExceptionServices;
using System.Text;
using AI.TeachingAssistant.Application.Common;
using Microsoft.Extensions.Logging;

namespace AI.TeachingAssistant.Infrastructure.Ai;

/// <summary>
/// Tries the primary image provider (xKiro) and, only when it fails with a transient error or
/// exceeds the configured attempt deadline, falls back once to the secondary provider.
/// Non-transient failures (blocked prompt, auth, malformed contract) never fall back, and caller
/// cancellation is always propagated unchanged. Logs contain provider names, failure category
/// and timing only — never the prompt or its URL.
/// </summary>
public sealed class FallbackImageProvider : IImageProvider
{
    private readonly IImageProvider _primary;
    private readonly IImageProvider _fallback;
    private readonly ImageGenerationOptions _options;
    private readonly ILogger<FallbackImageProvider>? _logger;

    public FallbackImageProvider(
        IImageProvider primary,
        IImageProvider fallback,
        ImageGenerationOptions options,
        ILogger<FallbackImageProvider>? logger = null)
    {
        _primary = primary;
        _fallback = fallback;
        _options = options;
        _logger = logger;
    }

    public string Name
    {
        get
        {
            var name = $"Fallback Image ({_primary.Name} → {_fallback.Name})";
            if (name.Length <= 80) return name;
            // Truncate on UTF-16 char boundaries so a surrogate pair is never split.
            var builder = new StringBuilder();
            foreach (var c in name)
            {
                builder.Append(c);
                if (builder.Length >= 80) break;
            }
            var text = builder.ToString();
            var end = text.Length;
            while (end > 0 && char.IsHighSurrogate(text[end - 1])) end--;
            return text[..end];
        }
    }

    public bool IsEnabled => _primary.IsEnabled || _fallback.IsEnabled;

    public int MaxImagesPerSection => _primary.IsEnabled
        ? _primary.MaxImagesPerSection
        : (_fallback.IsEnabled ? _fallback.MaxImagesPerSection : 0);

    public async Task<GeneratedImage> GenerateAsync(ImageGenerationRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!_primary.IsEnabled)
        {
            if (_fallback.IsEnabled)
                return await _fallback.GenerateAsync(request, cancellationToken);
            throw new AiProviderException("تولید تصویر در این نسخه فعال نیست.");
        }

        var timeoutSeconds = _options.Fallback.PrimaryTimeoutSeconds > 0
            ? Math.Min(_options.Fallback.PrimaryTimeoutSeconds, 3600)
            : ImageGenerationFallbackOptions.DefaultPrimaryTimeoutSeconds;
        var timeout = TimeSpan.FromSeconds(timeoutSeconds);

        AiProviderException? primaryFailure = null;
        Task<GeneratedImage>? primaryTask = null;
        var primaryCompleted = false;
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attemptCts.CancelAfter(timeout);
        try
        {
            primaryTask = _primary.GenerateAsync(request, attemptCts.Token);
            // WaitAsync bounds providers that ignore the cancellation token; tokens that honour it
            // surface as OperationCanceledException on the linked attempt token.
            var result = await primaryTask.WaitAsync(timeout, cancellationToken);
            primaryCompleted = true;
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            primaryFailure = new AiProviderException(
                "تولید تصویر با سرویس اصلی بیش از حد طول کشید. لطفاً دوباره تلاش کنید.",
                isTransient: true, failureKind: AiProviderFailureKind.Timeout);
        }
        catch (OperationCanceledException)
        {
            // Only the decorator's attempt token was cancelled; the caller did not cancel.
            primaryFailure = new AiProviderException(
                "تولید تصویر با سرویس اصلی بیش از حد طول کشید. لطفاً دوباره تلاش کنید.",
                isTransient: true, failureKind: AiProviderFailureKind.Timeout);
        }
        catch (AiProviderException ex) when (ex.IsTransient)
        {
            primaryFailure = ex;
        }
        finally
        {
            if (primaryTask is not null && !primaryCompleted)
            {
                // Stop the abandoned primary request even if WaitAsync's own timer or caller
                // cancellation won the race and CancelAfter had not fired yet. Callback/caller
                // cancellation exits here too, so late faults are always observed.
                attemptCts.Cancel();
                ObserveAbandoned(primaryTask);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (!_fallback.IsEnabled)
        {
            if (primaryFailure is null)
                throw new InvalidOperationException("Primary image provider failed without a recorded failure.");
            _logger?.LogWarning(
                "Image fallback: primary {Primary} failed ({Category}); no fallback provider is enabled",
                _primary.Name, primaryFailure.FailureKind);
            ExceptionDispatchInfo.Capture(primaryFailure).Throw();
        }

        _logger?.LogWarning(
            "Image fallback: primary {Primary} failed ({Category}) after {TimeoutSeconds}s budget; trying fallback {Fallback}",
            _primary.Name, primaryFailure.FailureKind, timeoutSeconds, _fallback.Name);

        // The fallback attempt gets the original caller token, never the cancelled attempt token.
        return await _fallback.GenerateAsync(request, cancellationToken);
    }

    private static void ObserveAbandoned(Task task) =>
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}
