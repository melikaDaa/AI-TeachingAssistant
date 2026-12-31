using AI.TeachingAssistant.Application.Common;
using AI.TeachingAssistant.Application.Interfaces;
using AI.TeachingAssistant.Application.Services;
using AI.TeachingAssistant.Infrastructure.Ai;
using AI.TeachingAssistant.Infrastructure.Persistence;
using AI.TeachingAssistant.Infrastructure.Repositories;
using AI.TeachingAssistant.Infrastructure.Generation;
using AI.TeachingAssistant.Infrastructure.Storage;
using AI.TeachingAssistant.Infrastructure.Security;
using System.Net.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Identity;
using AI.TeachingAssistant.Domain.Entities;

namespace AI.TeachingAssistant.Infrastructure;

public static class DependencyInjection
{
    /// <summary>Registers database, repositories, application services, AI provider and the background worker.</summary>
    public static IServiceCollection AddTeachingAssistantInfrastructure(this IServiceCollection services, IConfiguration configuration, bool isDevelopment = false)
    {
        // ---------- Database (SQLite for MVP; Postgres later via the same DbContext) ----------
        var connectionString = ResolveConnectionString(configuration);
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(connectionString));
        var usageOptions = new UsageOptions();
        configuration.GetSection(UsageOptions.SectionName).Bind(usageOptions);
        if (usageOptions.DailyTextUnits <= 0) usageOptions.DailyTextUnits = 120;
        if (usageOptions.DailyImageUnits <= 0) usageOptions.DailyImageUnits = 18;
        if (usageOptions.TextSectionUnits <= 0) usageOptions.TextSectionUnits = 1;
        if (usageOptions.RegenerateUnits <= 0) usageOptions.RegenerateUnits = 1;
        if (usageOptions.ImageUnits <= 0) usageOptions.ImageUnits = 1;
        if (usageOptions.ReservationLeaseMinutes <= 0) usageOptions.ReservationLeaseMinutes = 120;
        if (usageOptions.ReconciliationIntervalMinutes <= 0) usageOptions.ReconciliationIntervalMinutes = 5;
        if (usageOptions.LeaseHeartbeatSeconds <= 0) usageOptions.LeaseHeartbeatSeconds = 30;
        if (usageOptions.MaxPromptTokensPerOperation < 0) usageOptions.MaxPromptTokensPerOperation = 0;
        if (usageOptions.MaxCompletionTokensPerOperation < 0) usageOptions.MaxCompletionTokensPerOperation = 0;
        if (usageOptions.MaxTotalTokensPerOperation < 0) usageOptions.MaxTotalTokensPerOperation = 0;
        if (usageOptions.DailyTokenLimit < 0) usageOptions.DailyTokenLimit = 0;
        if (usageOptions.MonthlyTokenLimit < 0) usageOptions.MonthlyTokenLimit = 0;
        usageOptions.WorkerId = string.IsNullOrWhiteSpace(usageOptions.WorkerId)
            ? $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}"
            : usageOptions.WorkerId;
        services.AddSingleton(usageOptions);
        // Single configurable price table. Empty by default: unpriced models stay "Unknown".
        var pricing = new AiPriceCatalog();
        configuration.GetSection(AiPriceCatalog.SectionName).Bind(pricing);
        services.AddSingleton(pricing);

        services.AddScoped<UsageService>();
        services.AddScoped<IUsageService>(sp => sp.GetRequiredService<UsageService>());

        // ---------- AI provider (xKiro is mandatory outside development) ----------
        var aiOptions = new OpenAiCompatibleOptions();
        configuration.GetSection(OpenAiCompatibleOptions.SectionName).Bind(aiOptions);

        // Environment variables win over appsettings (spec Step 3 §5):
        //   AI_PROVIDER / AI_API_KEY / AI_BASE_URL / AI_MODEL  — generic
        //   XKIRO_API_KEY                                      — xKiro-specific alias
        var resolvedApiKey = ResolveApiKey(
            Environment.GetEnvironmentVariable("AI_API_KEY"),
            Environment.GetEnvironmentVariable("XKIRO_API_KEY"),
            aiOptions.ApiKey);
        aiOptions.ApiKey = resolvedApiKey.Value;
        LogApiKeyMetadata(resolvedApiKey);
        aiOptions.BaseUrl = FirstNonEmpty(Environment.GetEnvironmentVariable("AI_BASE_URL"), aiOptions.BaseUrl);
        aiOptions.Model = FirstNonEmpty(Environment.GetEnvironmentVariable("AI_MODEL"), aiOptions.Model);
        // Pre-call money reservations use the configured model's price when one exists.
        if (string.IsNullOrWhiteSpace(usageOptions.PricingModel)) usageOptions.PricingModel = aiOptions.Model;
        // Phase 3: optional fallback model (failover OFF unless set).
        aiOptions.FallbackModel = FirstNonEmpty(Environment.GetEnvironmentVariable("AI_FALLBACK_MODEL"), aiOptions.FallbackModel);
        var provider = FirstNonEmpty(
            Environment.GetEnvironmentVariable("AI_PROVIDER"),
            configuration["AI:Provider"],
            isDevelopment ? "mock" : "xkiro");
        if (!isDevelopment && !provider.Equals("xkiro", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Production requires AI_PROVIDER=xkiro; mock and other providers are forbidden.");
        if (!isDevelopment && string.IsNullOrWhiteSpace(aiOptions.ApiKey))
            throw new InvalidOperationException("Production requires AI_API_KEY or XKIRO_API_KEY to be configured.");
        // Persisted alongside token counts so cost can be attributed even after a model failover.
        aiOptions.ProviderId = FirstNonEmpty(
            Environment.GetEnvironmentVariable("AI_PROVIDER_ID"), provider, "openai-compatible");

        services.AddSingleton(aiOptions);
        // "xkiro" and "openai" both mean: real provider over the OpenAI-compatible client.
        // Mock is an explicit development-only choice. Invalid production providers fail fast.
        if (provider.Equals("xkiro", StringComparison.OrdinalIgnoreCase) ||
            (isDevelopment && provider.Equals("openai", StringComparison.OrdinalIgnoreCase)))
        {
            // The real provider needs its BaseUrl (config/env) wired onto the HttpClient —
            // chat/completions is called as a relative URI against this base address.
            services.AddHttpClient<IAIProvider, OpenAiCompatibleProvider>((sp, http) =>
            {
                var opts = sp.GetRequiredService<OpenAiCompatibleOptions>();
                // Trailing slash is required: base "…/v1" + relative "chat/completions"
                // would otherwise resolve to "…/chat/completions" (dropping /v1 → 404).
                http.BaseAddress = new Uri(opts.BaseUrl.TrimEnd('/') + "/");
                http.Timeout = TimeSpan.FromSeconds(opts.TimeoutSeconds);
            });
        }
        else if (provider.Equals("mock", StringComparison.OrdinalIgnoreCase) && isDevelopment)
        {
            services.AddSingleton<IAIProvider, MockAIProvider>();
        }
        else
        {
            throw new InvalidOperationException($"AI provider '{provider}' is not allowed. Configure xkiro.");
        }

        // ---------- Image generation (OFF by default; xKiro free model when enabled) ----------
        //   AI_IMAGE_PROVIDER / AI_IMAGE_MODEL / AI_IMAGE_BASE_URL / AI_IMAGE_API_KEY
        //   AI_IMAGE_FALLBACK_PROVIDER / _BASE_URL / _MODEL / _PRIMARY_TIMEOUT_SECONDS / _TIMEOUT_SECONDS
        // The key falls back to the text AI key, so one xKiro key covers both modalities.
        // The keyless fallback (Pollinations) is a separate opt-in and never inherits aiOptions.BaseUrl.
        var imageOptions = new ImageGenerationOptions();
        configuration.GetSection(ImageGenerationOptions.SectionName).Bind(imageOptions);
        imageOptions.Provider = FirstNonEmpty(Environment.GetEnvironmentVariable("AI_IMAGE_PROVIDER"), imageOptions.Provider);
        imageOptions.ApiKey = FirstNonEmpty(Environment.GetEnvironmentVariable("AI_IMAGE_API_KEY"), imageOptions.ApiKey, aiOptions.ApiKey);
        imageOptions.BaseUrl = FirstNonEmpty(Environment.GetEnvironmentVariable("AI_IMAGE_BASE_URL"), imageOptions.BaseUrl, aiOptions.BaseUrl);
        imageOptions.Model = FirstNonEmpty(Environment.GetEnvironmentVariable("AI_IMAGE_MODEL"), imageOptions.Model);
        imageOptions.Size = FirstNonEmpty(Environment.GetEnvironmentVariable("AI_IMAGE_SIZE"), imageOptions.Size);
        imageOptions.StorageRoot = FirstNonEmpty(Environment.GetEnvironmentVariable("AI_IMAGE_STORAGE_ROOT"), imageOptions.StorageRoot);
        imageOptions.Fallback = ResolveImageFallbackOptions(imageOptions.Fallback, Environment.GetEnvironmentVariable);

        services.AddSingleton(imageOptions);
        services.AddSingleton<IImageStore>(new FileImageStore(imageOptions.StorageRoot));
        services.AddImageGeneration();

        // ---------- Repositories ----------
        services.AddScoped<ITeacherRepository, TeacherRepository>();
        services.AddScoped<ILessonRepository, LessonRepository>();
        services.AddScoped<ITeachingPackageRepository, TeachingPackageRepository>();
        services.AddScoped<PasswordAuthenticationService>();
        services.AddScoped<IPasswordHasher<Teacher>, PasswordHasher<Teacher>>();
        // ---------- Phone OTP login (request/verify code) ----------
        // Development can opt into the in-memory fake sender (DevelopmentAuth:UseFakeOtpSender);
        // outside Development exactly one real provider is registered, chosen by Auth:OtpProvider
        // ("melipayamak" by default, "smsir" and "kavenegar" as retained alternatives).
        services.Configure<KavenegarOptions>(configuration.GetSection(KavenegarOptions.SectionName));
        var melipayamakOptions = new MelipayamakOptions();
        configuration.GetSection(MelipayamakOptions.SectionName).Bind(melipayamakOptions);
        melipayamakOptions.Username = FirstNonEmpty(Environment.GetEnvironmentVariable("MELIPAYAMAK_USERNAME"), melipayamakOptions.Username);
        melipayamakOptions.Password = FirstNonEmpty(Environment.GetEnvironmentVariable("MELIPAYAMAK_PASSWORD"), melipayamakOptions.Password);
        var melipayamakBodyIdEnv = Environment.GetEnvironmentVariable("MELIPAYAMAK_BODY_ID");
        if (!string.IsNullOrWhiteSpace(melipayamakBodyIdEnv))
        {
            if (!long.TryParse(melipayamakBodyIdEnv, out var parsedMelipayamakBodyId) || parsedMelipayamakBodyId <= 0)
                throw new InvalidOperationException("MELIPAYAMAK_BODY_ID must be a positive number (the approved pattern code).");
            melipayamakOptions.BodyId = parsedMelipayamakBodyId;
        }
        services.Configure<MelipayamakOptions>(options =>
        {
            options.BaseUrl = melipayamakOptions.BaseUrl;
            options.Username = melipayamakOptions.Username;
            options.Password = melipayamakOptions.Password;
            options.BodyId = melipayamakOptions.BodyId;
        });
        var smsIrOptions = new SmsIrOptions();
        configuration.GetSection(SmsIrOptions.SectionName).Bind(smsIrOptions);
        smsIrOptions.ApiKey = FirstNonEmpty(Environment.GetEnvironmentVariable("SMSIR_API_KEY"), smsIrOptions.ApiKey);
        var smsIrTemplateId = FirstNonEmpty(Environment.GetEnvironmentVariable("SMSIR_TEMPLATE_ID"), smsIrOptions.TemplateId > 0 ? smsIrOptions.TemplateId.ToString() : string.Empty);
        smsIrOptions.TokenParameterName = FirstNonEmpty(Environment.GetEnvironmentVariable("SMSIR_TOKEN_PARAM"), smsIrOptions.TokenParameterName);
        if (long.TryParse(smsIrTemplateId, out var parsedTemplateId) && parsedTemplateId > 0) smsIrOptions.TemplateId = parsedTemplateId;
        services.Configure<SmsIrOptions>(options =>
        {
            options.BaseUrl = smsIrOptions.BaseUrl;
            options.ApiKey = smsIrOptions.ApiKey;
            options.TemplateId = smsIrOptions.TemplateId;
            options.TokenParameterName = smsIrOptions.TokenParameterName;
        });
        services.AddScoped<PhoneOtpService>();
        if (isDevelopment && configuration.GetValue<bool>("DevelopmentAuth:UseFakeOtpSender"))
        {
            services.AddSingleton<DevelopmentFakeOtpSender>();
            services.AddSingleton<IPhoneOtpSender>(sp => sp.GetRequiredService<DevelopmentFakeOtpSender>());
            services.AddSingleton<IDevelopmentOtpCodeReader>(sp => sp.GetRequiredService<DevelopmentFakeOtpSender>());
        }
        else
        {
            var otpProvider = FirstNonEmpty(configuration["Auth:OtpProvider"], "melipayamak");
            if (!otpProvider.Equals("melipayamak", StringComparison.OrdinalIgnoreCase) &&
                !otpProvider.Equals("smsir", StringComparison.OrdinalIgnoreCase) &&
                !otpProvider.Equals("kavenegar", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Auth:OtpProvider '{otpProvider}' is not supported; use 'melipayamak', 'smsir' or 'kavenegar'.");
            if (otpProvider.Equals("kavenegar", StringComparison.OrdinalIgnoreCase))
            {
                services.AddHttpClient<IPhoneOtpSender, KavenegarOtpSender>((sp, http) =>
                {
                    var options = sp.GetRequiredService<IOptions<KavenegarOptions>>().Value;
                    http.BaseAddress = new Uri(options.BaseUrl);
                    // The browser aborts at 30 s; bound the server call below that so both
                    // sides agree on when the attempt is over.
                    http.Timeout = TimeSpan.FromSeconds(25);
                });
            }
            else if (otpProvider.Equals("smsir", StringComparison.OrdinalIgnoreCase))
            {
                services.AddHttpClient<IPhoneOtpSender, SmsIrOtpSender>((sp, http) =>
                {
                    var options = sp.GetRequiredService<IOptions<SmsIrOptions>>().Value;
                    http.BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/");
                    http.Timeout = TimeSpan.FromSeconds(25);
                });
            }
            else
            {
                // Fail fast at startup when the selected provider's configuration is unusable.
                if (melipayamakOptions.BodyId < 0)
                    throw new InvalidOperationException("Melipayamak:BodyId must be a positive number (the approved pattern code).");
                if (!Uri.TryCreate(melipayamakOptions.BaseUrl, UriKind.Absolute, out var melipayamakBaseUri) ||
                    !string.Equals(melipayamakBaseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Melipayamak:BaseUrl must be an absolute https URL.");
                services.AddHttpClient<IPhoneOtpSender, MelipayamakOtpSender>((sp, http) =>
                {
                    var options = sp.GetRequiredService<IOptions<MelipayamakOptions>>().Value;
                    http.BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/");
                    http.Timeout = TimeSpan.FromSeconds(25);
                });
            }
        }
        services.AddScoped<CurrentTeacherContext>();
        services.AddScoped<ICurrentTeacherContext>(sp => sp.GetRequiredService<CurrentTeacherContext>());
        services.AddScoped<ICurrentTeacher>(sp => sp.GetRequiredService<CurrentTeacherContext>());
        // ---------- Application services ----------
        services.AddScoped<LessonService>();
        services.AddScoped<TeacherService>();
        services.AddScoped<PackageSectionService>();
        services.AddScoped<SectionGenerationService>();
        services.AddScoped<GenerationCoordinator>();

        // ---------- Background generation ----------
        services.AddSingleton<GenerationJobQueue>();
        services.AddSingleton<IGenerationJobQueue>(sp => sp.GetRequiredService<GenerationJobQueue>());
        services.AddHostedService<GenerationJobWorker>();
        services.AddHostedService<UsageReconciliationWorker>();

        return services;
    }

    /// <summary>
    /// Registers exactly one <see cref="IImageProvider"/> according to the resolved enablement:
    /// primary + fallback (decorator), primary only, fallback only, or disabled. The caller
    /// registers <see cref="ImageGenerationOptions"/> first.
    /// </summary>
    public static IServiceCollection AddImageGeneration(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var mode = services.LastOrDefault(d => d.ServiceType == typeof(ImageGenerationOptions))?.ImplementationInstance
            as ImageGenerationOptions;
        if (mode is null)
            throw new InvalidOperationException("ImageGenerationOptions must be registered before AddImageGeneration.");

        switch (mode.ProviderMode)
        {
            case ImageProviderMode.PrimaryWithFallback:
                services.AddHttpClient<XKiroImageProvider>((sp, http) =>
                {
                    var opts = sp.GetRequiredService<ImageGenerationOptions>();
                    http.BaseAddress = new Uri(opts.BaseUrl.TrimEnd('/') + "/");
                    // The provider bounds the whole job with PollTimeoutSeconds and the decorator
                    // bounds the primary attempt with PrimaryTimeoutSeconds; a smaller fixed
                    // HttpClient timeout here would silently shorten the configured budget.
                    http.Timeout = Timeout.InfiniteTimeSpan;
                }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(CreateImageFallbackHandler);
                services.AddHttpClient<PollinationsImageProvider>((sp, http) =>
                {
                    var opts = sp.GetRequiredService<ImageGenerationOptions>();
                    http.BaseAddress = new Uri(opts.Fallback.BaseUrl.TrimEnd('/') + "/");
                    http.Timeout = TimeSpan.FromSeconds(Math.Clamp(opts.Fallback.TimeoutSeconds, 1, 3600));
                }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(CreateImageFallbackHandler);
                services.AddTransient<IImageProvider>(sp => new FallbackImageProvider(
                    sp.GetRequiredService<XKiroImageProvider>(),
                    sp.GetRequiredService<PollinationsImageProvider>(),
                    sp.GetRequiredService<ImageGenerationOptions>(),
                    sp.GetService<ILogger<FallbackImageProvider>>()));
                break;
            case ImageProviderMode.PrimaryOnly:
                services.AddHttpClient<XKiroImageProvider>((sp, http) =>
                {
                    var opts = sp.GetRequiredService<ImageGenerationOptions>();
                    http.BaseAddress = new Uri(opts.BaseUrl.TrimEnd('/') + "/");
                    // Bounded by XKiroImageProvider's PollTimeoutSeconds linked token.
                    http.Timeout = Timeout.InfiniteTimeSpan;
                }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(CreateImageFallbackHandler);
                services.AddTransient<IImageProvider>(sp => sp.GetRequiredService<XKiroImageProvider>());
                break;
            case ImageProviderMode.FallbackOnly:
                services.AddHttpClient<PollinationsImageProvider>((sp, http) =>
                {
                    var opts = sp.GetRequiredService<ImageGenerationOptions>();
                    http.BaseAddress = new Uri(opts.Fallback.BaseUrl.TrimEnd('/') + "/");
                    http.Timeout = TimeSpan.FromSeconds(Math.Clamp(opts.Fallback.TimeoutSeconds, 1, 3600));
                }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(CreateImageFallbackHandler);
                services.AddTransient<IImageProvider>(sp => sp.GetRequiredService<PollinationsImageProvider>());
                break;
            default:
                services.AddSingleton<IImageProvider, DisabledImageProvider>();
                break;
        }

        return services;
    }

    /// <summary>Fallback image fetches never follow redirects or use ambient proxies.</summary>
    private static SocketsHttpHandler CreateImageFallbackHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
    };

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;

    /// <summary>
    /// Resolves the SQLite connection string. Precedence: the hosting panel's
    /// <c>ConnectionStrings:Default</c> (env <c>ConnectionStrings__Default</c> or appsettings)
    /// → <c>SQLITE_PATH</c> → <c>DATABASE_URL</c> (plain-path form only) → the development
    /// default, which <c>Web/Program.cs</c> anchors to the content root. Whitespace counts as
    /// unset so a blank panel variable can never silently create an unnamed on-disk database.
    /// Deliberately does NOT read a Dockerfile-baked <c>ConnectionStrings__Default</c>: image
    /// ENV and panel env collide case-insensitively and the winner is unpredictable, which
    /// previously pointed production at an ephemeral file the panel never showed.
    /// Kept pure (injectable environment reader) so tests never mutate process-wide variables.
    /// </summary>
    public static string ResolveConnectionString(
        IConfiguration configuration,
        Func<string, string?>? getEnvironment = null)
    {
        getEnvironment ??= Environment.GetEnvironmentVariable;

        var configured = configuration.GetConnectionString("Default");
        if (!string.IsNullOrWhiteSpace(configured))
            return configured.Trim();

        var sqlitePath = getEnvironment("SQLITE_PATH");
        if (!string.IsNullOrWhiteSpace(sqlitePath))
            return $"Data Source={sqlitePath.Trim()}";

        // DATABASE_URL is accepted only in plain-path form; URL forms (postgres://…)
        // belong to other datastores and must never reach the SQLite provider.
        var databaseUrl = getEnvironment("DATABASE_URL");
        if (!string.IsNullOrWhiteSpace(databaseUrl) &&
            !databaseUrl.Contains("://", StringComparison.Ordinal))
            return $"Data Source={databaseUrl.Trim()}";

        return "Data Source=madreseai.db";
    }

    /// <summary>
    /// Resolves the keyless fallback image-provider options with environment overrides winning
    /// over configuration. Kept pure (injectable environment reader) so tests never mutate
    /// process-wide environment variables.
    /// </summary>
    public static ImageGenerationFallbackOptions ResolveImageFallbackOptions(
        ImageGenerationFallbackOptions configured, Func<string, string?> getEnvironment)
    {
        ArgumentNullException.ThrowIfNull(configured);
        ArgumentNullException.ThrowIfNull(getEnvironment);
        var baseUrl = FirstNonEmpty(
            getEnvironment("AI_IMAGE_FALLBACK_BASE_URL"),
            configured.BaseUrl,
            ImageGenerationFallbackOptions.DefaultBaseUrl).Trim();
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException(
                "ImageGeneration:Fallback:BaseUrl (AI_IMAGE_FALLBACK_BASE_URL) must be an absolute http or https URL.");
        }

        return new ImageGenerationFallbackOptions
        {
            Provider = FirstNonEmpty(getEnvironment("AI_IMAGE_FALLBACK_PROVIDER"), configured.Provider).Trim(),
            BaseUrl = baseUrl,
            Model = FirstNonEmpty(getEnvironment("AI_IMAGE_FALLBACK_MODEL"), configured.Model, ImageGenerationFallbackOptions.DefaultModel).Trim(),
            PrimaryTimeoutSeconds = SecondsWithinRange(getEnvironment("AI_IMAGE_FALLBACK_PRIMARY_TIMEOUT_SECONDS"), configured.PrimaryTimeoutSeconds, ImageGenerationFallbackOptions.DefaultPrimaryTimeoutSeconds),
            TimeoutSeconds = SecondsWithinRange(getEnvironment("AI_IMAGE_FALLBACK_TIMEOUT_SECONDS"), configured.TimeoutSeconds, ImageGenerationFallbackOptions.DefaultTimeoutSeconds),
        };
    }

    private static int SecondsWithinRange(string? raw, int configured, int fallback)
    {
        int value;
        if (int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            value = parsed;
        else
            value = configured > 0 ? configured : fallback;
        return Math.Clamp(value, 1, 3600);
    }

    public static ApiKeyResolution ResolveApiKey(string? genericEnvironment, string? xKiroEnvironment, string? configured)
    {
        var (source, value) = !string.IsNullOrWhiteSpace(genericEnvironment)
            ? ("AI_API_KEY", genericEnvironment!)
            : !string.IsNullOrWhiteSpace(xKiroEnvironment)
                ? ("XKIRO_API_KEY", xKiroEnvironment!)
                : !string.IsNullOrWhiteSpace(configured)
                    ? ("configuration", configured!)
                    : ("none", string.Empty);

        return new ApiKeyResolution(source, value, value.Length, value.Length == 0,
            value.Length > 0 && char.IsWhiteSpace(value[0]), value.Length > 0 && char.IsWhiteSpace(value[^1]),
            Positions(value, '\r'), Positions(value, '\n'));
    }

    private static string Positions(string value, char character)
    {
        var positions = Enumerable.Range(0, value.Length).Where(i => value[i] == character).ToArray();
        if (positions.Length == 0) return "none";
        var start = positions.Contains(0);
        var end = positions.Contains(value.Length - 1);
        var inside = positions.Any(i => i > 0 && i < value.Length - 1);
        return string.Join('+', new[] { start ? "start" : null, end ? "end" : null, inside ? "inside" : null }.Where(x => x is not null));
    }

    private static void LogApiKeyMetadata(ApiKeyResolution metadata)
    {
        Console.WriteLine(
            $"info: AI API key metadata: source={metadata.Source}, empty={metadata.Empty}, length={metadata.Length}, edgeWhitespace={metadata.EdgeWhitespace}, CR={metadata.CrPositions}, LF={metadata.LfPositions}");
    }

    public sealed record ApiKeyResolution(string Source, string Value, int Length, bool Empty,
        bool LeadingWhitespace, bool TrailingWhitespace, string CrPositions, string LfPositions)
    {
        public string EdgeWhitespace => LeadingWhitespace || TrailingWhitespace
            ? $"leading:{LeadingWhitespace},trailing:{TrailingWhitespace}" : "none";
    }
}
