using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AI.TeachingAssistant.Application.Common;
using AI.TeachingAssistant.Infrastructure;
using AI.TeachingAssistant.Infrastructure.Ai;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AI.TeachingAssistant.Tests;

/// <summary>
/// Enablement split, environment overrides and DI selection for the primary/fallback image
/// providers. Pure in-memory; no network, no process environment mutation.
/// </summary>
public sealed class ImageProviderSelectionTests
{
    private static ImageGenerationOptions Options(bool primary, bool fallback)
    {
        var options = new ImageGenerationOptions
        {
            Provider = primary ? "xkiro" : string.Empty,
            ApiKey = primary ? "key" : string.Empty,
            MaxImagesPerSection = 2,
        };
        options.Fallback.Provider = fallback ? "pollinations" : string.Empty;
        return options;
    }

    [Theory]
    [InlineData(true, true, true, ImageProviderMode.PrimaryWithFallback)]
    [InlineData(true, false, true, ImageProviderMode.PrimaryOnly)]
    [InlineData(false, true, true, ImageProviderMode.FallbackOnly)]
    [InlineData(false, false, false, ImageProviderMode.Disabled)]
    public void Enablement_split_and_provider_mode_cover_all_combinations(
        bool primary, bool fallback, bool enabled, ImageProviderMode mode)
    {
        var options = Options(primary, fallback);

        Assert.Equal(primary, options.PrimaryEnabled);
        Assert.Equal(fallback, options.Fallback.Enabled);
        Assert.Equal(enabled, options.IsEnabled);
        Assert.Equal(mode, options.ProviderMode);
    }

    [Fact]
    public void Primary_without_key_is_not_enabled()
    {
        var options = Options(primary: true, fallback: false);
        options.ApiKey = "   ";

        Assert.False(options.PrimaryEnabled);
        Assert.False(options.IsEnabled);
        Assert.Equal(ImageProviderMode.Disabled, options.ProviderMode);
    }

    [Fact]
    public void Primary_provider_is_case_insensitive_but_unknown_provider_is_rejected()
    {
        var options = Options(primary: true, fallback: true);
        options.Provider = "XKiro";
        options.Fallback.Provider = "Pollinations";

        Assert.True(options.PrimaryEnabled);
        Assert.True(options.Fallback.Enabled);

        options.Fallback.Provider = "something-else";
        Assert.False(options.Fallback.Enabled);
    }

    [Fact]
    public void Only_xkiro_primary_is_accepted()
    {
        var options = new ImageGenerationOptions { Provider = "openai", ApiKey = "key" };

        Assert.False(options.PrimaryEnabled);
    }

    [Fact]
    public void Fallback_defaults_are_disabled_and_use_the_pollinations_base_url()
    {
        var options = new ImageGenerationOptions();

        Assert.False(options.Fallback.Enabled);
        Assert.False(options.IsEnabled);
        Assert.Equal(ImageGenerationFallbackOptions.DefaultBaseUrl, options.Fallback.BaseUrl);
        Assert.Equal(ImageGenerationFallbackOptions.DefaultModel, options.Fallback.Model);
        Assert.Equal(90, options.Fallback.PrimaryTimeoutSeconds);
        Assert.Equal(120, options.Fallback.TimeoutSeconds);
    }

    [Fact]
    public void Fallback_env_overrides_win_over_configuration()
    {
        var configured = new ImageGenerationFallbackOptions
        {
            Provider = string.Empty,
            BaseUrl = "https://configured.example",
            Model = "configured-model",
            PrimaryTimeoutSeconds = 10,
            TimeoutSeconds = 20,
        };
        var env = new Dictionary<string, string?>
        {
            ["AI_IMAGE_FALLBACK_PROVIDER"] = "pollinations",
            ["AI_IMAGE_FALLBACK_BASE_URL"] = "https://env.example/",
            ["AI_IMAGE_FALLBACK_MODEL"] = "env-model",
            ["AI_IMAGE_FALLBACK_TIMEOUT_SECONDS"] = "45",
        };

        var resolved = DependencyInjection.ResolveImageFallbackOptions(configured, name => env.GetValueOrDefault(name));

        Assert.Equal("pollinations", resolved.Provider);
        Assert.True(resolved.Enabled);
        Assert.Equal("https://env.example/", resolved.BaseUrl);
        Assert.Equal("env-model", resolved.Model);
        Assert.Equal(10, resolved.PrimaryTimeoutSeconds);
        Assert.Equal(45, resolved.TimeoutSeconds);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData(null)]
    public void Invalid_fallback_seconds_fall_back_to_configuration_then_defaults(string? raw)
    {
        var configured = new ImageGenerationFallbackOptions { PrimaryTimeoutSeconds = 15, TimeoutSeconds = 0 };
        var resolved = DependencyInjection.ResolveImageFallbackOptions(
            configured,
            name => name.EndsWith("TIMEOUT_SECONDS", StringComparison.Ordinal) &&
                    !name.Contains("PRIMARY", StringComparison.Ordinal) ? raw : null);

        Assert.Equal(15, resolved.PrimaryTimeoutSeconds);
        Assert.Equal(ImageGenerationFallbackOptions.DefaultTimeoutSeconds, resolved.TimeoutSeconds);
    }

    [Fact]
    public void Fallback_base_url_never_inherits_the_primary_base_url()
    {
        var configured = new ImageGenerationFallbackOptions { BaseUrl = string.Empty };

        var resolved = DependencyInjection.ResolveImageFallbackOptions(configured, _ => null);

        Assert.Equal("https://image.pollinations.ai", resolved.BaseUrl);
    }

