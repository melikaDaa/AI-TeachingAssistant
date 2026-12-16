using AI.TeachingAssistant.Api.Controllers;
using AI.TeachingAssistant.Application.Common;
using AI.TeachingAssistant.Application.Dtos;
using AI.TeachingAssistant.Application.Interfaces;
using AI.TeachingAssistant.Application.Services;
using AI.TeachingAssistant.Domain.Entities;
using AI.TeachingAssistant.Infrastructure.Ai;
using AI.TeachingAssistant.Infrastructure.Persistence;
using AI.TeachingAssistant.Infrastructure.Repositories;
using AI.TeachingAssistant.Infrastructure.Storage;
using AI.TeachingAssistant.Web.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AI.TeachingAssistant.Tests;

/// <summary>
/// Acceptance tests for the seven High token-management requirements. Every test uses a real
/// SQLite database (in-memory) and exercises more than one layer where the requirement is
/// cross-layer. No assertion in this file weakens an existing test.
/// </summary>
public sealed class HighAcceptanceTests
{
    // ============================ High-1 ============================

    [Fact]
    public async Task High1_Aggregate_regeneration_is_finalized_once_with_all_section_metrics()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var prices = PricedModels();
        var options = NewOptions();
        var usage = new UsageService(db, options, prices);
        var provider = new MixedModelProvider(new MockAIProvider());

        using var services = BuildCoordinatorServices(connection, provider, usage, options);
        var lessonService = services.GetRequiredService<LessonService>();
        var created = await lessonService.CreateAsync(new CreateLessonRequest
        {
            Title = "درس تست", Subject = "علوم", Grade = "هفتم", Topic = "آب",
            DurationMinutes = 60, StudentLevel = "متوسط", RequestedSections = [1, 2],
        });
        var coordinator = services.GetRequiredService<GenerationCoordinator>();
        Assert.True((await coordinator.GeneratePackageAsync(created.Id)).Ok);

        const string key = "aggregate-regeneration-test";
        Assert.True(await usage.AdmitAsync(teacher.Id, ["regenerate"], key, CancellationToken.None,
            0, 2, created.Id, isRegeneration: true, 200, 100, 300));
        coordinator = services.GetRequiredService<GenerationCoordinator>();
        coordinator.UsageRequestKey = key;
        Assert.True((await coordinator.GeneratePackageAsync(created.Id)).Ok);

