using AI.TeachingAssistant.Application.Common;
using AI.TeachingAssistant.Application.Services;
using AI.TeachingAssistant.Infrastructure;
using AI.TeachingAssistant.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AI.TeachingAssistant.Tests;

public sealed class UsageServiceTests
{
    [Fact]
    public async Task Concurrent_reservations_cannot_exceed_sqlite_quota()
    {
        var file = Path.Combine(Path.GetTempPath(), $"usage-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={file};Default Timeout=2").Options;
            await using (var db = new AppDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
                db.Teachers.Add(new AI.TeachingAssistant.Domain.Entities.Teacher { FullName = "A", Level = "x", Grade = "1", Subjects = "x", TeachingStyle = "x" });
                await db.SaveChangesAsync();
            }
            int teacherId;
            await using (var db = new AppDbContext(options)) teacherId = await db.Teachers.Select(x => x.Id).SingleAsync();
            var optionsUsage = new UsageOptions { DailyTextUnits = 3, DailyImageUnits = 2, ShortWindowRequests = 100 };
            var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(async i =>
            {
                await using var db = new AppDbContext(options);
                return await new UsageService(db, optionsUsage).AdmitAsync(teacherId, ["lesson-plan"], $"concurrent-{i}");
            }));
            Assert.Equal(3, results.Count(x => x));
        }
        finally
        {
            for (var attempt = 0; attempt < 5 && File.Exists(file); attempt++)
            {
                try { File.Delete(file); } catch (IOException) { await Task.Delay(50); }
            }
        }
    }

    [Fact]
    public async Task Quota_is_separate_per_teacher_and_reservation_is_confirmed_only_on_success()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var a = new AI.TeachingAssistant.Domain.Entities.Teacher { FullName = "A", Level = "x", Grade = "1", Subjects = "x", TeachingStyle = "x" };
        var b = new AI.TeachingAssistant.Domain.Entities.Teacher { FullName = "B", Level = "x", Grade = "1", Subjects = "x", TeachingStyle = "x" };
        db.Teachers.AddRange(a, b); await db.SaveChangesAsync();
        var service = new UsageService(db, new UsageOptions { DailyTextUnits = 3, DailyImageUnits = 2 });

        Assert.True(await service.ReserveAsync(a.Id, ["lesson-plan"], "key1"));
        await service.CompleteReservationAsync(a.Id, "lesson-plan", "key1:lesson-plan", true);
        Assert.Equal(1, (await service.GetAsync(a.Id)).TextUsed);
        Assert.Equal(0, (await service.GetAsync(b.Id)).TextUsed);

        Assert.True(await service.ReserveAsync(a.Id, ["content"], "key2"));
        await service.CompleteReservationAsync(a.Id, "content", "key2:content", false);
        Assert.Equal(1, (await service.GetAsync(a.Id)).TextUsed);
    }

    [Fact]
    public async Task Reconciliation_releases_only_expired_orphan_reservations_and_is_idempotent()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
        var optionsDb = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(optionsDb); await db.Database.EnsureCreatedAsync();
        var teacher = new AI.TeachingAssistant.Domain.Entities.Teacher { FullName = "A", Level = "x", Grade = "1", Subjects = "x", TeachingStyle = "x" };
        db.Teachers.Add(teacher); await db.SaveChangesAsync();
        db.UsageEvents.AddRange(
            new AI.TeachingAssistant.Domain.Entities.UsageEvent { TeacherId = teacher.Id, Operation = "lesson-plan", RequestKey = "live:lesson-plan", ParentRequestKey = "live", IsReservation = true, LeaseExpiresAtUtc = DateTime.UtcNow.AddMinutes(-2), CreatedAtUtc = DateTime.UtcNow.AddMinutes(-3) },
            new AI.TeachingAssistant.Domain.Entities.UsageEvent { TeacherId = teacher.Id, Operation = "content", RequestKey = "orphan:content", ParentRequestKey = "orphan", IsReservation = true, LeaseExpiresAtUtc = DateTime.UtcNow.AddMinutes(-2), CreatedAtUtc = DateTime.UtcNow.AddMinutes(-3) });
        await db.SaveChangesAsync();
        var service = new UsageService(db, new UsageOptions { ReservationLeaseMinutes = 30 });
        await service.ReconcileOrphanedReservationsAsync(new HashSet<string> { "live" });
        await service.ReconcileOrphanedReservationsAsync(new HashSet<string> { "live" });
        Assert.True(await db.UsageEvents.AnyAsync(x => x.ParentRequestKey == "live" && x.IsReservation));
        Assert.False(await db.UsageEvents.AnyAsync(x => x.ParentRequestKey == "orphan" && x.IsReservation));
    }

    [Fact]
    public async Task Image_reservations_are_independent_and_idempotent()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
        var optionsDb = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(optionsDb); await db.Database.EnsureCreatedAsync();
        var teacher = new AI.TeachingAssistant.Domain.Entities.Teacher { FullName = "A", Level = "x", Grade = "1", Subjects = "x", TeachingStyle = "x" };
        db.Teachers.Add(teacher); await db.SaveChangesAsync();
        var usage = new UsageService(db, new UsageOptions { DailyTextUnits = 10, DailyImageUnits = 3, ShortWindowRequests = 10 });

        Assert.True(await usage.AdmitAsync(teacher.Id, ["image-prompt", "image"], "images-job", imageReservations: 3));
        var first = UsageReservationKeys.Image("images-job", 0);
        var second = UsageReservationKeys.Image("images-job", 1);
        var third = UsageReservationKeys.Image("images-job", 2);
        await usage.CompleteReservationAsync(teacher.Id, "image", first, true);
        await usage.CompleteReservationAsync(teacher.Id, "image", first, true);
        await usage.CompleteReservationAsync(teacher.Id, "image", second, false);
        Assert.Equal(1, (await usage.GetAsync(teacher.Id)).ImageUsed);
        Assert.True(await db.UsageEvents.AnyAsync(x => x.RequestKey == third && x.IsReservation));
        await usage.ReleaseReservationsAsync("images-job");
        await usage.ReleaseReservationsAsync("images-job");
        Assert.Equal(1, (await usage.GetAsync(teacher.Id)).ImageUsed);
        Assert.False(await db.UsageEvents.AnyAsync(x => x.ParentRequestKey == "images-job" && x.IsReservation));
    }

    [Fact]
    public async Task Completed_regeneration_uses_configured_regenerate_units_not_text_units()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(dbOptions); await db.Database.EnsureCreatedAsync();
        var teacher = new AI.TeachingAssistant.Domain.Entities.Teacher { FullName = "A", Level = "x", Grade = "1", Subjects = "x", TeachingStyle = "x" };
        db.Teachers.Add(teacher); await db.SaveChangesAsync();
        var usage = new UsageService(db, new UsageOptions { DailyTextUnits = 20, TextSectionUnits = 2, RegenerateUnits = 5 });

        Assert.True(await usage.AdmitAsync(teacher.Id, ["regenerate"], "regen-job"));
        var reservation = await db.UsageEvents.SingleAsync(x => x.ParentRequestKey == "regen-job");
        Assert.Equal("regenerate", reservation.Operation);
        Assert.Equal(5, reservation.Units);
        await usage.CompleteReservationAsync(teacher.Id, "regenerate", "regen-job:regenerate", true);
        Assert.Equal(5, (await usage.GetAsync(teacher.Id)).TextUsed);

        Assert.True(await usage.AdmitAsync(teacher.Id, ["quiz"], "normal-job"));
        var normal = await db.UsageEvents.SingleAsync(x => x.ParentRequestKey == "normal-job");
        Assert.Equal(2, normal.Units);
    }

    [Fact]
    public async Task Full_package_regenerations_share_one_idempotent_reservation()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(dbOptions); await db.Database.EnsureCreatedAsync();
        var teacher = new AI.TeachingAssistant.Domain.Entities.Teacher { FullName = "A", Level = "x", Grade = "1", Subjects = "x", TeachingStyle = "x" };
        db.Teachers.Add(teacher); await db.SaveChangesAsync();
        var usage = new UsageService(db, new UsageOptions { DailyTextUnits = 20, RegenerateUnits = 5 });

        Assert.True(await usage.AdmitAsync(teacher.Id, ["regenerate"], "full-regen", regenerateCount: 2));
        Assert.True(await usage.AdmitAsync(teacher.Id, ["regenerate"], "full-regen", regenerateCount: 2));
        var reservation = await db.UsageEvents.SingleAsync(x => x.ParentRequestKey == "full-regen");
        Assert.Equal("full-regen:regenerate", reservation.RequestKey);
        Assert.Equal(10, reservation.Units);
        await usage.CompleteReservationAsync(teacher.Id, "regenerate", reservation.RequestKey, true,
            new AiCallMetrics(PromptTokens: 41, CompletionTokens: 19, TotalTokens: 60, Attempts: 3,
                DurationMs: 125, Provider: "provider-a,provider-b", Model: "model-a,model-b"));
        await usage.CompleteReservationAsync(teacher.Id, "regenerate", reservation.RequestKey, false,
            new AiCallMetrics(PromptTokens: 999, Attempts: 99));

        var completed = await db.UsageEvents.SingleAsync(x => x.ParentRequestKey == "full-regen");
        Assert.False(completed.IsReservation);
        Assert.True(completed.Succeeded);
        Assert.Equal(10, completed.Units);
        Assert.Equal(41, completed.PromptTokens);
        Assert.Equal(19, completed.CompletionTokens);
        Assert.Equal(60, completed.TotalTokens);
        Assert.Equal(3, completed.Attempts);
        Assert.Equal(125, completed.DurationMs);
        Assert.Equal("provider-a,provider-b", completed.Provider);
        Assert.Equal("model-a,model-b", completed.Model);
    }

    [Fact]
    public async Task Pruning_request_markers_does_not_delete_completed_accounting_events()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
        var optionsDb = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(optionsDb); await db.Database.EnsureCreatedAsync();
        var teacher = new AI.TeachingAssistant.Domain.Entities.Teacher { FullName = "A", Level = "x", Grade = "1", Subjects = "x", TeachingStyle = "x" };
        db.Teachers.Add(teacher); await db.SaveChangesAsync();
        var usage = new UsageService(db, new UsageOptions { ShortWindowMinutes = 1 });
        db.UsageEvents.Add(new AI.TeachingAssistant.Domain.Entities.UsageEvent
        {
            TeacherId = teacher.Id, Operation = "quiz", RequestKey = "completed:quiz", ParentRequestKey = "completed",
            Units = 1, PromptTokens = 100, IsRateLimitedRequest = true, IsReservation = false,
            Succeeded = true, CreatedAtUtc = DateTime.UtcNow.AddMinutes(-5)
        });
        db.UsageEvents.Add(new AI.TeachingAssistant.Domain.Entities.UsageEvent
        {
            TeacherId = teacher.Id, Operation = "request", RequestKey = "completed:request", ParentRequestKey = "completed",
            IsRateLimitedRequest = true, IsReservation = false, Succeeded = false,
            CreatedAtUtc = DateTime.UtcNow.AddMinutes(-5)
        });
        await db.SaveChangesAsync();

        await usage.PruneOldRequestMarkersAsync();

        Assert.True(await db.UsageEvents.AnyAsync(x => x.RequestKey == "completed:quiz"));
        Assert.False(await db.UsageEvents.AnyAsync(x => x.RequestKey == "completed:request"));
    }

    [Fact]
    public async Task Failed_completed_section_does_not_leak_regenerate_operation_into_text_usage()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
        var optionsDb = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(optionsDb); await db.Database.EnsureCreatedAsync();
        var teacher = new AI.TeachingAssistant.Domain.Entities.Teacher { FullName = "A", Level = "x", Grade = "1", Subjects = "x", TeachingStyle = "x" };
        db.Teachers.Add(teacher); await db.SaveChangesAsync();
        var usage = new UsageService(db, new UsageOptions { DailyTextUnits = 10, TextSectionUnits = 2, RegenerateUnits = 7 });
        Assert.True(await usage.AdmitAsync(teacher.Id, ["regenerate"], "failed-regen"));
        await usage.CompleteReservationAsync(teacher.Id, "regenerate", "failed-regen:regenerate", false,
            new AiCallMetrics(Operation: "quiz"));
        var row = await db.UsageEvents.SingleAsync(x => x.ParentRequestKey == "failed-regen");
        Assert.Equal("regenerate", row.Operation); // failed rows remain explicit and uncharged
        Assert.Equal(0, row.Units);
        Assert.False(row.Succeeded);
        Assert.Equal(0, (await usage.GetAsync(teacher.Id)).TextUsed);
    }

    [Fact]
    public async Task Image_completion_persists_actual_count_and_unknown_provider_cost_separately()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(dbOptions); await db.Database.EnsureCreatedAsync();
        var teacher = new AI.TeachingAssistant.Domain.Entities.Teacher { FullName = "A", Level = "x", Grade = "1", Subjects = "x", TeachingStyle = "x" };
        db.Teachers.Add(teacher); await db.SaveChangesAsync();
        var usage = new UsageService(db, new UsageOptions { DailyTextUnits = 10, DailyImageUnits = 5 });

        Assert.True(await usage.AdmitAsync(teacher.Id, ["image-prompt", "image"], "image-metrics", imageReservations: 2));
        await usage.CompleteReservationAsync(teacher.Id, "image", UsageReservationKeys.Image("image-metrics", 0), true,
            new AiCallMetrics(Attempts: 1, Provider: "xkiro", Model: "image-model"), imageCount: 1,
            costStatus: "Unknown", imageOperation: true);
        await usage.CompleteReservationAsync(teacher.Id, "image", UsageReservationKeys.Image("image-metrics", 1), false,
            new AiCallMetrics(Attempts: 1, Provider: "xkiro", Model: "image-model"), imageOperation: true);

        var rows = await db.UsageEvents.Where(x => x.Operation == "image").OrderBy(x => x.RequestKey).ToListAsync();
        var success = rows.Single(x => x.RequestKey.EndsWith(":0"));
        var failure = rows.Single(x => x.RequestKey.EndsWith(":1"));
        Assert.Equal(1, success.ImageCount);
        Assert.Equal(0, success.ImageRequestedCount);
        Assert.Equal("xkiro", success.Provider);
        Assert.Equal("image-model", success.Model);
        Assert.Equal("Unknown", success.ImageCostStatus);
        Assert.Null(success.ImageCostMicros);
        Assert.Equal(1, success.Units); // image policy quota, distinct from actual ImageCount
        Assert.Equal(0, failure.ImageCount);
        Assert.Equal("Unknown", failure.ImageCostStatus);
        Assert.False(failure.Succeeded);
        Assert.Equal(1, (await usage.GetAsync(teacher.Id)).ImageUsed);
        Assert.Equal(0, (await usage.GetAsync(teacher.Id)).TextUsed);
    }

    [Fact]
    public async Task Image_outcome_updates_are_idempotent_and_retry_can_fill_storage_result()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options); await db.Database.EnsureCreatedAsync();
        var teacher = new AI.TeachingAssistant.Domain.Entities.Teacher { FullName = "A", Level = "x", Grade = "1", Subjects = "x", TeachingStyle = "x" };
        db.Teachers.Add(teacher); await db.SaveChangesAsync();
        var usage = new UsageService(db, new UsageOptions { DailyTextUnits = 10, DailyImageUnits = 5 });
        Assert.True(await usage.AdmitAsync(teacher.Id, ["image"], "image-outcome"));
        var key = UsageReservationKeys.Image("image-outcome", 0);
        await usage.CompleteReservationAsync(teacher.Id, "image", key, true, imageCount: 1, imageOperation: true,
            imageRequestedCount: 1, imageGeneratedCount: 1, imageStoredCount: 0, imageStorageFailedCount: 1);
        await usage.CompleteReservationAsync(teacher.Id, "image", key, true, imageCount: 1, imageOperation: true,
            imageRequestedCount: 1, imageGeneratedCount: 1, imageStoredCount: 1, imageStorageFailedCount: 0);
        var row = await db.UsageEvents.SingleAsync(x => x.RequestKey == key);
        Assert.Equal(1, row.ImageRequestedCount);
        Assert.Equal(1, row.ImageGeneratedCount);
        Assert.Equal(1, row.ImageStoredCount);
        Assert.Equal(0, row.ImageStorageFailedCount);
        Assert.Equal(1, row.Units);
    }
}
