using AI.TeachingAssistant.Application.Common;
using AI.TeachingAssistant.Infrastructure.Ai;
using Xunit;

namespace AI.TeachingAssistant.Tests;

/// <summary>
/// Contract tests for the primary→fallback image decorator. No network, no cost.
/// </summary>
public sealed class FallbackImageProviderTests
{
    private static readonly GeneratedImage PrimaryImage =
        new(new byte[] { 1, 2, 3 }, "image/png", "xkiro", "sensenova/sensenova-u1.5-lite", new ImageProviderUsage(ImageCount: 1));

    private static readonly GeneratedImage FallbackImage =
        new(new byte[] { 9, 8, 7 }, "image/jpeg", "pollinations", "sana", new ImageProviderUsage(ImageCount: 1));

    private static ImageGenerationOptions Options(int primaryTimeoutSeconds = 5)
    {
        var options = new ImageGenerationOptions { Provider = "xkiro", ApiKey = "primary-key", MaxImagesPerSection = 2 };
        options.Fallback.Provider = "pollinations";
        options.Fallback.PrimaryTimeoutSeconds = primaryTimeoutSeconds;
        return options;
    }

    private static ScriptedImageProvider Returns(GeneratedImage image, bool enabled = true, int max = 2, string name = "provider")
        => new((_, _) => Task.FromResult(image), enabled, max, name);

    private static ScriptedImageProvider Throws(AiProviderException exception, bool enabled = true, int max = 2, string name = "provider")
        => new((_, _) => Task.FromException<GeneratedImage>(exception), enabled, max, name);

    private static ScriptedImageProvider Handler(
        Func<ImageGenerationRequest, CancellationToken, Task<GeneratedImage>> handler, bool enabled = true, int max = 2, string name = "provider")
        => new(handler, enabled, max, name);

    [Fact]
    public async Task Primary_success_does_not_call_fallback()
    {
        var primary = Returns(PrimaryImage, name: "xkiro");
        var fallback = Returns(FallbackImage, name: "pollinations");

        var result = await new FallbackImageProvider(primary, fallback, Options())
            .GenerateAsync(new ImageGenerationRequest("x"));

        Assert.Equal(PrimaryImage, result);
        Assert.Equal(1, primary.Calls);
        Assert.Equal(0, fallback.Calls);
    }

    [Fact]
    public async Task Primary_transient_failure_uses_fallback_once_and_keeps_fallback_identity()
    {
        // xKiro currently reports transient failures with FailureKind.Other; IsTransient is the contract.
        var primary = Throws(new AiProviderException("primary down", isTransient: true));
        var fallback = Returns(FallbackImage);

        var result = await new FallbackImageProvider(primary, fallback, Options())
            .GenerateAsync(new ImageGenerationRequest("x"));

        Assert.Equal(FallbackImage, result);
        Assert.Equal("pollinations", result.Provider);
        Assert.Equal("sana", result.Model);
        Assert.Equal(1, primary.Calls);
        Assert.Equal(1, fallback.Calls);
    }

    [Fact]
    public async Task Primary_non_transient_failure_does_not_fall_back()
    {
        var failure = new AiProviderException("blocked", isTransient: false);
        var primary = Throws(failure);
        var fallback = Returns(FallbackImage);

        var thrown = await Assert.ThrowsAsync<AiProviderException>(() =>
            new FallbackImageProvider(primary, fallback, Options()).GenerateAsync(new ImageGenerationRequest("x")));

        Assert.Same(failure, thrown);
        Assert.Equal(0, fallback.Calls);
    }

    [Fact]
    public async Task Non_provider_exception_propagates_without_fallback()
    {
        var primary = Handler((_, _) => Task.FromException<GeneratedImage>(new InvalidOperationException("bug")));
        var fallback = Returns(FallbackImage);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new FallbackImageProvider(primary, fallback, Options()).GenerateAsync(new ImageGenerationRequest("x")));

