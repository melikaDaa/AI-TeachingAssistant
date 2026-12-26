namespace AI.TeachingAssistant.Infrastructure.Ai;

/// <summary>Configuration for real image rendering. Comes only from configuration/env vars.</summary>
public sealed class ImageGenerationOptions
{
    public const string SectionName = "ImageGeneration";

    /// <summary>"xkiro" enables real rendering; anything else (default) leaves it off.</summary>
    public string Provider { get; set; } = string.Empty;

    public string ApiKey { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = "https://api.xkiro.com/v1";

    /// <summary>Free tier model by default; the paid quality model is opt-in.</summary>
    public string Model { get; set; } = "sensenova/sensenova-u1.5-lite";

    public string Size { get; set; } = "1024x1024";

    /// <summary>Total budget for one image job (submit + poll + download). Default 5 minutes.</summary>
    public int PollTimeoutSeconds { get; set; } = 300;

    /// <summary>Cost guard: at most this many images are rendered per section.</summary>
    public int MaxImagesPerSection { get; set; } = 2;

    /// <summary>Folder for downloaded images; empty ⇒ default under the app's App_Data.</summary>
    public string StorageRoot { get; set; } = string.Empty;

    /// <summary>Optional fallback provider used when the primary xKiro provider fails transiently.</summary>
    public ImageGenerationFallbackOptions Fallback { get; set; } = new();

    /// <summary>True only when the primary xKiro image provider has a provider name and a key.</summary>
    public bool PrimaryEnabled =>
        Provider?.Trim().Equals("xkiro", StringComparison.OrdinalIgnoreCase) == true &&
        !string.IsNullOrWhiteSpace(ApiKey);

    /// <summary>Effective availability across primary and fallback; used for image admission.</summary>
    public bool IsEnabled => PrimaryEnabled || Fallback.Enabled;

    /// <summary>Which concrete image provider selection the DI wiring must apply.</summary>
    public ImageProviderMode ProviderMode => PrimaryEnabled
        ? (Fallback.Enabled ? ImageProviderMode.PrimaryWithFallback : ImageProviderMode.PrimaryOnly)
        : (Fallback.Enabled ? ImageProviderMode.FallbackOnly : ImageProviderMode.Disabled);
}

/// <summary>Keyless fallback image provider options; disabled unless explicitly opted in.</summary>
public sealed class ImageGenerationFallbackOptions
{
    public const string DefaultBaseUrl = "https://image.pollinations.ai";
    public const string DefaultModel = "sana";
    public const int DefaultPrimaryTimeoutSeconds = 90;
    public const int DefaultTimeoutSeconds = 120;

    /// <summary>"pollinations" enables the fallback; empty or anything else disables it.</summary>
    public string Provider { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = DefaultBaseUrl;
    public string Model { get; set; } = DefaultModel;

    /// <summary>Deadline for one primary attempt before switching to the fallback. Default 90s.</summary>
    public int PrimaryTimeoutSeconds { get; set; } = DefaultPrimaryTimeoutSeconds;

    /// <summary>HTTP timeout for one fallback request including body download. Default 120s.</summary>
    public int TimeoutSeconds { get; set; } = DefaultTimeoutSeconds;

    public bool Enabled => Provider?.Trim().Equals("pollinations", StringComparison.OrdinalIgnoreCase) == true;
}

public enum ImageProviderMode
{
    Disabled,
    PrimaryOnly,
    FallbackOnly,
    PrimaryWithFallback,
}
