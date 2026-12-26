using System.Diagnostics;
using System.Globalization;
using System.Text;
using AI.TeachingAssistant.Application.Common;
using Microsoft.Extensions.Logging;

namespace AI.TeachingAssistant.Infrastructure.Ai;

/// <summary>
/// Keyless fallback image provider over Pollinations' simple GET endpoint. Serves as the
/// secondary provider when xKiro fails transiently. The prompt travels inside the request URL,
/// so this provider must never log the URL or the prompt itself.
/// </summary>
public sealed class PollinationsImageProvider : IImageProvider
{
    /// <summary>Bound on the URL-encoded prompt so the GET URL stays within common server/proxy limits.</summary>
    private const int MaxEncodedPromptChars = 1500;
    private const int MaxImageBytes = 15 * 1024 * 1024;
    private const int DefaultDimension = 1024;
    private const int MinDimension = 64;
    private const int MaxDimension = 2048;

    private readonly HttpClient _http;
    private readonly ImageGenerationOptions _options;
    private readonly ILogger<PollinationsImageProvider>? _logger;

    public PollinationsImageProvider(HttpClient http, ImageGenerationOptions options, ILogger<PollinationsImageProvider>? logger = null)
    {
        _http = http;
        _options = options;
        _logger = logger;
    }

    public string Name => $"Pollinations Image ({ModelName})";

    public bool IsEnabled => _options.Fallback.Enabled;

    public int MaxImagesPerSection => Math.Max(0, _options.MaxImagesPerSection);

    private string ModelName => string.IsNullOrWhiteSpace(_options.Fallback.Model)
        ? ImageGenerationFallbackOptions.DefaultModel
        : _options.Fallback.Model.Trim();
    private string BaseUrl => string.IsNullOrWhiteSpace(_options.Fallback.BaseUrl)
        ? ImageGenerationFallbackOptions.DefaultBaseUrl
        : _options.Fallback.BaseUrl.Trim();

