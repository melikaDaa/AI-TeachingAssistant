using AI.TeachingAssistant.Api.Controllers;
using AI.TeachingAssistant.Application.Common;
using AI.TeachingAssistant.Application.Interfaces;
using AI.TeachingAssistant.Application.Services;
using AI.TeachingAssistant.Domain.Entities;
using AI.TeachingAssistant.Infrastructure.Ai;
using AI.TeachingAssistant.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AI.TeachingAssistant.Tests;

public sealed class LessonGenerationEnqueueFailureTests
{
    [Fact]
    public async Task Completed_regenerate_is_admitted_under_regenerate_operation_and_units()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var teacher = new Teacher { FullName = "تست", Level = "متوسط", Grade = "هفتم", Subjects = "علوم", TeachingStyle = "تعامل" };
        db.Teachers.Add(teacher);
        await db.SaveChangesAsync();
        var lesson = new Lesson { TeacherId = teacher.Id, Title = "درس", Subject = "علوم", Grade = "هفتم", Topic = "سلول", DurationMinutes = 45,
            StudentLevel = "متوسط", RequestedSections = "1", PackageStatus = PackageStatus.Ready,
            Package = new TeachingPackage { CompletedSections = ["1"], LessonPlan = new LessonPlan { PayloadJson = "{}" } } };
        db.Lessons.Add(lesson);
        await db.SaveChangesAsync();

        var usage = new AI.TeachingAssistant.Application.Services.UsageService(db,
            new UsageOptions { DailyTextUnits = 20, TextSectionUnits = 2, RegenerateUnits = 7, DailyImageUnits = 5 });
        var repository = new AI.TeachingAssistant.Infrastructure.Repositories.LessonRepository(db);
        var lessonService = new LessonService(repository, new AI.TeachingAssistant.Infrastructure.Repositories.TeacherRepository(db), new TestTeacherContext(teacher.Id));
        var queue = new RecordingQueue();
        var controller = new LessonsController(lessonService, null!, queue, repository, usage, new ImageGenerationOptions());
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        var response = await controller.GenerateSection(lesson.Id, "lesson-plan", CancellationToken.None);

