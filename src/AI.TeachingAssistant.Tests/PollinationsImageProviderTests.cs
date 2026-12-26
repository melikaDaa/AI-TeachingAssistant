using System.Net;
using System.Net.Http.Headers;
using System.Text;
using AI.TeachingAssistant.Application.Common;
using AI.TeachingAssistant.Infrastructure.Ai;
using Xunit;

namespace AI.TeachingAssistant.Tests;

/// <summary>
/// Contract tests for the keyless Pollinations fallback image provider. All HTTP is faked;
/// no network and no cost.
/// </summary>
public sealed class PollinationsImageProviderTests
{
    private static readonly byte[] Jpeg = { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46 };
    private static readonly byte[] Png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    private static ImageGenerationOptions Options(string size = "1024x1024", string model = "sana", int timeoutSeconds = 5)
    {
        var options = new ImageGenerationOptions { Size = size, MaxImagesPerSection = 2 };
        options.Fallback.Provider = "pollinations";
        options.Fallback.Model = model;
        options.Fallback.TimeoutSeconds = timeoutSeconds;
        return options;
    }

    private static PollinationsImageProvider Provider(HttpMessageHandler handler, ImageGenerationOptions options, Microsoft.Extensions.Logging.ILogger<PollinationsImageProvider>? logger = null)
        => new(new HttpClient(handler) { BaseAddress = new Uri("https://image.pollinations.ai/") }, options, logger);

