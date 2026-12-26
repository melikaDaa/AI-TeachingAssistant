using AI.TeachingAssistant.Application.Common;
using Microsoft.Extensions.Logging;

namespace AI.TeachingAssistant.Tests;

/// <summary>Image provider whose outcome is scripted per call; records calls and seen tokens.</summary>
internal sealed class ScriptedImageProvider : IImageProvider
{
    private readonly Func<ImageGenerationRequest, CancellationToken, Task<GeneratedImage>> _handler;
    private int _calls;
    private CancellationToken _lastToken;

    public ScriptedImageProvider(
        Func<ImageGenerationRequest, CancellationToken, Task<GeneratedImage>> handler,
        bool enabled = true,
        int maxImages = 2,
        string name = "scripted-image")
    {
        _handler = handler;
        IsEnabled = enabled;
        MaxImagesPerSection = maxImages;
        Name = name;
    }

    public string Name { get; }
    public bool IsEnabled { get; }
    public int MaxImagesPerSection { get; }
    public int Calls => Volatile.Read(ref _calls);
    public CancellationToken LastToken => _lastToken;

    public Task<GeneratedImage> GenerateAsync(ImageGenerationRequest request, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        _lastToken = cancellationToken;
        return _handler(request, cancellationToken);
    }
}

/// <summary>Captures formatted log lines for assertions.</summary>
internal sealed class ListLogger<T> : ILogger<T>
{
    public List<string> Messages { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => Messages.Add(formatter(state, exception));
}

/// <summary>Enabled in-memory image provider for pipeline tests (no network, no cost).</summary>
internal sealed class FakeImageProvider : IImageProvider
{
    public int Calls { get; private set; }
    public int ImagesPerSection { get; init; } = 2;

    public string Name => "fake-image-provider";
    public bool IsEnabled => true;
    public int MaxImagesPerSection => ImagesPerSection;

    public Task<GeneratedImage> GenerateAsync(ImageGenerationRequest request, CancellationToken cancellationToken = default)
    {
        Calls++;
        return Task.FromResult(new GeneratedImage(new byte[] { 1, 2, 3, 4, 5 }, "image/png",
            Provider: "fake-image-provider", Model: "fake-model", Usage: new ImageProviderUsage(ImageCount: 1)));
    }
}

/// <summary>In-memory image store so tests never touch the filesystem.</summary>
internal sealed class InMemoryImageStore : IImageStore
{
    private readonly Dictionary<string, StoredImage> _files = new();

    public Task<string> SaveAsync(byte[] data, string contentType, CancellationToken cancellationToken = default)
    {
        var name = Guid.NewGuid().ToString("N") + ".png";
        _files[name] = new StoredImage(data, contentType);
        return Task.FromResult("/api/images/" + name);
    }

    public Task<StoredImage?> GetAsync(string fileName, CancellationToken cancellationToken = default) =>
        Task.FromResult(_files.TryGetValue(fileName, out var image) ? image : null);
}

internal sealed class ThrowingImageStore : IImageStore
{
    public Task<string> SaveAsync(byte[] data, string contentType, CancellationToken cancellationToken = default)
        => throw new IOException("simulated storage failure");

    public Task<StoredImage?> GetAsync(string fileName, CancellationToken cancellationToken = default)
        => Task.FromResult<StoredImage?>(null);
}

internal sealed class SuccessfulMeteredImageProvider : IImageProvider
{
    public string Name => "metered-image-provider";
    public bool IsEnabled => true;
    public int MaxImagesPerSection => 1;
    public Task<GeneratedImage> GenerateAsync(ImageGenerationRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(new GeneratedImage(new byte[] { 1, 2, 3 }, "image/png", "metered-image-provider", "image-v1",
            new ImageProviderUsage(ImageCount: 1, ProviderCostMicros: 321, CostStatus: "Known")));
}