    [Fact]
    public void Di_selects_decorator_when_both_providers_are_enabled()
    {
        using var provider = Build(Options(primary: true, fallback: true));
        var imageProvider = provider.GetRequiredService<IImageProvider>();

        Assert.IsType<FallbackImageProvider>(imageProvider);
        Assert.True(imageProvider.IsEnabled);
        Assert.NotNull(provider.GetRequiredService<XKiroImageProvider>());
        Assert.NotNull(provider.GetRequiredService<PollinationsImageProvider>());
    }

    [Fact]
    public void Di_selects_only_the_primary_when_fallback_is_disabled()
    {
        using var provider = Build(Options(primary: true, fallback: false));

        Assert.IsType<XKiroImageProvider>(provider.GetRequiredService<IImageProvider>());
    }

    [Fact]
    public void Di_selects_only_pollinations_when_primary_is_disabled()
    {
        using var provider = Build(Options(primary: false, fallback: true));
        var imageProvider = provider.GetRequiredService<IImageProvider>();

        Assert.IsType<PollinationsImageProvider>(imageProvider);
        Assert.True(imageProvider.IsEnabled);
        Assert.Equal(2, imageProvider.MaxImagesPerSection);
    }

    [Fact]
    public void Di_selects_disabled_provider_when_neither_is_enabled()
    {
        using var provider = Build(Options(primary: false, fallback: false));
        var imageProvider = provider.GetRequiredService<IImageProvider>();

        Assert.IsType<DisabledImageProvider>(imageProvider);
        Assert.False(imageProvider.IsEnabled);
        Assert.Equal(0, imageProvider.MaxImagesPerSection);
    }

    [Fact]
    public void Fallback_provider_value_is_trimmed()
    {
        var configured = new ImageGenerationFallbackOptions { Provider = " pollinations " };
        var resolved = DependencyInjection.ResolveImageFallbackOptions(configured, _ => null);

        Assert.Equal("pollinations", resolved.Provider);
        Assert.True(resolved.Enabled);
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://image.example")]
    [InlineData("file:///c:/temp")]
    public void Invalid_fallback_base_url_fails_fast_with_clear_error(string url)
    {
        var configured = new ImageGenerationFallbackOptions { Provider = "pollinations", BaseUrl = "https://image.pollinations.ai" };

        var ex = Assert.Throws<InvalidOperationException>(() =>
            DependencyInjection.ResolveImageFallbackOptions(configured, name => name == "AI_IMAGE_FALLBACK_BASE_URL" ? url : null));

        Assert.Contains("AI_IMAGE_FALLBACK_BASE_URL", ex.Message);
    }

    [Fact]
    public void Out_of_range_fallback_timeouts_are_clamped()
    {
        var env = new Dictionary<string, string?>
        {
            ["AI_IMAGE_FALLBACK_PRIMARY_TIMEOUT_SECONDS"] = "2000000000",
            ["AI_IMAGE_FALLBACK_TIMEOUT_SECONDS"] = "999999",
        };

        var resolved = DependencyInjection.ResolveImageFallbackOptions(
            new ImageGenerationFallbackOptions(), name => env.GetValueOrDefault(name));

        Assert.Equal(3600, resolved.PrimaryTimeoutSeconds);
        Assert.Equal(3600, resolved.TimeoutSeconds);
    }

    [Fact]
    public async Task Pollinations_request_url_is_not_emitted_by_di_httpclient_logging()
    {
        const string prompt = "secret-plant-cell-marker";
        const string key = "secret-key-marker";
        var options = Options(primary: false, fallback: true);
        options.ApiKey = key;
        var loggerProvider = new CapturingLoggerProvider();
        var jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3 };
        var handler = new StubHandler(() =>
        {
            var content = new ByteArrayContent(jpeg);
            content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(loggerProvider);
        });
        services.AddSingleton(options);
        services.AddImageGeneration();
        services.AddHttpClient<PollinationsImageProvider>().ConfigurePrimaryHttpMessageHandler(() => handler);
        using var provider = services.BuildServiceProvider();

        var image = await provider.GetRequiredService<IImageProvider>()
            .GenerateAsync(new ImageGenerationRequest(prompt));

        Assert.Equal("pollinations", image.Provider);
        Assert.NotEmpty(loggerProvider.Messages);
        Assert.All(loggerProvider.Messages, message =>
        {
            Assert.DoesNotContain(prompt, message);
            Assert.DoesNotContain(key, message);
            Assert.DoesNotContain("image.pollinations.ai", message);
            Assert.DoesNotContain("/prompt/", message);
        });
    }

    [Fact]
    public void Committed_appsettings_disable_the_image_fallback_by_default()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "committed-appsettings.json");
        Assert.True(File.Exists(path), $"Expected committed appsettings copy at {path}");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var fallback = document.RootElement.GetProperty("ImageGeneration").GetProperty("Fallback");

        Assert.Equal(string.Empty, fallback.GetProperty("Provider").GetString());
        Assert.False(fallback.TryGetProperty("ApiKey", out _));
    }

    private static ServiceProvider Build(ImageGenerationOptions options)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(options);
        services.AddImageGeneration();
        return services.BuildServiceProvider();
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpResponseMessage> _responder;

        public StubHandler(Func<HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder());
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public List<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(Messages);

        public void Dispose() { }

        private sealed class CapturingLogger : ILogger
        {
            private readonly List<string> _messages;

            public CapturingLogger(List<string> messages) => _messages = messages;

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (_messages)
                    _messages.Add(formatter(state, exception));
            }
        }
    }
}
