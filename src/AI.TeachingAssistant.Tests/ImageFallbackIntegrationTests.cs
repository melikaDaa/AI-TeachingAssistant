using System.Net;
using System.Net.Http.Headers;
using System.Text;
using AI.TeachingAssistant.Application.Common;
using AI.TeachingAssistant.Infrastructure.Ai;
using Xunit;

namespace AI.TeachingAssistant.Tests;

/// <summary>
/// End-to-end contract tests for the image fallback: a transient xKiro failure
/// (HTTP 500 on job creation) must fall back to the keyless Pollinations
/// provider, while a non-transient xKiro failure (HTTP 400) must not.
/// All HTTP is faked; no network and no cost.
/// </summary>
public sealed class ImageFallbackIntegrationTests
{
    private static readonly byte[] Png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    private static ImageGenerationOptions Options() => new()
    {
        Provider = "xkiro",
        ApiKey = "test-key",
        BaseUrl = "https://api.xkiro.com/v1",
        Model = "sensenova/sensenova-u1.5-lite",
        Size = "1024x1024",
        MaxImagesPerSection = 2,
        Fallback = new ImageGenerationFallbackOptions { Provider = "pollinations", Model = "sana" },
    };

    [Fact]
    public async Task Transient_primary_failure_falls_back_to_pollinations()
    {
        var xKiroHandler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var pollHandler = new RecordingHandler(_ => ImageResponse(Png, "image/png"));
        var composite = BuildComposite(xKiroHandler, pollHandler);

        Assert.True(composite.IsEnabled);
        Assert.Equal(2, composite.MaxImagesPerSection);

        var image = await composite.GenerateAsync(new ImageGenerationRequest("a plant cell"));

        // The primary was attempted (submit returned 500)...
        Assert.Single(xKiroHandler.Requests);
        var xKiroRequest = xKiroHandler.Requests[0];
        Assert.Equal(HttpMethod.Post, xKiroRequest.Method);
        Assert.Equal("Bearer", xKiroRequest.Headers.Authorization?.Scheme);
        // ...but the fallback produced the image.
        Assert.Single(pollHandler.Requests);
        var pollRequest = pollHandler.Requests[0];
        Assert.Equal(HttpMethod.Get, pollRequest.Method);
        Assert.Null(pollRequest.Headers.Authorization);
        Assert.Equal(
            "https://image.pollinations.ai/prompt/a%20plant%20cell?width=1024&height=1024&nologo=true&model=sana",
            pollRequest.RequestUri!.AbsoluteUri);

        Assert.Equal("pollinations", image.Provider);
        Assert.Equal("sana", image.Model);
        Assert.Equal("image/png", image.ContentType);
        Assert.Equal(Png, image.Data);
        Assert.NotNull(image.Usage);
        Assert.Equal(1, image.Usage!.ImageCount);
        Assert.Null(image.Usage.ProviderCostMicros);
        Assert.Equal("Unknown", image.Usage.CostStatus);

        // The composite name is bounded (UsageEvent.Provider has a 80-char cap).
        Assert.True(composite.Name.Length <= 80);
    }

    [Fact]
    public async Task Non_transient_primary_failure_does_not_fall_back()
    {
        var xKiroHandler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest));
        var pollHandler = new RecordingHandler(_ => throw new InvalidOperationException("fallback must not be called"));
        var composite = BuildComposite(xKiroHandler, pollHandler);

        await Assert.ThrowsAsync<AiProviderException>(() => composite.GenerateAsync(new ImageGenerationRequest("x")));

        Assert.Single(xKiroHandler.Requests);
        Assert.Empty(pollHandler.Requests);
    }

    [Fact]
    public async Task Unreachable_primary_network_error_falls_back_to_pollinations()
    {
        var xKiroHandler = new ThrowingHandler(new HttpRequestException("No such host is known"));
        var pollHandler = new RecordingHandler(_ => ImageResponse(Png, "image/png"));
        var composite = BuildComposite(xKiroHandler, pollHandler);

        var image = await composite.GenerateAsync(new ImageGenerationRequest("a plant cell"));

        // The primary could not be reached; the fallback image was used.
        Assert.Single(pollHandler.Requests);
        Assert.Equal("pollinations", image.Provider);
        Assert.Equal("image/png", image.ContentType);
    }

    private static FallbackImageProvider BuildComposite(HttpMessageHandler xKiroHandler, HttpMessageHandler pollHandler)
    {
        var options = Options();
        var xKiroHttp = new HttpClient(xKiroHandler) { BaseAddress = new Uri(options.BaseUrl + "/") };
        var pollHttp = new HttpClient(pollHandler) { BaseAddress = new Uri("https://image.pollinations.ai/") };
        var xKiro = new XKiroImageProvider(xKiroHttp, options);
        var poll = new PollinationsImageProvider(pollHttp, options);
        return new FallbackImageProvider(xKiro, poll, options);
    }

    private static HttpResponseMessage ImageResponse(byte[] bytes, string mediaType)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        private readonly Exception _exception;

        public ThrowingHandler(Exception exception) => _exception = exception;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(_exception);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(_responder(request));
        }
    }
}
