using AI.TeachingAssistant.Application.Common;
using AI.TeachingAssistant.Application.Dtos;
using AI.TeachingAssistant.Application.Interfaces;
using AI.TeachingAssistant.Application.Mapping;
using AI.TeachingAssistant.Application.Services;
using AI.TeachingAssistant.Domain.Entities;
using AI.TeachingAssistant.Infrastructure.Ai;
using AI.TeachingAssistant.Infrastructure.Persistence;
using AI.TeachingAssistant.Infrastructure.Repositories;
using AI.TeachingAssistant.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AI.TeachingAssistant.Tests;

/// <summary>
/// End-to-end image rendering over SQLite in-memory: the image-prompt section renders images
/// (through fakes) and exposes their URLs via the DTO, and nothing is rendered when the
/// provider is disabled.
/// </summary>
public sealed class ImageRenderingTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _provider;

    public ImageRenderingTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var services = new ServiceCollection();
        services.AddScoped<ICurrentTeacher, TestCurrentTeacher>();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(_connection));
        services.AddSingleton<IAIProvider, MockAIProvider>();
        services.AddSingleton<IImageProvider>(new FakeImageProvider());
        services.AddSingleton<IImageStore>(new InMemoryImageStore());
        services.AddScoped<SectionGenerationService>();
        services.AddScoped<LessonService>();
        services.AddScoped<PackageSectionService>();
        services.AddScoped<GenerationCoordinator>();
        services.AddSingleton<ILessonRepository, LessonRepository>();
        services.AddSingleton<ITeachingPackageRepository, TeachingPackageRepository>();
        services.AddSingleton<ITeacherRepository, TeacherRepository>();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));

        _provider = services.BuildServiceProvider();

        var db = _provider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        db.Teachers.Add(new Teacher
        {
            FullName = "مریم احمدی",
            Level = TeachingLevels.MiddleSchool,
            Grade = "هفتم",
            Subjects = "علوم",
            TeachingStyle = "تعاملی",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        db.SaveChanges();
    }

    private GenerationCoordinator Coordinator => _provider.GetRequiredService<GenerationCoordinator>();

    private async Task<int> CreateLessonAsync()
    {
        var created = await _provider.GetRequiredService<LessonService>().CreateAsync(new CreateLessonRequest
        {
            Title = "سلول چیست؟",
            Subject = "علوم",
            Grade = "هفتم",
            Topic = "سلول",
            DurationMinutes = 60,
            StudentLevel = "متوسط",
            RequestedSections = new List<int> { ContentTypes.ImagePrompt },
        });
        return created.Id;
    }

    [Fact]
    public async Task Image_prompts_are_rendered_and_exposed_as_urls()
    {
        var id = await CreateLessonAsync();
        var result = await Coordinator.GeneratePackageAsync(id);
        Assert.True(result.Ok, result.Error);

        var lesson = await _provider.GetRequiredService<ILessonRepository>().GetByIdAsync(id, includePackage: true);
        var images = lesson!.Package!.MediaPrompts.Where(m => m.Kind == MediaPromptKind.Image).ToList();
        Assert.Equal(2, images.Count);
        Assert.All(images, m =>
        {
            Assert.False(string.IsNullOrWhiteSpace(m.ImageModel!.ImageUrl));
            Assert.NotNull(m.ImageModel!.ImageGeneratedAt);
        });

        var dto = lesson.ToPackageDto();
        Assert.Equal(2, dto.Media.ImagePrompts.Count);
        Assert.All(dto.Media.ImagePrompts, i => Assert.False(string.IsNullOrWhiteSpace(i.ImageUrl)));
    }

    [Fact]
    public async Task Disabled_provider_keeps_prompts_without_images()
    {
        var services = new ServiceCollection();
        services.AddScoped<ICurrentTeacher, TestCurrentTeacher>();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(_connection));
        services.AddSingleton<IAIProvider, MockAIProvider>();
        services.AddSingleton<IImageProvider, DisabledImageProvider>();
        services.AddSingleton<IImageStore>(new InMemoryImageStore());
        services.AddScoped<SectionGenerationService>();
        services.AddScoped<LessonService>();
        services.AddScoped<PackageSectionService>();
        services.AddScoped<GenerationCoordinator>();
        services.AddSingleton<ILessonRepository, LessonRepository>();
        services.AddSingleton<ITeachingPackageRepository, TeachingPackageRepository>();
        services.AddSingleton<ITeacherRepository, TeacherRepository>();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));

        using var provider = services.BuildServiceProvider();
        var id = await CreateLessonAsync();
        var result = await provider.GetRequiredService<GenerationCoordinator>().GeneratePackageAsync(id);
        Assert.True(result.Ok, result.Error);

        var lesson = await provider.GetRequiredService<ILessonRepository>().GetByIdAsync(id, includePackage: true);
        var images = lesson!.Package!.MediaPrompts.Where(m => m.Kind == MediaPromptKind.Image).ToList();
        Assert.Equal(2, images.Count);
        Assert.All(images, m => Assert.True(string.IsNullOrWhiteSpace(m.ImageModel!.ImageUrl)));
    }

    [Fact]
    public async Task Image_rendering_records_actual_count_and_keeps_unknown_image_cost_separate()
    {
        var services = new ServiceCollection();
        services.AddScoped<ICurrentTeacher, TestCurrentTeacher>();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(_connection));
        services.AddSingleton<IAIProvider, MockAIProvider>();
        services.AddSingleton<IImageProvider>(new FakeImageProvider());
        services.AddSingleton<IImageStore>(new InMemoryImageStore());
        services.AddScoped<SectionGenerationService>();
        services.AddScoped<LessonService>();
        services.AddScoped<PackageSectionService>();
        services.AddScoped<GenerationCoordinator>();
        services.AddScoped<IUsageService, AI.TeachingAssistant.Application.Services.UsageService>();
        services.AddSingleton(new UsageOptions { DailyTextUnits = 10, DailyImageUnits = 10 });
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILessonRepository, LessonRepository>();
        services.AddSingleton<ITeachingPackageRepository, TeachingPackageRepository>();
        services.AddSingleton<ITeacherRepository, TeacherRepository>();
        using var provider = services.BuildServiceProvider();

        var lessonId = await CreateLessonAsync();
        var lesson = await provider.GetRequiredService<ILessonRepository>().GetByIdAsync(lessonId, includePackage: true);
        var teacherId = lesson!.TeacherId;
        var key = "image-accounting-job";
        var usage = provider.GetRequiredService<IUsageService>();
        Assert.True(await usage.AdmitAsync(teacherId, ["image-prompt", "image"], key, imageReservations: 3));
        var coordinator = provider.GetRequiredService<GenerationCoordinator>();
        coordinator.UsageRequestKey = key;

        var result = await coordinator.GenerateSectionAsync(lessonId, ContentTypes.ImagePrompt);
        Assert.True(result.Ok, result.Error);

        var imageRows = await provider.GetRequiredService<AppDbContext>().UsageEvents.Where(x => x.Operation == "image").ToListAsync();
        Assert.Equal(2, imageRows.Count(x => !x.IsReservation && x.Succeeded));
        Assert.All(imageRows.Where(x => !x.IsReservation && x.Succeeded), row =>
        {
            Assert.Equal(1, row.ImageCount);
            Assert.Equal("fake-image-provider", row.Provider);
            Assert.Equal("Unknown", row.ImageCostStatus);
            Assert.Null(row.ImageCostMicros);
            Assert.Equal(1, row.Units); // reserved image policy unit, distinct from image quantity
        });
        Assert.Equal(1, (await usage.GetAsync(teacherId)).TextUsed); // prompt-generation operation is separately counted
        Assert.Equal(2, (await usage.GetAsync(teacherId)).ImageUsed); // reserved image quota units; actual count is ImageCount
    }

    [Fact]
    public async Task Provider_image_usage_is_not_lost_when_local_storage_fails()
    {
        var services = new ServiceCollection();
        services.AddScoped<ICurrentTeacher, TestCurrentTeacher>();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(_connection));
        services.AddSingleton<IAIProvider, MockAIProvider>();
        services.AddSingleton<IImageProvider, SuccessfulMeteredImageProvider>();
        services.AddSingleton<IImageStore, ThrowingImageStore>();
        services.AddScoped<SectionGenerationService>();
        services.AddScoped<LessonService>();
        services.AddScoped<PackageSectionService>();
        services.AddScoped<GenerationCoordinator>();
        services.AddScoped<IUsageService, AI.TeachingAssistant.Application.Services.UsageService>();
        services.AddSingleton(new UsageOptions { DailyTextUnits = 10, DailyImageUnits = 10 });
        services.AddSingleton<ILessonRepository, LessonRepository>();
        services.AddSingleton<ITeachingPackageRepository, TeachingPackageRepository>();
        services.AddSingleton<ITeacherRepository, TeacherRepository>();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        using var provider = services.BuildServiceProvider();
        var lessonId = await CreateLessonAsync();
        var lesson = await provider.GetRequiredService<ILessonRepository>().GetByIdAsync(lessonId, includePackage: true);
        var key = "image-storage-failure";
        var usage = provider.GetRequiredService<IUsageService>();
        Assert.True(await usage.AdmitAsync(lesson!.TeacherId, ["image-prompt", "image"], key, imageReservations: 1));
        var coordinator = provider.GetRequiredService<GenerationCoordinator>();
        coordinator.UsageRequestKey = key;

        Assert.True((await coordinator.GenerateSectionAsync(lessonId, ContentTypes.ImagePrompt)).Ok);
        var row = await provider.GetRequiredService<AppDbContext>().UsageEvents.SingleAsync(x => x.RequestKey == UsageReservationKeys.Image(key, 0));
        Assert.True(row.Succeeded); // provider-generated image remains billable although local storage failed
        Assert.Equal(1, row.ImageCount);
        Assert.Equal("metered-image-provider", row.Provider);
        Assert.Equal("image-v1", row.Model);
        Assert.Equal(321, row.ImageCostMicros);
        Assert.Equal("Known", row.ImageCostStatus);
        Assert.Equal("provider-cost-reported", row.OutcomeDetail);
    }

    [Fact]
    public async Task Unused_image_reservation_slot_is_released_when_fewer_slots_are_rendered()
    {
        var services = new ServiceCollection();
        services.AddScoped<ICurrentTeacher, TestCurrentTeacher>();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(_connection));
        services.AddSingleton<IAIProvider, MockAIProvider>();
        services.AddSingleton<IImageProvider>(new FakeImageProvider { ImagesPerSection = 3 });
        services.AddSingleton<IImageStore>(new InMemoryImageStore());
        services.AddScoped<SectionGenerationService>();
        services.AddScoped<LessonService>();
        services.AddScoped<PackageSectionService>();
        services.AddScoped<GenerationCoordinator>();
        services.AddScoped<IUsageService, AI.TeachingAssistant.Application.Services.UsageService>();
        services.AddSingleton(new UsageOptions { DailyTextUnits = 10, DailyImageUnits = 10 });
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILessonRepository, LessonRepository>();
        services.AddSingleton<ITeachingPackageRepository, TeachingPackageRepository>();
        services.AddSingleton<ITeacherRepository, TeacherRepository>();
        using var provider = services.BuildServiceProvider();

        var lessonId = await CreateLessonAsync();
        var lesson = await provider.GetRequiredService<ILessonRepository>().GetByIdAsync(lessonId, includePackage: true);
        var teacherId = lesson!.TeacherId;
        var key = "image-unused-slot";
        var usage = provider.GetRequiredService<IUsageService>();
        Assert.True(await usage.AdmitAsync(teacherId, ["image-prompt", "image"], key, imageReservations: 3));
        var coordinator = provider.GetRequiredService<GenerationCoordinator>();
        coordinator.UsageRequestKey = key;

        Assert.True((await coordinator.GenerateSectionAsync(lessonId, ContentTypes.ImagePrompt)).Ok);

        var rows = await provider.GetRequiredService<AppDbContext>().UsageEvents
            .Where(x => x.Operation == "image").ToListAsync();
        Assert.DoesNotContain(rows, r => r.IsReservation);
        Assert.Equal(2, rows.Count(r => r.Succeeded));
        Assert.Equal(2, (await usage.GetAsync(teacherId)).ImageUsed);
    }

    [Fact]
    public async Task Second_image_slot_failure_is_finalized_after_first_success()
    {
        var services = new ServiceCollection();
        services.AddScoped<ICurrentTeacher, TestCurrentTeacher>();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(_connection));
        services.AddSingleton<IAIProvider, MockAIProvider>();
        var call = 0;
        services.AddSingleton<IImageProvider>(new ScriptedImageProvider((_, _) => Interlocked.Increment(ref call) == 1
            ? Task.FromResult(new GeneratedImage(new byte[] { 1, 2, 3 }, "image/png", "xkiro", "model", new ImageProviderUsage(ImageCount: 1)))
            : Task.FromException<GeneratedImage>(new AiProviderException("boom", isTransient: true)),
            maxImages: 2, name: "scripted-image"));
        services.AddSingleton<IImageStore>(new InMemoryImageStore());
        services.AddScoped<SectionGenerationService>();
        services.AddScoped<LessonService>();
        services.AddScoped<PackageSectionService>();
        services.AddScoped<GenerationCoordinator>();
        services.AddScoped<IUsageService, AI.TeachingAssistant.Application.Services.UsageService>();
        services.AddSingleton(new UsageOptions { DailyTextUnits = 10, DailyImageUnits = 10 });
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILessonRepository, LessonRepository>();
        services.AddSingleton<ITeachingPackageRepository, TeachingPackageRepository>();
        services.AddSingleton<ITeacherRepository, TeacherRepository>();
        using var provider = services.BuildServiceProvider();

        var lessonId = await CreateLessonAsync();
        var lesson = await provider.GetRequiredService<ILessonRepository>().GetByIdAsync(lessonId, includePackage: true);
        var teacherId = lesson!.TeacherId;
        var key = "image-second-slot-failure";
        var usage = provider.GetRequiredService<IUsageService>();
        Assert.True(await usage.AdmitAsync(teacherId, ["image-prompt", "image"], key, imageReservations: 2));
        var coordinator = provider.GetRequiredService<GenerationCoordinator>();
        coordinator.UsageRequestKey = key;

        Assert.True((await coordinator.GenerateSectionAsync(lessonId, ContentTypes.ImagePrompt)).Ok);

        var rows = await provider.GetRequiredService<AppDbContext>().UsageEvents
            .Where(x => x.Operation == "image" && !x.IsReservation)
            .OrderBy(x => x.RequestKey).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.Succeeded && r.ImageCount == 1);
        Assert.Contains(rows, r => !r.Succeeded && r.ImageCount == 0 && r.Units == 0);
    }

    public void Dispose()
    {
        _provider.Dispose();
        _connection.Dispose();
    }
}