    public async Task<GeneratedImage> GenerateAsync(ImageGenerationRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt))
            throw new AiProviderException("پرامپت تصویر خالی است.");

        var prompt = request.Prompt.Trim();
        var encodedPrompt = EncodePromptWithinLimit(prompt);
        var (width, height) = ParseSize(_options.Size);
        var model = ModelName;

        // Relative URI resolves against the typed HttpClient BaseAddress (configured BaseUrl).
        var uri = $"prompt/{encodedPrompt}" +
                  $"?width={width.ToString(CultureInfo.InvariantCulture)}" +
                  $"&height={height.ToString(CultureInfo.InvariantCulture)}" +
                  $"&nologo=true&model={Uri.EscapeDataString(model)}";

        _logger?.LogInformation(
            "Image request via Pollinations ({Model}): promptChars={Chars} size={Width}x{Height}",
            model, prompt.Length, width, height);

        var timeoutSeconds = _options.Fallback.TimeoutSeconds > 0
            ? Math.Min(_options.Fallback.TimeoutSeconds, 3600)
            : ImageGenerationFallbackOptions.DefaultTimeoutSeconds;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        var startedAt = Stopwatch.GetTimestamp();
        HttpResponseMessage response;
        try
        {
            using var message = new HttpRequestMessage(
                HttpMethod.Get,
                new Uri(BaseUrl.TrimEnd('/') + "/" + uri, UriKind.Absolute));
            // No Authorization header: the Pollinations tier is keyless.
            response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AiProviderException("تولید تصویر بیش از حد طول کشید. لطفاً دوباره تلاش کنید.", isTransient: true, failureKind: AiProviderFailureKind.Timeout);
        }
        catch (HttpRequestException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AiProviderException("ارتباط با سرویس جایگزین تولید تصویر برقرار نشد. لطفاً دوباره تلاش کنید.", isTransient: true, failureKind: AiProviderFailureKind.Network);
        }
        catch (IOException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AiProviderException("ارتباط با سرویس جایگزین تولید تصویر برقرار نشد. لطفاً دوباره تلاش کنید.", isTransient: true, failureKind: AiProviderFailureKind.Network);
        }

        using var responseScope = response;
        var status = (int)response.StatusCode;
        if (status == 429)
        {
            _logger?.LogWarning("Pollinations image request was rate limited");
            throw new AiProviderException("تعداد درخواست‌های تولید تصویر بیش از حد مجاز است. لطفاً کمی بعد دوباره تلاش کنید.", isTransient: true, failureKind: AiProviderFailureKind.RateLimited);
        }
        if (status == 408)
            throw new AiProviderException("تولید تصویر بیش از حد طول کشید. لطفاً دوباره تلاش کنید.", isTransient: true, failureKind: AiProviderFailureKind.Timeout);
        if (status is 401 or 403)
        {
            _logger?.LogWarning("Pollinations rejected the image request: status={Status}", status);
            throw new AiProviderException("سرویس جایگزین تولید تصویر اجازه دسترسی نداد.");
        }
        if (status >= 500)
        {
            _logger?.LogWarning("Pollinations image request failed: status={Status}", status);
            throw new AiProviderException("سرویس جایگزین تولید تصویر در پاسخ‌دهی به مشکل خورد. لطفاً دوباره تلاش کنید.", isTransient: true, failureKind: AiProviderFailureKind.Server);
        }
        if (!response.IsSuccessStatusCode)
        {
            _logger?.LogWarning("Pollinations rejected the image request: status={Status}", status);
            throw new AiProviderException("سرویس جایگزین تولید تصویر درخواست را نپذیرفت.");
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(mediaType) || !mediaType.StartsWith("image/", StringComparison.Ordinal))
        {
            _logger?.LogWarning(
                "Pollinations returned a non-image response: status={Status} contentType={ContentType}",
                status, mediaType ?? "<missing>");
            throw new AiProviderException("پاسخ سرویس جایگزین تولید تصویر با ساختار مورد انتظار سازگار نبود.");
        }

        byte[] data;
        try
        {
            data = await ReadBodyAsync(response, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AiProviderException("تولید تصویر بیش از حد طول کشید. لطفاً دوباره تلاش کنید.", isTransient: true, failureKind: AiProviderFailureKind.Timeout);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (IOException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AiProviderException("ارتباط با سرویس جایگزین تولید تصویر برقرار نشد. لطفاً دوباره تلاش کنید.", isTransient: true, failureKind: AiProviderFailureKind.Network);
        }
        catch (HttpRequestException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AiProviderException("ارتباط با سرویس جایگزین تولید تصویر برقرار نشد. لطفاً دوباره تلاش کنید.", isTransient: true, failureKind: AiProviderFailureKind.Network);
        }

        if (data.Length == 0)
            throw new AiProviderException("تصویر تولیدشده خالی بود.");
        var detectedType = DetectImageType(data);
        if (detectedType is null)
        {
            _logger?.LogWarning(
                "Pollinations returned non-image or unsupported bytes: contentType={ContentType} bytes={Bytes}",
                mediaType, data.Length);
            throw new AiProviderException("پاسخ سرویس جایگزین تولید تصویر با ساختار مورد انتظار سازگار نبود.");
        }

        // Trust the actual magic bytes when they disagree with the declared header, so stored
        // files always get the matching extension and served content type.
        var declaredType = mediaType == "image/jpg" ? "image/jpeg" : mediaType;
        if (!string.Equals(declaredType, detectedType, StringComparison.Ordinal))
            _logger?.LogWarning(
                "Pollinations content-type mismatch: declared={Declared} detected={Detected}",
                declaredType, detectedType);
        var contentType = detectedType;
        _logger?.LogInformation(
            "Image downloaded via Pollinations: bytes={Bytes} contentType={ContentType} elapsedMs={ElapsedMs}",
            data.Length, contentType, (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);

        // Cost is not reported by Pollinations: keep it explicitly Unknown, never zero.
        return new GeneratedImage(
            data,
            contentType,
            Provider: "pollinations",
            Model: model,
            Usage: new ImageProviderUsage(ImageCount: 1));
    }

    private static async Task<byte[]> ReadBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxImageBytes)
                throw new AiProviderException("تصویر تولیدشده بیش از حد بزرگ بود.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static (int Width, int Height) ParseSize(string? size)
    {
        if (string.IsNullOrWhiteSpace(size))
            return (DefaultDimension, DefaultDimension);

        var parts = size.Split('x', 'X');
        if (parts.Length != 2)
            return (DefaultDimension, DefaultDimension);

        if (!int.TryParse(parts[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var width) ||
            !int.TryParse(parts[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var height) ||
            width < MinDimension || width > MaxDimension ||
            height < MinDimension || height > MaxDimension)
        {
            return (DefaultDimension, DefaultDimension);
        }

        return (width, height);
    }

    /// <summary>
    /// Escapes the prompt and truncates on code-point boundaries so the encoded segment fits
    /// <see cref="MaxEncodedPromptChars"/>. A bare "." or ".." gets a trailing space so URI
    /// normalization cannot collapse the "/prompt/" path segment.
    /// </summary>
    private static string EncodePromptWithinLimit(string prompt)
    {
        if (prompt is "." or "..")
            prompt += " ";

        var builder = new StringBuilder(Math.Min(MaxEncodedPromptChars, prompt.Length * 3));
        for (var i = 0; i < prompt.Length;)
        {
            var width = i + 1 < prompt.Length &&
                        char.IsHighSurrogate(prompt[i]) &&
                        char.IsLowSurrogate(prompt[i + 1])
                ? 2
                : 1;
            var piece = Uri.EscapeDataString(prompt.Substring(i, width));
            if (builder.Length + piece.Length > MaxEncodedPromptChars)
                break;
            builder.Append(piece);
            i += width;
        }
        return builder.ToString();
    }

    private static string? DetectImageType(byte[] data)
    {
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return "image/jpeg";
        if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
            return "image/png";
        if (data.Length >= 12 && data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F' &&
            data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P')
            return "image/webp";
        return null;
    }
}