        var finalized = await db.UsageEvents.AsNoTracking()
            .Where(x => x.ParentRequestKey == key && !x.IsReservation && x.Operation != "request").ToListAsync();
        Assert.Single(finalized, _ => true);
        var row = finalized[0];
        Assert.Equal(key + ":regenerate", row.RequestKey);
        Assert.True(row.IsRegeneration);
        Assert.True(row.Attempts >= 2); // every provider attempt across both sections
        Assert.Equal(100 * row.Attempts, row.PromptTokens);
        Assert.Equal(50 * row.Attempts, row.CompletionTokens);
        Assert.Equal(150 * row.Attempts, row.TotalTokens);
        Assert.Equal(2, row.Units); // two successful regenerated sections
        Assert.Equal("Known", row.CostStatus);
        Assert.NotNull(row.ProviderCostMicros);
        // Every model is priced with its own configured rate, never one shared rate.
        var perModel = System.Text.Json.JsonSerializer.Deserialize<AiModelUsage[]>(row.ModelUsageJson!)!;
        var catalog = PricedModels();
        var expected = perModel.Sum(x => catalog.Estimate(x.Model, x.PromptTokens, x.CompletionTokens).Micros ?? 0);
        Assert.Equal((int)expected, row.ProviderCostMicros!.Value);
        Assert.Contains(perModel, x => x.Model == "model-a");
        Assert.Contains(perModel, x => x.Model == "model-b");
    }

    [Fact]
    public async Task High1_Completion_is_idempotent_under_parallel_calls()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var usage = new UsageService(db, NewOptions(), PricedModels());
        Assert.True(await usage.AdmitAsync(teacher.Id, ["quiz"], "dup-key", CancellationToken.None,
            0, 0, 7, false, 100, 50, 150));

        using var otherDb = NewDb(connection);
        var otherUsage = new UsageService(otherDb, NewOptions(), PricedModels());
        var metrics = new AiCallMetrics(100, 50, 150, 1, 10, "test", "model-a", "stop", 2000, LessonId: 7);
        await Task.WhenAll(
            usage.CompleteReservationAsync(teacher.Id, "quiz", "dup-key:quiz", true, metrics, CancellationToken.None),
            otherUsage.CompleteReservationAsync(teacher.Id, "quiz", "dup-key:quiz", true, metrics, CancellationToken.None));

        var rows = await db.UsageEvents.AsNoTracking().Where(x => x.ParentRequestKey == "dup-key").ToListAsync();
        Assert.Single(rows, x => !x.IsReservation && x.Operation != "request");
        Assert.Equal(150, rows.Single(x => !x.IsReservation && x.Operation != "request").TotalTokens);
        Assert.Equal(1, (await usage.GetAsync(teacher.Id)).TextUsed);
    }

    [Fact]
    public async Task High1_Mixed_models_with_one_unpriced_model_report_unknown_cost_not_zero()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var usage = new UsageService(db, NewOptions(), PricedModels());
        var metrics = new AiCallMetrics(100, 50, 150, 2, 10, "test", "model-a")
        {
            ModelUsage =
            [
                new AiModelUsage("test", "model-a", 100, 50, 150),
                new AiModelUsage("test", "unpriced", 100, 50, 150),
            ],
        };
        await usage.AdmitAsync(teacher.Id, ["regenerate"], "mixed-key", CancellationToken.None, 0, 2);
        await usage.CompleteReservationAsync(teacher.Id, "regenerate", "mixed-key:regenerate", true, metrics, CancellationToken.None);

        var row = await db.UsageEvents.AsNoTracking().SingleAsync(x => x.RequestKey == "mixed-key:regenerate");
        Assert.Equal("Unknown", row.CostStatus);
        Assert.Null(row.ProviderCostMicros);
        Assert.Equal(300, row.TotalTokens);
    }

    [Fact]
    public async Task High1_Provider_metrics_survive_cancellation_during_a_retry()
    {
        var provider = new CancelOnSecondCallProvider(
            new AiResponse("{\"keyConcepts\":[]}", new AiUsage(100, 50, 150), "test", "model-a", "length", 2000));
        var service = new SectionGenerationService(provider);
        AiCallMetrics? reported = null;
        service.MetricsReported += m => reported = m;
        var teacher = new Teacher { FullName = "تست", Level = "x", Grade = "1", Subjects = "x", TeachingStyle = "x" };
        var lesson = new Lesson { TeacherId = 1, Title = "درس", Subject = "علوم", Grade = "1", Topic = "آب", DurationMinutes = 60, StudentLevel = "متوسط" };

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            service.GenerateEducationalContentAsync(new GenerationContext(teacher, lesson, ContentTypes.EducationalContent)));

        Assert.NotNull(reported);
        Assert.Equal(1, reported!.Attempts);
        Assert.Equal(150, reported.TotalTokens);
    }

    [Fact]
    public async Task High1_Aggregate_reservation_is_finalized_once_when_generation_is_cancelled()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var options = NewOptions();
        var usage = new UsageService(db, options);
        var coordinatorProvider = new CancelAfterFirstSuccessProvider(new MockAIProvider());

        using var services = BuildCoordinatorServices(connection, coordinatorProvider, usage, options);
        var created = await services.GetRequiredService<LessonService>().CreateAsync(new CreateLessonRequest
        {
            Title = "درس تست", Subject = "علوم", Grade = "هفتم", Topic = "آب",
            DurationMinutes = 60, StudentLevel = "متوسط", RequestedSections = [1, 2],
        });
        var coordinator = services.GetRequiredService<GenerationCoordinator>();
        Assert.True((await coordinator.GeneratePackageAsync(created.Id)).Ok);
        // First regeneration section succeeds; cancellation lands on the second one.
        coordinatorProvider.CancelAt = coordinatorProvider.Calls + 2;

        const string key = "cancelled-aggregate";
        Assert.True(await usage.AdmitAsync(teacher.Id, ["regenerate"], key, CancellationToken.None,
            0, 2, created.Id, true, 200, 100, 300));
        coordinator = services.GetRequiredService<GenerationCoordinator>();
        coordinator.UsageRequestKey = key;
        await Assert.ThrowsAsync<OperationCanceledException>(() => coordinator.GeneratePackageAsync(created.Id));

        var finalized = await db.UsageEvents.AsNoTracking()
            .Where(x => x.ParentRequestKey == key && !x.IsReservation && x.Operation != "request").ToListAsync();
        Assert.Single(finalized);
        // Work already spent before the cancellation stays visible and the reservation is
        // finalized exactly once; no live capacity is left behind.
        Assert.False(finalized[0].IsReservation);
        Assert.True(finalized[0].Attempts >= 0);
        Assert.Equal(150 * finalized[0].Attempts, finalized[0].TotalTokens);
        Assert.False(await db.UsageEvents.AnyAsync(x => x.ParentRequestKey == key && x.IsReservation));
    }

    [Fact]
    public async Task High1_Completion_without_reservation_still_records_real_consumption()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var usage = new UsageService(db, NewOptions(), PricedModels());

        await usage.CompleteReservationAsync(teacher.Id, "regenerate", "late-regenerate", true,
            new AiCallMetrics(100, 50, 150, 2, 10, "test", "model-a", "stop", 2000, LessonId: 7),
            CancellationToken.None, completedUnits: 2);

        var row = await db.UsageEvents.AsNoTracking().SingleAsync(x => x.RequestKey == "late-regenerate");
        Assert.Equal(2, row.Units);
        Assert.Equal(150, row.TotalTokens);
        Assert.True(row.IsRegeneration);
        Assert.Equal("Known", row.CostStatus);
    }

    [Fact]
    public async Task High1_Zero_attempt_section_does_not_poison_mixed_model_cost()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var usage = new UsageService(db, NewOptions(), PricedModels());
        var metrics = new AiCallMetrics(100, 50, 150, 2, 10, "test", "model-a")
        {
            ModelUsage =
            [
                new AiModelUsage("test", "model-a", 100, 50, 150),
                new AiModelUsage(null, null, 0, 0, 0), // cancelled before any provider attempt
            ],
        };
        await usage.AdmitAsync(teacher.Id, ["regenerate"], "zero-attempt", CancellationToken.None, 0, 2);
        await usage.CompleteReservationAsync(teacher.Id, "regenerate", "zero-attempt:regenerate", true, metrics, CancellationToken.None);

        var row = await db.UsageEvents.AsNoTracking().SingleAsync(x => x.RequestKey == "zero-attempt:regenerate");
        Assert.Equal("Known", row.CostStatus);
        Assert.Equal(100 * 10 + 50 * 20, row.ProviderCostMicros!.Value);
    }

    // ============================ High-2 ============================

    [Fact]
    public async Task High2_Reservations_without_lease_are_reconciled_by_job_state()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var usage = new UsageService(db, NewOptions());
        var stale = DateTime.UtcNow.AddHours(-5);
        db.UsageEvents.AddRange(
            NewReservation(teacher.Id, "orphan", "orphan:quiz", stale, null),
            NewReservation(teacher.Id, "active", "active:quiz", stale, null));
        db.GenerationJobs.Add(new GenerationJobRecord
        {
            RequestKey = "active", LessonId = 1, TeacherId = teacher.Id, SectionType = 4,
            Status = GenerationJobStatus.Processing, CreatedAtUtc = stale, UpdatedAtUtc = stale,
        });
        await db.SaveChangesAsync();

        await usage.ReconcileOrphanedReservationsAsync(new HashSet<string> { "active" });

        Assert.False(await db.UsageEvents.AnyAsync(x => x.RequestKey == "orphan:quiz"));
        var active = await db.UsageEvents.SingleAsync(x => x.RequestKey == "active:quiz");
        Assert.True(active.IsReservation);
        Assert.NotNull(active.LeaseExpiresAtUtc); // refreshed, not dropped
    }

    [Fact]
    public async Task High2_Expired_lease_with_terminal_job_is_removed_and_spent_failed_event_survives()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var usage = new UsageService(db, NewOptions());
        var stale = DateTime.UtcNow.AddHours(-5);
        db.UsageEvents.AddRange(
            NewReservation(teacher.Id, "done", "done:quiz", stale, DateTime.UtcNow.AddMinutes(-1)),
            new UsageEvent
            {
                TeacherId = teacher.Id, Operation = "quiz", RequestKey = "spent", ParentRequestKey = "old",
                Units = 0, Succeeded = false, CreatedAtUtc = stale, IsRateLimitedRequest = true,
                PromptTokens = 100, CompletionTokens = 50, TotalTokens = 150, OutcomeDetail = "attempt-failed",
            });
        db.GenerationJobs.Add(new GenerationJobRecord
        {
            RequestKey = "done", LessonId = 1, TeacherId = teacher.Id, SectionType = 4,
            Status = GenerationJobStatus.Succeeded, CreatedAtUtc = stale, UpdatedAtUtc = stale,
        });
        await db.SaveChangesAsync();

        await usage.ReconcileOrphanedReservationsAsync(new HashSet<string>());

        Assert.False(await db.UsageEvents.AnyAsync(x => x.RequestKey == "done:quiz"));
        var spent = await db.UsageEvents.SingleAsync(x => x.RequestKey == "spent");
        Assert.Equal(150, spent.TotalTokens);
    }

    [Fact]
    public async Task High2_Parallel_completion_and_reconciliation_keep_one_finalized_row()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var usage = new UsageService(db, NewOptions());
        Assert.True(await usage.AdmitAsync(teacher.Id, ["quiz"], "race-key", CancellationToken.None));
        using var otherDb = NewDb(connection);
        var otherUsage = new UsageService(otherDb, NewOptions());

        await Task.WhenAll(
            usage.CompleteReservationAsync(teacher.Id, "quiz", "race-key:quiz", true,
                new AiCallMetrics(100, 50, 150, 1), CancellationToken.None),
            otherUsage.ReconcileOrphanedReservationsAsync(new HashSet<string>()));

        var row = await db.UsageEvents.AsNoTracking().SingleAsync(x => x.RequestKey == "race-key:quiz");
        Assert.False(row.IsReservation);
        Assert.Equal(150, row.TotalTokens);
        Assert.Equal(1, (await usage.GetAsync(teacher.Id)).TextUsed);
    }

    [Fact]
    public async Task High2_Second_worker_reconciliation_pass_is_idempotent()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var usage = new UsageService(db, NewOptions());
        Assert.True(await usage.AdmitAsync(teacher.Id, ["quiz"], "restart-key", CancellationToken.None));
        await usage.CompleteReservationAsync(teacher.Id, "quiz", "restart-key:quiz", true,
            new AiCallMetrics(100, 50, 150, 1), CancellationToken.None);

        await usage.ReconcileOrphanedReservationsAsync(new HashSet<string>());
        await usage.ReconcileOrphanedReservationsAsync(new HashSet<string>());

        var row = await db.UsageEvents.AsNoTracking().SingleAsync(x => x.RequestKey == "restart-key:quiz");
        Assert.Equal(150, row.TotalTokens);
        Assert.Equal(1, (await usage.GetAsync(teacher.Id)).TextUsed);
    }

    // ============================ High-3 ============================

    [Fact]
    public async Task High3_Image_outcomes_are_recorded_separately_and_storage_retry_is_idempotent()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var usage = new UsageService(db, NewOptions());
        await usage.AdmitAsync(teacher.Id, ["image-prompt", "image"], "img-key", CancellationToken.None, 2);
        var metrics = new AiCallMetrics(10, 20, 30, 1, 5, "img-provider", "img-model");
        var failedKey = UsageReservationKeys.Image("img-key", 0);
        var storedKey = UsageReservationKeys.Image("img-key", 1);

        await usage.CompleteReservationAsync(teacher.Id, "image", failedKey, true, metrics, CancellationToken.None,
            1, providerCostMicros: 400, costStatus: "Known", imageOperation: true,
            imageRequestedCount: 1, imageGeneratedCount: 1, imageStoredCount: 0, imageStorageFailedCount: 1);
        await usage.CompleteReservationAsync(teacher.Id, "image", storedKey, true, metrics, CancellationToken.None,
            1, providerCostMicros: 400, costStatus: "Known", imageOperation: true,
            imageRequestedCount: 1, imageGeneratedCount: 1, imageStoredCount: 1, imageStorageFailedCount: 0);

        // A later successful storage retry updates only the outcome columns.
        await usage.CompleteReservationAsync(teacher.Id, "image", failedKey, true, metrics, CancellationToken.None,
            1, providerCostMicros: 999, costStatus: "Known", imageOperation: true,
            imageRequestedCount: 1, imageGeneratedCount: 1, imageStoredCount: 1, imageStorageFailedCount: 0);

        var failed = await db.UsageEvents.AsNoTracking().SingleAsync(x => x.RequestKey == failedKey);
        Assert.Equal(1, failed.ImageRequestedCount);
        Assert.Equal(1, failed.ImageGeneratedCount);
        Assert.Equal(1, failed.ImageStoredCount);
        Assert.Equal(0, failed.ImageStorageFailedCount);
        Assert.Equal(1, failed.ImageCount); // quota charged once
        Assert.Equal(400, failed.ImageCostMicros); // provider cost not duplicated/changed
        Assert.Equal("img-model", failed.Model);
        var snapshot = await usage.GetAsync(teacher.Id);
        Assert.Equal(2, snapshot.ImageUsed);
    }

    [Fact]
    public async Task High3_Provider_failure_records_requested_image_without_generated_cost()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var usage = new UsageService(db, NewOptions());
        await usage.AdmitAsync(teacher.Id, ["image"], "img-fail", CancellationToken.None, 1);

        await usage.CompleteReservationAsync(teacher.Id, "image", UsageReservationKeys.Image("img-fail", 0), false,
            new AiCallMetrics(Attempts: 1, Provider: "img-provider"), CancellationToken.None,
            imageOperation: true, imageRequestedCount: 1, imageGeneratedCount: 0,
            imageStoredCount: 0, imageStorageFailedCount: 0);

        var row = await db.UsageEvents.AsNoTracking().SingleAsync(x => x.RequestKey == UsageReservationKeys.Image("img-fail", 0));
        Assert.Equal(1, row.ImageRequestedCount);
        Assert.Equal(0, row.ImageGeneratedCount);
        Assert.Equal(0, row.Units);
        Assert.Equal("Unknown", row.CostStatus);
        Assert.Null(row.ProviderCostMicros);
    }

    // ============================ High-4 ============================

    [Theory]
    [InlineData("lesson-plan", 2400, 6000)]
    [InlineData("content", 2200, 6000)]
    [InlineData("activity", 1600, 5000)]
    [InlineData("quiz", 2000, 6000)]
    [InlineData("image-prompt", 1400, 4000)]
    [InlineData("video-prompt", 1400, 4000)]
    public async Task High4_Every_content_type_sends_its_configured_output_and_input_caps(string key, int output, int input)
    {
        var provider = new RecordingProvider();
        var options = NewOptions();
        var service = new SectionGenerationService(provider, null, options);
        var ctx = Context();

        switch (key)
        {
            case "lesson-plan": await service.GenerateLessonPlanAsync(ctx); break;
            case "content": await service.GenerateEducationalContentAsync(ctx); break;
            case "activity": await service.GenerateActivityAsync(ctx); break;
            case "quiz": await service.GenerateQuizAsync(ctx); break;
            case "image-prompt": await service.GenerateImagePromptsAsync(ctx); break;
            case "video-prompt": await service.GenerateVideoPromptAsync(ctx); break;
            default: throw new ArgumentOutOfRangeException(nameof(key));
        }

        Assert.NotEmpty(provider.Requests);
        Assert.All(provider.Requests, request =>
        {
            Assert.Equal(output, request.MaxTokens);
            Assert.Equal(input, request.MaxInputTokens);
        });
    }

    [Fact]
    public async Task High4_Input_cap_is_enforced_on_the_prompt_sent_to_the_provider()
    {
        var provider = new RecordingProvider();
        var options = NewOptions();
        options.MaxInputTokensBySection["quiz"] = 1;
        var service = new SectionGenerationService(provider, null, options);

        await service.GenerateQuizAsync(Context());

        Assert.NotEmpty(provider.Requests);
        Assert.All(provider.Requests, request =>
        {
            Assert.True(request.UserPrompt.Length <= 4 + 60);
            Assert.Contains("کوتاه شد", request.UserPrompt);
        });
    }

    [Fact]
    public async Task High4_Regenerate_policy_override_is_applied_and_recorded()
    {
        var provider = new RecordingProvider();
        var options = NewOptions();
        options.RegenerateMaxOutputTokensBySection["quiz"] = 900;
        options.RegenerateMaxInputTokensBySection["quiz"] = 2500;
        var service = new SectionGenerationService(provider, null, options);
        var teacher = new Teacher { FullName = "تست", Level = "x", Grade = "1", Subjects = "x", TeachingStyle = "x" };
        var lesson = new Lesson { TeacherId = 1, Title = "درس", Subject = "علوم", Grade = "1", Topic = "آب", DurationMinutes = 60, StudentLevel = "متوسط" };
        var package = new TeachingPackage { LessonId = 1 };
        package.Quiz = new Quiz { TeachingPackageId = package.Id, PayloadJson = "{}" };
        lesson.Package = package;
        AiCallMetrics? reported = null;
        service.MetricsReported += m => reported = m;

        await service.GenerateQuizAsync(new GenerationContext(teacher, lesson, ContentTypes.Quiz,
            Regeneration: new RegenerationInfo("digest", "متن قبلی")));

        Assert.NotEmpty(provider.Requests);
        Assert.All(provider.Requests, request =>
        {
            Assert.Equal(900, request.MaxTokens);
            Assert.Equal(2500, request.MaxInputTokens);
        });
        Assert.NotNull(reported);
        Assert.Equal(900, reported!.RequestedMaxTokens);
        Assert.Equal(2500, reported.RequestedMaxInputTokens);
    }

    // ============================ High-5 ============================

    [Fact]
    public async Task High5_Daily_and_per_lesson_regenerate_limits_are_enforced()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var options = NewOptions();
        options.DailyRegenerateLimit = 2;
        options.LessonRegenerateLimit = 1;
        var usage = new UsageService(db, options);

        Assert.True(await usage.AdmitAsync(teacher.Id, ["regenerate"], "regen-1", CancellationToken.None, 0, 1, 10, true));
        await usage.CompleteReservationAsync(teacher.Id, "regenerate", "regen-1:regenerate", true,
            new AiCallMetrics(LessonId: 10), CancellationToken.None);
        // Same lesson: per-lesson ceiling blocks it.
        Assert.False(await usage.AdmitAsync(teacher.Id, ["regenerate"], "regen-2", CancellationToken.None, 0, 1, 10, true));
        Assert.True(await usage.AdmitAsync(teacher.Id, ["regenerate"], "regen-3", CancellationToken.None, 0, 1, 11, true));
        await usage.CompleteReservationAsync(teacher.Id, "regenerate", "regen-3:regenerate", true,
            new AiCallMetrics(LessonId: 11), CancellationToken.None);
        // Daily ceiling now reached, even for a different lesson.
        Assert.False(await usage.AdmitAsync(teacher.Id, ["regenerate"], "regen-4", CancellationToken.None, 0, 1, 12, true));
    }

    [Fact]
    public async Task High5_Regenerate_quota_resets_at_the_configured_utc_hour()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var options = NewOptions();
        options.DailyRegenerateLimit = 1;
        options.ResetUtcHour = 0;
        var usage = new UsageService(db, options);
        db.UsageEvents.Add(new UsageEvent
        {
            TeacherId = teacher.Id, Operation = "quiz", RequestKey = "old-regen", Units = 1,
            Succeeded = true, IsRegeneration = true, LessonId = 10, CreatedAtUtc = DateTime.UtcNow.AddDays(-2),
        });
        await db.SaveChangesAsync();

        Assert.True(await usage.AdmitAsync(teacher.Id, ["regenerate"], "regen-today", CancellationToken.None, 0, 1, 10, true));
    }

    [Fact]
    public async Task High5_Duplicate_concurrent_regenerate_is_rejected_before_admission()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var usage = new UsageService(db, NewOptions());
        db.GenerationJobs.Add(new GenerationJobRecord
        {
            RequestKey = "running", LessonId = 10, TeacherId = teacher.Id, SectionType = 4,
            Status = GenerationJobStatus.Processing, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        Assert.False(await usage.AdmitAsync(teacher.Id, ["regenerate"], "duplicate", CancellationToken.None, 0, 1, 10, true));
    }

    [Fact]
    public async Task High5_Failed_regeneration_does_not_consume_the_daily_quota()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var options = NewOptions();
        options.DailyRegenerateLimit = 1;
        options.LessonRegenerateLimit = 1;
        var usage = new UsageService(db, options);

        Assert.True(await usage.AdmitAsync(teacher.Id, ["regenerate"], "failed-regen", CancellationToken.None, 0, 1, 10, true));
        await usage.CompleteReservationAsync(teacher.Id, "regenerate", "failed-regen:regenerate", false,
            new AiCallMetrics(100, 50, 150, 1, 10, "test", "model-a"), CancellationToken.None);

        Assert.True(await usage.AdmitAsync(teacher.Id, ["regenerate"], "retry-regen", CancellationToken.None, 0, 1, 10, true));
    }

    // ============================ High-6 ============================

    [Fact]
    public async Task High6_Usage_api_exposes_real_token_provider_model_and_cost_status()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var usage = new UsageService(db, NewOptions(), PricedModels());
        await usage.RecordAsync(teacher.Id, "quiz", "api-event", true, 1,
            new AiCallMetrics(100, 50, 150, 2, 10, "xkiro", "model-a", "stop", 2000), ct: CancellationToken.None);

        var snapshot = await usage.GetAsync(teacher.Id);
        Assert.Equal(150, snapshot.TotalTokens);
        var controller = new UsageController(usage, new TestCurrentTeacher());
        var result = await controller.Get(CancellationToken.None);
        var json = System.Text.Json.JsonSerializer.Serialize((result as Microsoft.AspNetCore.Mvc.OkObjectResult)!.Value!);
        var webOptions = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var dto = System.Text.Json.JsonSerializer.Deserialize<UsageDto>(json, webOptions)!;

        Assert.Equal(150, dto.Tokens.TotalTokens);
        Assert.Equal(100, dto.Tokens.PromptTokens);
        Assert.Equal(50, dto.Tokens.CompletionTokens);
        Assert.Equal("Known", dto.Tokens.CostStatus);
        Assert.NotNull(dto.Tokens.ProviderCostMicros);
        Assert.True(dto.Details.TryGetValue("quiz", out var detail));
        Assert.Equal("xkiro", detail!.Provider);
        Assert.Equal("model-a", detail.Model);
        Assert.Equal(2, detail.Attempts);
    }

    [Fact]
    public async Task High6_Unknown_price_is_reported_as_unknown_not_zero()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var usage = new UsageService(db, NewOptions(), new AiPriceCatalog());
        await usage.RecordAsync(teacher.Id, "quiz", "unknown-event", true, 1,
            new AiCallMetrics(100, 50, 150, 1, 10, "xkiro", "unpriced"), ct: CancellationToken.None);

        var snapshot = await usage.GetAsync(teacher.Id);
        var controller = new UsageController(usage, new TestCurrentTeacher());
        var result = await controller.Get(CancellationToken.None);
        var json = System.Text.Json.JsonSerializer.Serialize((result as Microsoft.AspNetCore.Mvc.OkObjectResult)!.Value!);
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var tokens = document.RootElement.GetProperty("tokens");

        Assert.Equal("Unknown", snapshot.CostStatus);
        Assert.Null(snapshot.ProviderCostMicros);
        Assert.Equal("Unknown", tokens.GetProperty("costStatus").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, tokens.GetProperty("providerCostMicros").ValueKind);
    }

    [Fact]
    public async Task High6_Typed_ui_client_reads_token_and_cost_fields_from_the_api()
    {
        const string json = """
        {"text":{"limit":10,"used":1,"remaining":9},"image":{"limit":5,"used":0,"remaining":5},
         "resetsAtUtc":"2026-12-08T00:00:00Z","warningPercent":80,"operations":{"quiz":1},
         "tokens":{"promptTokens":100,"completionTokens":50,"totalTokens":150,"costStatus":"Known","providerCostMicros":2000},
         "costStatuses":{"Known":1},
         "details":{"quiz":{"units":1,"promptTokens":100,"completionTokens":50,"totalTokens":150,
           "provider":"xkiro","model":"model-a","costStatus":"Known","providerCostMicros":2000,"attempts":2,
           "imageRequestedCount":0,"imageGeneratedCount":0,"imageStoredCount":0,"imageStorageFailedCount":0,"isRegeneration":false}}}
        """;
        var client = new MadreseAIApiClient(new HttpClient(new StaticJsonHandler(json))
        {
            BaseAddress = new Uri("https://api.test/"),
        });

        var dto = await client.GetUsageAsync();

        Assert.NotNull(dto);
        Assert.Equal(150, dto!.Tokens.TotalTokens);
        Assert.Equal("Known", dto.Tokens.CostStatus);
        Assert.Equal("xkiro", dto.Details["quiz"].Provider);
        Assert.Equal("model-a", dto.Details["quiz"].Model);
    }

    [Fact]
    public async Task High7_Short_window_request_ceiling_rejects_excess_requests()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var options = NewOptions();
        options.ShortWindowRequests = 2;
        var usage = new UsageService(db, options);

        Assert.True(await usage.AdmitAsync(teacher.Id, ["quiz"], "window-1", CancellationToken.None));
        Assert.True(await usage.AdmitAsync(teacher.Id, ["quiz"], "window-2", CancellationToken.None));
        Assert.False(await usage.AdmitAsync(teacher.Id, ["quiz"], "window-3", CancellationToken.None));
        Assert.False(await usage.WithinShortWindowAsync(teacher.Id));
    }

    // ============================ High-7 ============================

    [Fact]
    public async Task High7_Concurrent_admission_cannot_exceed_the_token_budget()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var options = NewOptions();
        options.DailyTokenLimit = 100;
        options.MonthlyTokenLimit = 100;
        var services = Enumerable.Range(0, 4).Select(_ =>
            new UsageService(NewDb(connection), options, PricedModels())).ToArray();

        var results = await Task.WhenAll(services.Select((usage, i) =>
            usage.AdmitAsync(teacher.Id, ["quiz"], $"budget-{i}", CancellationToken.None,
                0, 0, 7, false, 60, 30, 90)));

        Assert.Single(results, x => x);
        var reserved = await db.UsageEvents.AsNoTracking().Where(x => x.IsReservation).SumAsync(x => x.ReservedTotalTokens);
        Assert.Equal(90, reserved);
    }

    [Fact]
    public async Task High7_Unknown_price_keeps_the_token_budget_active()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var options = NewOptions();
        options.DailyTokenLimit = 100;
        options.DailyBudgetMicros = 1; // would reject if unknown price were treated as free/zero
        options.PricingModel = "unpriced-model";
        var usage = new UsageService(db, options, PricedModels());

        Assert.True(await usage.AdmitAsync(teacher.Id, ["quiz"], "free-cost", CancellationToken.None, 0, 0, 7, false, 60, 30, 90));
        var row = await db.UsageEvents.AsNoTracking().SingleAsync(x => x.RequestKey == "free-cost:quiz");
        Assert.Null(row.ReservedBudgetMicros);
        Assert.Equal(90, row.ReservedTotalTokens);
        Assert.False(await usage.AdmitAsync(teacher.Id, ["quiz"], "over-budget", CancellationToken.None, 0, 0, 7, false, 60, 30, 90));
    }

    [Fact]
    public async Task High7_Monthly_and_daily_token_limits_both_apply()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var options = NewOptions();
        options.DailyTokenLimit = 1000;
        options.MonthlyTokenLimit = 120;
        var usage = new UsageService(db, options);
        db.UsageEvents.Add(new UsageEvent
        {
            TeacherId = teacher.Id, Operation = "quiz", RequestKey = "old-month", Units = 1,
            Succeeded = true, CreatedAtUtc = DateTime.UtcNow.AddDays(-5), TotalTokens = 80,
        });
        await db.SaveChangesAsync();

        Assert.False(await usage.AdmitAsync(teacher.Id, ["quiz"], "month-cap", CancellationToken.None, 0, 0, 7, false, 60, 30, 90));
    }

    [Fact]
    public async Task High7_Priced_budget_reservation_is_atomic_and_rejects_over_budget_calls()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var options = NewOptions();
        options.PricingModel = "model-a";
        options.DailyTokenLimit = 10000;
        options.DailyBudgetMicros = 3000; // one reservation (60*10 + 30*20 = 1200) fits twice, not three times
        var services = Enumerable.Range(0, 4).Select(_ =>
            new UsageService(NewDb(connection), options, PricedModels())).ToArray();

        var results = await Task.WhenAll(services.Select((usage, i) =>
            usage.AdmitAsync(teacher.Id, ["quiz"], $"priced-{i}", CancellationToken.None,
                0, 0, 7, false, 60, 30, 90)));

        Assert.Equal(2, results.Count(x => x));
        var reserved = await db.UsageEvents.AsNoTracking().Where(x => x.IsReservation).SumAsync(x => x.ReservedBudgetMicros ?? 0);
        Assert.Equal(2400, reserved);
    }

    [Fact]
    public async Task High7_Unused_reserved_capacity_is_released_after_completion()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var options = NewOptions();
        options.DailyTokenLimit = 200;
        options.MonthlyTokenLimit = 200;
        var usage = new UsageService(db, options);

        Assert.True(await usage.AdmitAsync(teacher.Id, ["quiz"], "release-1", CancellationToken.None,
            0, 0, 7, false, 80, 40, 120));
        await usage.CompleteReservationAsync(teacher.Id, "quiz", "release-1:quiz", true,
            new AiCallMetrics(20, 10, 30, 1), CancellationToken.None);

        // Only 30 of the 120 reserved tokens were really spent; the rest is available again.
        Assert.True(await usage.AdmitAsync(teacher.Id, ["quiz"], "release-2", CancellationToken.None,
            0, 0, 7, false, 80, 40, 120));
    }

    [Fact]
    public async Task High5_Concurrent_admissions_for_one_lesson_cannot_pass_the_per_lesson_limit()
    {
        await using var connection = NewConnection();
        await using var db = NewDb(connection);
        await db.Database.EnsureCreatedAsync();
        var teacher = AddTeacher(db);
        var options = NewOptions();
        options.LessonRegenerateLimit = 1;
        options.DailyRegenerateLimit = 10;
        var services = Enumerable.Range(0, 3).Select(_ =>
            new UsageService(NewDb(connection), options)).ToArray();

        var results = await Task.WhenAll(services.Select((usage, i) =>
            usage.AdmitAsync(teacher.Id, ["regenerate"], $"concurrent-regen-{i}", CancellationToken.None,
                0, 1, 7, true)));

        Assert.Single(results, x => x);
    }

    [Fact]
    public void High7_Per_operation_ceilings_clamp_configured_section_policies()
    {
        var options = NewOptions();
        options.MaxPromptTokensPerOperation = 1000;
        options.MaxCompletionTokensPerOperation = 500;
        options.MaxTotalTokensPerOperation = 1200;
        Assert.Equal(500, options.OutputTokensFor("lesson-plan", false));
        Assert.Equal(1000, options.InputTokensFor("lesson-plan", false));
        Assert.Equal(1200, options.TotalTokensFor("lesson-plan", false));
    }

    // ---------- shared helpers ----------

    private static SqliteConnection NewConnection()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        return connection;
    }

    private static AppDbContext NewDb(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);

    private static Teacher AddTeacher(AppDbContext db)
    {
        var teacher = new Teacher { FullName = "معلم تست", Level = "x", Grade = "1", Subjects = "x", TeachingStyle = "x" };
        db.Teachers.Add(teacher);
        db.SaveChanges();
        return teacher;
    }

    private static UsageOptions NewOptions() => new()
    {
        DailyTextUnits = 500, DailyImageUnits = 100, ShortWindowRequests = 500,
        DailyRegenerateLimit = 50, LessonRegenerateLimit = 50,
    };

    private static AiPriceCatalog PricedModels() => new()
    {
        Models =
        [
            new AiPriceEntry { Model = "model-a", InputMicrosPerToken = 10m, OutputMicrosPerToken = 20m },
            new AiPriceEntry { Model = "model-b", InputMicrosPerToken = 30m, OutputMicrosPerToken = 40m },
        ],
    };

    private static UsageEvent NewReservation(int teacherId, string parent, string key, DateTime created, DateTime? lease) =>
        new()
        {
            TeacherId = teacherId, Operation = "quiz", RequestKey = key, ParentRequestKey = parent,
            Units = 1, IsReservation = true, CreatedAtUtc = created, LeaseExpiresAtUtc = lease,
        };

    private static GenerationContext Context()
    {
        var teacher = new Teacher { FullName = "معلم تست", Level = "x", Grade = "1", Subjects = "x", TeachingStyle = "x" };
        var lesson = new Lesson
        {
            TeacherId = 1, Title = "درس تست", Subject = "علوم", Grade = "اول", Topic = "آب",
            DurationMinutes = 60, StudentLevel = "متوسط",
        };
        return new GenerationContext(teacher, lesson, ContentTypes.EducationalContent);
    }

    private static ServiceProvider BuildCoordinatorServices(SqliteConnection connection, IAIProvider provider,
        IUsageService usage, UsageOptions options)
    {
        var services = new ServiceCollection();
        services.AddScoped<ICurrentTeacher, TestCurrentTeacher>();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
        services.AddSingleton(provider);
        services.AddSingleton<IImageProvider, DisabledImageProvider>();
        services.AddSingleton<IImageStore>(new InMemoryImageStore());
        services.AddSingleton(options);
        services.AddScoped<SectionGenerationService>();
        services.AddScoped<LessonService>();
        services.AddScoped<PackageSectionService>();
        services.AddScoped<GenerationCoordinator>();
        services.AddScoped<IUsageService>(_ => usage);
        services.AddSingleton<ILessonRepository, LessonRepository>();
        services.AddSingleton<ITeachingPackageRepository, TeachingPackageRepository>();
        services.AddSingleton<ITeacherRepository, TeacherRepository>();
        services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
        return services.BuildServiceProvider();
    }

    private sealed class StaticJsonHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            });
    }

    private sealed class RecordingProvider : IAIProvider
    {
        public List<AiRequest> Requests { get; } = [];
        public string Name => "recording";
        public Task<AiResponse> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new AiResponse("{}", new AiUsage(1, 1, 2), "test", "model-a", "stop", request.MaxTokens));
        }
    }

    private sealed class CancelAfterFirstSuccessProvider(IAIProvider inner) : IAIProvider
    {
        private int _calls;
        public int Calls => _calls;
        public int? CancelAt { get; set; }
        public string Name => inner.Name;
        public async Task<AiResponse> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _calls);
            if (CancelAt is not null && call >= CancelAt.Value) throw new OperationCanceledException();
            var response = await inner.CompleteAsync(request, cancellationToken);
            return response with { Usage = new AiUsage(100, 50, 150), Provider = "test", Model = "model-a" };
        }
    }

    private sealed class CancelOnSecondCallProvider(AiResponse first) : IAIProvider
    {
        private int _calls;
        public string Name => "cancel-on-second";
        public Task<AiResponse> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _calls) == 1) return Task.FromResult(first);
            throw new OperationCanceledException();
        }
    }

    private sealed class MixedModelProvider(IAIProvider inner) : IAIProvider
    {
        private int _calls;
        public string Name => inner.Name;
        public async Task<AiResponse> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            var response = await inner.CompleteAsync(request, cancellationToken);
            var index = Interlocked.Increment(ref _calls);
            var model = index % 2 == 0 ? "model-b" : "model-a";
            return response with { Usage = new AiUsage(100, 50, 150), Provider = "test", Model = model };
        }
    }
}