        Assert.IsType<AcceptedResult>(response);
        var reservation = await db.UsageEvents.SingleAsync(x => x.ParentRequestKey == queue.RequestKey);
        Assert.Equal("regenerate", reservation.Operation);
        Assert.Equal(7, reservation.Units);
    }

    [Fact]
    public async Task Full_package_rerun_admits_one_aggregate_regeneration_reservation()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var teacher = new Teacher { FullName = "تست", Level = "متوسط", Grade = "هفتم", Subjects = "علوم", TeachingStyle = "تعامل" };
        db.Teachers.Add(teacher); await db.SaveChangesAsync();
        var lesson = new Lesson { TeacherId = teacher.Id, Title = "درس", Subject = "علوم", Grade = "هفتم", Topic = "سلول", DurationMinutes = 45,
            StudentLevel = "متوسط", RequestedSections = "1,4", PackageStatus = PackageStatus.Ready,
            Package = new TeachingPackage { CompletedSections = ["1", "4"], LessonPlan = new LessonPlan { PayloadJson = "{}" },
                Quiz = new Quiz { PayloadJson = "{}" } } };
        db.Lessons.Add(lesson); await db.SaveChangesAsync();
        var usage = new AI.TeachingAssistant.Application.Services.UsageService(db,
            new UsageOptions { DailyTextUnits = 30, TextSectionUnits = 2, RegenerateUnits = 7, DailyImageUnits = 5 });
        var repository = new AI.TeachingAssistant.Infrastructure.Repositories.LessonRepository(db);
        var lessonService = new LessonService(repository, new AI.TeachingAssistant.Infrastructure.Repositories.TeacherRepository(db), new TestTeacherContext(teacher.Id));
        var controller = new LessonsController(lessonService, null!, new RecordingQueue(), repository, usage, new ImageGenerationOptions());
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        Assert.IsType<AcceptedResult>(await controller.Generate(lesson.Id, CancellationToken.None));
        var reserved = await db.UsageEvents.Where(x => x.IsReservation && x.ParentRequestKey != null).ToListAsync();
        Assert.Single(reserved);
        Assert.All(reserved, x => Assert.Equal("regenerate", x.Operation));
        Assert.Single(reserved);
        Assert.Equal(14, reserved[0].Units);
    }

    [Fact]
    public async Task Full_package_mixed_rerun_admits_regenerate_and_missing_section_separately()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var teacher = new Teacher { FullName = "تست", Level = "متوسط", Grade = "هفتم", Subjects = "علوم", TeachingStyle = "تعامل" };
        db.Teachers.Add(teacher); await db.SaveChangesAsync();
        var lesson = new Lesson { TeacherId = teacher.Id, Title = "درس", Subject = "علوم", Grade = "هفتم", Topic = "سلول", DurationMinutes = 45,
            StudentLevel = "متوسط", RequestedSections = "1,4", PackageStatus = PackageStatus.Ready,
            Package = new TeachingPackage { CompletedSections = ["1"], LessonPlan = new LessonPlan { PayloadJson = "{}" } } };
        db.Lessons.Add(lesson); await db.SaveChangesAsync();
        var usage = new AI.TeachingAssistant.Application.Services.UsageService(db,
            new UsageOptions { DailyTextUnits = 30, TextSectionUnits = 2, RegenerateUnits = 7, DailyImageUnits = 5 });
        var repository = new AI.TeachingAssistant.Infrastructure.Repositories.LessonRepository(db);
        var lessonService = new LessonService(repository, new AI.TeachingAssistant.Infrastructure.Repositories.TeacherRepository(db), new TestTeacherContext(teacher.Id));
        var controller = new LessonsController(lessonService, null!, new RecordingQueue(), repository, usage, new ImageGenerationOptions());
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        Assert.IsType<AcceptedResult>(await controller.Generate(lesson.Id, CancellationToken.None));
        var reservations = await db.UsageEvents.Where(x => x.IsReservation && x.ParentRequestKey != null).OrderBy(x => x.Operation).ToListAsync();
        Assert.Equal(2, reservations.Count);
        Assert.Contains(reservations, x => x.Operation == "regenerate" && x.Units == 7);
        Assert.Contains(reservations, x => x.Operation == "quiz" && x.Units == 2);
    }

    [Fact]
    public async Task Failed_single_section_enqueue_releases_reservation_and_restores_lesson_status()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var teacher = new Teacher { FullName = "تست", Level = "متوسط", Grade = "هفتم", Subjects = "علوم", TeachingStyle = "تعامل" };
        db.Teachers.Add(teacher);
        await db.SaveChangesAsync();
        var lesson = new Lesson { TeacherId = teacher.Id, Title = "درس", Subject = "علوم", Grade = "هفتم", Topic = "سلول", DurationMinutes = 45,
            StudentLevel = "متوسط", RequestedSections = "1", PackageStatus = PackageStatus.Ready,
            Package = new TeachingPackage { CompletedSections = ["1"], LessonPlan = new LessonPlan { PayloadJson = "{}" } } };
        db.Lessons.Add(lesson);
        await db.SaveChangesAsync();

        var usageOptions = new UsageOptions { Enabled = true, DailyTextUnits = 20, DailyImageUnits = 5, ShortWindowRequests = 20 };
        var usage = new AI.TeachingAssistant.Application.Services.UsageService(db, usageOptions);
        var repository = new AI.TeachingAssistant.Infrastructure.Repositories.LessonRepository(db);
        var lessonService = new LessonService(repository, new AI.TeachingAssistant.Infrastructure.Repositories.TeacherRepository(db), new TestTeacherContext(teacher.Id));
        var controller = new LessonsController(lessonService, null!, new ThrowingQueue(), repository, usage, new ImageGenerationOptions());
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.GenerateSection(lesson.Id, "lesson-plan", CancellationToken.None));

        var restored = await db.Lessons.SingleAsync(x => x.Id == lesson.Id);
        Assert.Equal(PackageStatus.Ready, restored.PackageStatus);
        Assert.Equal("در ثبت درخواست تولید مشکلی پیش آمد. لطفاً دوباره تلاش کنید.", restored.LastError);
        Assert.Empty(await db.UsageEvents.Where(x => x.IsReservation).ToListAsync());
        Assert.Empty(await db.GenerationJobs.ToListAsync());
    }

    private sealed class ThrowingQueue : IGenerationJobQueue
    {
        public Task<string> EnqueueAsync(int lessonId, int teacherId, int sectionType, string requestKey, CancellationToken ct = default)
            => throw new InvalidOperationException("queue unavailable");
    }

    private sealed class RecordingQueue : IGenerationJobQueue
    {
        public string? RequestKey { get; private set; }
        public Task<string> EnqueueAsync(int lessonId, int teacherId, int sectionType, string requestKey, CancellationToken ct = default)
        {
            RequestKey = requestKey;
            return Task.FromResult(requestKey);
        }
    }

    private sealed class TestTeacherContext(int teacherId) : ICurrentTeacher
    {
        public int TeacherId => teacherId;
    }
}