        Assert.Equal(0, fallback.Calls);
    }

    [Fact]
    public async Task Disabled_fallback_rethrows_primary_transient_error()
    {
        var failure = new AiProviderException("primary down", isTransient: true);
        var primary = Throws(failure);
        var fallback = Returns(FallbackImage, enabled: false);

        var thrown = await Assert.ThrowsAsync<AiProviderException>(() =>
            new FallbackImageProvider(primary, fallback, Options()).GenerateAsync(new ImageGenerationRequest("x")));

        Assert.Same(failure, thrown);
        Assert.Equal(0, fallback.Calls);
    }

    [Fact]
    public async Task Disabled_primary_uses_fallback_directly()
    {
        var primary = Returns(PrimaryImage, enabled: false, name: "xkiro");
        var fallback = Returns(FallbackImage, enabled: true, max: 4, name: "pollinations");
        var decorator = new FallbackImageProvider(primary, fallback, Options());

        Assert.True(decorator.IsEnabled);
        Assert.Equal(4, decorator.MaxImagesPerSection);

        var result = await decorator.GenerateAsync(new ImageGenerationRequest("x"));

        Assert.Equal(FallbackImage, result);
        Assert.Equal(0, primary.Calls);
        Assert.Equal(1, fallback.Calls);
    }

    [Fact]
    public async Task Both_fail_propagates_fallback_error_without_retrying_primary()
    {
        var primary = Throws(new AiProviderException("primary down", isTransient: true));
        var fallbackFailure = new AiProviderException("fallback down", isTransient: true);
        var fallback = Throws(fallbackFailure);

        var thrown = await Assert.ThrowsAsync<AiProviderException>(() =>
            new FallbackImageProvider(primary, fallback, Options()).GenerateAsync(new ImageGenerationRequest("x")));

        Assert.Same(fallbackFailure, thrown);
        Assert.Equal(1, primary.Calls);
        Assert.Equal(1, fallback.Calls);
    }

    [Fact]
    public async Task Primary_attempt_timeout_triggers_fallback_while_caller_token_stays_live()
    {
        using var callerCts = new CancellationTokenSource();
        var primary = Handler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return PrimaryImage;
        });
        var fallback = Returns(FallbackImage);

        var result = await new FallbackImageProvider(primary, fallback, Options(primaryTimeoutSeconds: 1))
            .GenerateAsync(new ImageGenerationRequest("x"), callerCts.Token);

        Assert.Equal(FallbackImage, result);
        Assert.Equal(1, primary.Calls);
        Assert.Equal(1, fallback.Calls);
        Assert.True(primary.LastToken.IsCancellationRequested);
        Assert.False(callerCts.IsCancellationRequested);
    }

    [Fact]
    public async Task Token_ignoring_primary_still_times_out_to_fallback()
    {
        var never = new TaskCompletionSource<GeneratedImage>();
        var primary = Handler((_, _) => never.Task);
        var fallback = Returns(FallbackImage);

        var result = await new FallbackImageProvider(primary, fallback, Options(primaryTimeoutSeconds: 1))
            .GenerateAsync(new ImageGenerationRequest("x"));

        Assert.Equal(FallbackImage, result);
        Assert.Equal(1, fallback.Calls);
    }

    [Fact]
    public async Task Caller_cancellation_propagates_without_fallback()
    {
        using var cts = new CancellationTokenSource();
        var primary = Handler(async (_, ct) =>
        {
            cts.Cancel();
            await Task.Delay(Timeout.Infinite, ct);
            return PrimaryImage;
        });
        var fallback = Returns(FallbackImage);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new FallbackImageProvider(primary, fallback, Options()).GenerateAsync(new ImageGenerationRequest("x"), cts.Token));

        Assert.Equal(0, fallback.Calls);
    }

    [Fact]
    public async Task Cancellation_before_call_invokes_neither_provider()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var primary = Returns(PrimaryImage);
        var fallback = Returns(FallbackImage);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new FallbackImageProvider(primary, fallback, Options()).GenerateAsync(new ImageGenerationRequest("x"), cts.Token));

        Assert.Equal(0, primary.Calls);
        Assert.Equal(0, fallback.Calls);
    }

    [Fact]
    public async Task Fallback_receives_the_caller_token_and_caller_cancellation_during_fallback_propagates()
    {
        using var cts = new CancellationTokenSource();
        var primary = Throws(new AiProviderException("primary down", isTransient: true));
        var fallback = Handler(async (_, ct) =>
        {
            cts.Cancel();
            await Task.Delay(Timeout.Infinite, ct);
            return FallbackImage;
        });
        var decorator = new FallbackImageProvider(primary, fallback, Options());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            decorator.GenerateAsync(new ImageGenerationRequest("x"), cts.Token));

        Assert.Equal(cts.Token, fallback.LastToken);
    }

    [Fact]
    public void Enabled_and_limit_follow_the_active_primary_or_fallback()
    {
        var primaryEnabled = Returns(PrimaryImage, enabled: true, max: 2);
        var fallbackDisabled = Returns(FallbackImage, enabled: false, max: 5);
        var primaryOnly = new FallbackImageProvider(primaryEnabled, fallbackDisabled, Options());
        Assert.True(primaryOnly.IsEnabled);
        Assert.Equal(2, primaryOnly.MaxImagesPerSection);

        var none = new FallbackImageProvider(
            Returns(PrimaryImage, enabled: false),
            Returns(FallbackImage, enabled: false),
            Options());
        Assert.False(none.IsEnabled);
        Assert.Equal(0, none.MaxImagesPerSection);
        Assert.True(primaryOnly.Name.Length <= 80);
    }

    [Fact]
    public async Task Disabled_fallback_log_does_not_claim_fallback_was_attempted()
    {
        var primary = Throws(new AiProviderException("primary down", isTransient: true, failureKind: AiProviderFailureKind.Server));
        var fallback = Returns(FallbackImage, enabled: false);
        var logger = new ListLogger<FallbackImageProvider>();

        await Assert.ThrowsAsync<AiProviderException>(() =>
            new FallbackImageProvider(primary, fallback, Options(), logger).GenerateAsync(new ImageGenerationRequest("x")));

        var warning = Assert.Single(logger.Messages);
        Assert.Contains("no fallback provider is enabled", warning);
        Assert.DoesNotContain("trying fallback", warning, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(AiProviderFailureKind.RateLimited)]
    [InlineData(AiProviderFailureKind.Network)]
    [InlineData(AiProviderFailureKind.Timeout)]
    public async Task Rate_limit_network_and_timeout_kinds_trigger_fallback(AiProviderFailureKind kind)
    {
        var primary = Throws(new AiProviderException("primary down", isTransient: true, failureKind: kind));
        var fallback = Returns(FallbackImage);

        var result = await new FallbackImageProvider(primary, fallback, Options())
            .GenerateAsync(new ImageGenerationRequest("x"));

        Assert.Equal(FallbackImage, result);
        Assert.Equal(1, fallback.Calls);
    }

    [Fact]
    public async Task Cancellation_after_primary_failure_before_fallback_propagates()
    {
        using var cts = new CancellationTokenSource();
        var primary = Handler((_, _) =>
        {
            cts.Cancel();
            return Task.FromException<GeneratedImage>(new AiProviderException("primary down", isTransient: true));
        });
        var fallback = Returns(FallbackImage);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new FallbackImageProvider(primary, fallback, Options()).GenerateAsync(new ImageGenerationRequest("x"), cts.Token));

        Assert.Equal(0, fallback.Calls);
    }

    [Fact]
    public async Task Fallback_usage_passes_through_unmodified()
    {
        var usage = new ImageProviderUsage(ImageCount: 1, CostStatus: "Unknown");
        var fallbackImage = new GeneratedImage(new byte[] { 4 }, "image/jpeg", "pollinations", "sana", usage);
        var primary = Throws(new AiProviderException("primary down", isTransient: true));
        var fallback = Returns(fallbackImage);

        var result = await new FallbackImageProvider(primary, fallback, Options()).GenerateAsync(new ImageGenerationRequest("x"));

        Assert.Same(usage, result.Usage);
        Assert.Null(result.Usage!.ProviderCostMicros);
        Assert.Equal("Unknown", result.Usage.CostStatus);
    }

    [Fact]
    public async Task Logs_warn_on_fallback_without_prompt_or_secrets()
    {
        const string prompt = "very secret prompt text";
        var primary = Throws(new AiProviderException("primary down", isTransient: true, failureKind: AiProviderFailureKind.Server));
        var fallback = Returns(FallbackImage);
        var logger = new ListLogger<FallbackImageProvider>();

        await new FallbackImageProvider(primary, fallback, Options(), logger)
            .GenerateAsync(new ImageGenerationRequest(prompt));

        var warning = Assert.Single(logger.Messages);
        Assert.Contains("fallback", warning, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Server", warning);
        Assert.DoesNotContain(prompt, warning);
        Assert.DoesNotContain("primary-key", warning);
    }

    [Fact]
    public async Task Non_transient_primary_failure_is_not_logged_as_fallback()
    {
        var primary = Throws(new AiProviderException("blocked", isTransient: false));
        var fallback = Returns(FallbackImage);
        var logger = new ListLogger<FallbackImageProvider>();

        await Assert.ThrowsAsync<AiProviderException>(() =>
            new FallbackImageProvider(primary, fallback, Options(), logger).GenerateAsync(new ImageGenerationRequest("x")));

        Assert.Empty(logger.Messages);
    }
}