    private static HttpResponseMessage ImageResponse(byte[]? bytes = null, string mediaType = "image/jpeg")
    {
        var content = new ByteArrayContent(bytes ?? Jpeg);
        content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    [Fact]
    public void Reports_enabled_name_and_limit()
    {
        var provider = Provider(new Handler((_, _) => Task.FromResult(ImageResponse())), Options());

        Assert.True(provider.IsEnabled);
        Assert.Equal(2, provider.MaxImagesPerSection);
        Assert.Contains("Pollinations", provider.Name);
        Assert.Contains("sana", provider.Name);
    }

    [Fact]
    public void Disabled_unless_fallback_provider_is_pollinations()
    {
        var options = Options();
        options.Fallback.Provider = string.Empty;
        var provider = Provider(new Handler((_, _) => Task.FromResult(ImageResponse())), options);

        Assert.False(provider.IsEnabled);
    }

    [Fact]
    public async Task Builds_get_url_with_encoded_prompt_configured_size_and_no_auth()
    {
        var handler = new Handler((_, _) => Task.FromResult(ImageResponse()));
        var options = Options(size: "512x768");
        options.ApiKey = "primary-secret-key";

        var image = await Provider(handler, options).GenerateAsync(new ImageGenerationRequest("a plant cell"));

        var request = Assert.Single(handler.Captured);
        Assert.Equal("GET", request.Method);
        Assert.Null(request.Authorization);
        Assert.Equal(
            "https://image.pollinations.ai/prompt/a%20plant%20cell?width=512&height=768&nologo=true&model=sana",
            request.Uri.AbsoluteUri);
        Assert.DoesNotContain("primary-secret-key", request.Uri.AbsoluteUri);
    }

    [Fact]
    public async Task Persian_prompt_is_fully_url_encoded_and_cannot_inject_query_parameters()
    {
        var handler = new Handler((_, _) => Task.FromResult(ImageResponse()));
        const string prompt = "سلول؟ & # / % + \nداخل";
        var expectedPath = "/prompt/" + Uri.EscapeDataString(prompt);

        await Provider(handler, Options()).GenerateAsync(new ImageGenerationRequest(prompt));

        var uri = Assert.Single(handler.Captured).Uri;
        Assert.Equal(expectedPath, uri.AbsolutePath);
        Assert.Equal("?width=1024&height=1024&nologo=true&model=sana", uri.Query);
        Assert.DoesNotContain("سلول", uri.AbsoluteUri);
    }

    [Theory]
    [InlineData("", "1024", "1024")]
    [InlineData("abc", "1024", "1024")]
    [InlineData("1024", "1024", "1024")]
    [InlineData("0x500", "1024", "1024")]
    [InlineData("-5x10", "1024", "1024")]
    [InlineData("99999x99999", "1024", "1024")]
    [InlineData("1024x1024x", "1024", "1024")]
    [InlineData("800X600", "800", "600")]
    [InlineData("1024x1024", "1024", "1024")]
    public async Task Size_parses_valid_values_and_falls_back_safely(string size, string expectedWidth, string expectedHeight)
    {
        var handler = new Handler((_, _) => Task.FromResult(ImageResponse()));

        await Provider(handler, Options(size: size)).GenerateAsync(new ImageGenerationRequest("x"));

        var query = Assert.Single(handler.Captured).Uri.Query;
        Assert.Contains($"width={expectedWidth}", query);
        Assert.Contains($"height={expectedHeight}", query);
    }

    [Fact]
    public async Task Success_returns_bytes_with_provider_identity_and_unknown_cost()
    {
        var handler = new Handler((_, _) => Task.FromResult(ImageResponse(Png, "image/png")));

        var image = await Provider(handler, Options()).GenerateAsync(new ImageGenerationRequest("x"));

        Assert.Equal(Png, image.Data);
        Assert.Equal("image/png", image.ContentType);
        Assert.Equal("pollinations", image.Provider);
        Assert.Equal("sana", image.Model);
        Assert.NotNull(image.Usage);
        Assert.Equal(1, image.Usage!.ImageCount);
        Assert.Null(image.Usage.ProviderCostMicros);
        Assert.Equal("Unknown", image.Usage.CostStatus);
    }

    [Fact]
    public async Task Html_error_page_with_200_is_rejected_as_contract_error()
    {
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>error</html>", Encoding.UTF8, "text/html")
        }));

        var ex = await Assert.ThrowsAsync<AiProviderException>(() =>
            Provider(handler, Options()).GenerateAsync(new ImageGenerationRequest("x")));

        Assert.False(ex.IsTransient);
    }

    [Fact]
    public async Task Non_image_bytes_with_image_content_type_are_rejected()
    {
        var handler = new Handler((_, _) => Task.FromResult(ImageResponse(Encoding.UTF8.GetBytes("not an image"), "image/png")));

        var ex = await Assert.ThrowsAsync<AiProviderException>(() =>
            Provider(handler, Options()).GenerateAsync(new ImageGenerationRequest("x")));

        Assert.False(ex.IsTransient);
    }

    [Fact]
    public async Task Missing_content_type_and_empty_body_are_rejected()
    {
        var noContentType = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Jpeg)
        }));
        var empty = new Handler((_, _) => Task.FromResult(ImageResponse(Array.Empty<byte>(), "image/png")));

        await Assert.ThrowsAsync<AiProviderException>(() =>
            Provider(noContentType, Options()).GenerateAsync(new ImageGenerationRequest("x")));
        await Assert.ThrowsAsync<AiProviderException>(() =>
            Provider(empty, Options()).GenerateAsync(new ImageGenerationRequest("x")));
    }

    [Fact]
    public async Task Rate_limit_is_transient_rate_limited()
    {
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)429)));

        var ex = await Assert.ThrowsAsync<AiProviderException>(() =>
            Provider(handler, Options()).GenerateAsync(new ImageGenerationRequest("x")));

        Assert.True(ex.IsTransient);
        Assert.Equal(AiProviderFailureKind.RateLimited, ex.FailureKind);
    }

    [Theory]
    [InlineData(408, AiProviderFailureKind.Timeout)]
    [InlineData(500, AiProviderFailureKind.Server)]
    [InlineData(502, AiProviderFailureKind.Server)]
    [InlineData(503, AiProviderFailureKind.Server)]
    public async Task Server_and_timeout_statuses_are_transient(int status, AiProviderFailureKind kind)
    {
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)));

        var ex = await Assert.ThrowsAsync<AiProviderException>(() =>
            Provider(handler, Options()).GenerateAsync(new ImageGenerationRequest("x")));

        Assert.True(ex.IsTransient);
        Assert.Equal(kind, ex.FailureKind);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(414)]
    [InlineData(422)]
    public async Task Client_errors_are_not_transient(int status)
    {
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)));

        var ex = await Assert.ThrowsAsync<AiProviderException>(() =>
            Provider(handler, Options()).GenerateAsync(new ImageGenerationRequest("x")));

        Assert.False(ex.IsTransient);
    }

    [Fact]
    public async Task Network_failure_is_transient_network()
    {
        var handler = new Handler((_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("boom")));

        var ex = await Assert.ThrowsAsync<AiProviderException>(() =>
            Provider(handler, Options()).GenerateAsync(new ImageGenerationRequest("x")));

        Assert.True(ex.IsTransient);
        Assert.Equal(AiProviderFailureKind.Network, ex.FailureKind);
    }

    [Fact]
    public async Task Provider_timeout_is_transient()
    {
        var handler = new Handler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return ImageResponse();
        });
        var options = Options(timeoutSeconds: 1);

        var ex = await Assert.ThrowsAsync<AiProviderException>(() =>
            Provider(handler, options).GenerateAsync(new ImageGenerationRequest("x")));

        Assert.True(ex.IsTransient);
        Assert.Equal(AiProviderFailureKind.Timeout, ex.FailureKind);
    }

    [Fact]
    public async Task Caller_cancellation_is_preserved()
    {
        using var cts = new CancellationTokenSource();
        var handler = new Handler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return ImageResponse();
        });
        var provider = Provider(handler, Options(timeoutSeconds: 30));
        cts.CancelAfter(20);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.GenerateAsync(new ImageGenerationRequest("x"), cts.Token));
    }

    [Fact]
    public async Task Blank_prompt_fails_without_http_call()
    {
        var handler = new Handler((_, _) => Task.FromResult(ImageResponse()));

        var ex = await Assert.ThrowsAsync<AiProviderException>(() =>
            Provider(handler, Options()).GenerateAsync(new ImageGenerationRequest("   ")));

        Assert.Empty(handler.Captured);
        Assert.False(ex.IsTransient);
    }

    [Fact]
    public async Task Overlong_prompt_is_truncated_within_the_url_cap()
    {
        var handler = new Handler((_, _) => Task.FromResult(ImageResponse()));
        var prompt = new string('ب', 5000);

        await Provider(handler, Options()).GenerateAsync(new ImageGenerationRequest(prompt));

        var path = Uri.UnescapeDataString(Assert.Single(handler.Captured).Uri.AbsolutePath);
        Assert.StartsWith("/prompt/", path);
        Assert.True(path.Length - "/prompt/".Length <= 1200);
    }

    [Fact]
    public async Task Error_messages_and_logs_never_contain_prompt_or_secret()
    {
        const string prompt = "secret-prompt-content";
        const string key = "super-secret-key";
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        var options = Options();
        options.ApiKey = key;
        var logger = new ListLogger<PollinationsImageProvider>();

        var ex = await Assert.ThrowsAsync<AiProviderException>(() =>
            Provider(handler, options, logger).GenerateAsync(new ImageGenerationRequest(prompt)));

        Assert.DoesNotContain(prompt, ex.Message);
        Assert.DoesNotContain(key, ex.Message);
        Assert.NotEmpty(logger.Messages);
        Assert.All(logger.Messages, message =>
        {
            Assert.DoesNotContain(prompt, message);
            Assert.DoesNotContain(key, message);
            Assert.DoesNotContain("http", message, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task Encoded_prompt_url_stays_within_safe_length_for_persian_prompts()
    {
        var handler = new Handler((_, _) => Task.FromResult(ImageResponse()));
        var prompt = new string('ب', 5000);

        await Provider(handler, Options()).GenerateAsync(new ImageGenerationRequest(prompt));

        var uri = Assert.Single(handler.Captured).Uri;
        Assert.True(uri.AbsoluteUri.Length <= 1650, $"URL length was {uri.AbsoluteUri.Length}");
        Assert.StartsWith("/prompt/", uri.AbsolutePath);
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    public async Task Dot_segment_prompt_still_targets_the_prompt_path(string prompt)
    {
        var handler = new Handler((_, _) => Task.FromResult(ImageResponse()));

        await Provider(handler, Options()).GenerateAsync(new ImageGenerationRequest(prompt));

        var uri = Assert.Single(handler.Captured).Uri;
        Assert.StartsWith("/prompt/", uri.AbsolutePath);
        Assert.Equal("image.pollinations.ai", uri.Host);
    }

    [Fact]
    public async Task Gif_bytes_are_rejected_as_unsupported()
    {
        var gif = Encoding.ASCII.GetBytes("GIF89a0000000000");
        var handler = new Handler((_, _) => Task.FromResult(ImageResponse(gif, "image/gif")));

        var ex = await Assert.ThrowsAsync<AiProviderException>(() =>
            Provider(handler, Options()).GenerateAsync(new ImageGenerationRequest("x")));

        Assert.False(ex.IsTransient);
    }

    [Fact]
    public async Task Declared_content_type_mismatch_is_normalized_to_detected_magic_bytes()
    {
        var handler = new Handler((_, _) => Task.FromResult(ImageResponse(Jpeg, "image/png")));

        var image = await Provider(handler, Options()).GenerateAsync(new ImageGenerationRequest("x"));

        Assert.Equal("image/jpeg", image.ContentType);
    }

    [Fact]
    public async Task Body_read_io_failure_is_transient_network_error()
    {
        var handler = new Handler((_, _) =>
        {
            var content = new StreamContent(new ThrowingStream());
            content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });

        var ex = await Assert.ThrowsAsync<AiProviderException>(() =>
            Provider(handler, Options()).GenerateAsync(new ImageGenerationRequest("x")));

        Assert.True(ex.IsTransient);
        Assert.Equal(AiProviderFailureKind.Network, ex.FailureKind);
    }

    [Fact]
    public async Task Oversized_body_is_rejected()
    {
        var handler = new Handler((_, _) =>
        {
            var content = new StreamContent(new EndlessImageStream());
            content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });

        var ex = await Assert.ThrowsAsync<AiProviderException>(() =>
            Provider(handler, Options()).GenerateAsync(new ImageGenerationRequest("x")));

        Assert.False(ex.IsTransient);
        Assert.Contains("بزرگ", ex.Message);
    }

    private sealed class ThrowingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("connection reset");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(new IOException("connection reset"));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class EndlessImageStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Math.Min(count, 1024 * 1024);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            buffer.Span.Slice(0, Math.Min(buffer.Length, 1024 * 1024)).Clear();
            return ValueTask.FromResult(Math.Min(buffer.Length, 1024 * 1024));
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class Handler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

        public Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) => _responder = responder;

        public List<CapturedRequest> Captured { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Captured.Add(new CapturedRequest(
                request.Method.Method,
                request.RequestUri!,
                request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("X-Api-Key", out var _) ? "present" : null));
            return _responder(request, cancellationToken);
        }
    }

    private sealed record CapturedRequest(string Method, Uri Uri, string? Authorization, string? ApiKey);
}
