using AI.TeachingAssistant.Application.Common;
using AI.TeachingAssistant.Application.Interfaces;
using AI.TeachingAssistant.Application.Services;
using AI.TeachingAssistant.Infrastructure.Ai;
using AI.TeachingAssistant.Infrastructure.Persistence;
using AI.TeachingAssistant.Infrastructure.Repositories;
using AI.TeachingAssistant.Infrastructure.Generation;
using AI.TeachingAssistant.Infrastructure.Storage;
using AI.TeachingAssistant.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Identity;
using AI.TeachingAssistant.Domain.Entities;

namespace AI.TeachingAssistant.Infrastructure;

public static class DependencyInjection
{
    /// <summary>Registers database, repositories, application services, AI provider and the background worker.</summary>
    public static IServiceCollection AddTeachingAssistantInfrastructure(this IServiceCollection services, IConfiguration configuration, bool isDevelopment = false)
    {
        // ---------- Database (SQLite for MVP; Postgres later via the same DbContext) ----------
        var connectionString = configuration.GetConnectionString("Default") ?? "Data Source=madreseai.db";
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(connectionString));
        var usageOptions = new UsageOptions();
        configuration.GetSection(UsageOptions.SectionName).Bind(usageOptions);
        if (usageOptions.DailyTextUnits <= 0) usageOptions.DailyTextUnits = 120;
        if (usageOptions.DailyImageUnits <= 0) usageOptions.DailyImageUnits = 24;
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
        // The key falls back to the text AI key, so one xKiro key covers both modalities.
        var imageOptions = new ImageGenerationOptions();
        configuration.GetSection(ImageGenerationOptions.SectionName).Bind(imageOptions);
        imageOptions.Provider = FirstNonEmpty(Environment.GetEnvironmentVariable("AI_IMAGE_PROVIDER"), imageOptions.Provider);
        imageOptions.ApiKey = FirstNonEmpty(Environment.GetEnvironmentVariable("AI_IMAGE_API_KEY"), imageOptions.ApiKey, aiOptions.ApiKey);
        imageOptions.BaseUrl = FirstNonEmpty(Environment.GetEnvironmentVariable("AI_IMAGE_BASE_URL"), imageOptions.BaseUrl, aiOptions.BaseUrl);
        imageOptions.Model = FirstNonEmpty(Environment.GetEnvironmentVariable("AI_IMAGE_MODEL"), imageOptions.Model);
        imageOptions.Size = FirstNonEmpty(Environment.GetEnvironmentVariable("AI_IMAGE_SIZE"), imageOptions.Size);
        imageOptions.StorageRoot = FirstNonEmpty(Environment.GetEnvironmentVariable("AI_IMAGE_STORAGE_ROOT"), imageOptions.StorageRoot);

        services.AddSingleton(imageOptions);
        services.AddSingleton<IImageStore>(new FileImageStore(imageOptions.StorageRoot));

        if (imageOptions.IsEnabled)
        {
            services.AddHttpClient<IImageProvider, XKiroImageProvider>((sp, http) =>
            {
                var opts = sp.GetRequiredService<ImageGenerationOptions>();
                http.BaseAddress = new Uri(opts.BaseUrl.TrimEnd('/') + "/");
                http.Timeout = TimeSpan.FromSeconds(60);
            });
        }
        else
        {
            services.AddSingleton<IImageProvider, DisabledImageProvider>();
        }

        // ---------- Repositories ----------
        services.AddScoped<ITeacherRepository, TeacherRepository>();
        services.AddScoped<ILessonRepository, LessonRepository>();
        services.AddScoped<ITeachingPackageRepository, TeachingPackageRepository>();
        services.AddScoped<PasswordAuthenticationService>();
        services.AddScoped<IPasswordHasher<Teacher>, PasswordHasher<Teacher>>();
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

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;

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
