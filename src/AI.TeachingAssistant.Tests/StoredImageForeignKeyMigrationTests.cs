using AI.TeachingAssistant.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace AI.TeachingAssistant.Tests;

public sealed class StoredImageForeignKeyMigrationTests
{
    [Fact]
    public async Task Migrations_allow_lesson_insert_and_stored_image_foreign_keys_target_primary_keys()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;

        await using (var db = new AppDbContext(options))
        {
            await db.Database.MigrateAsync();

            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA foreign_key_list('StoredImages');";
            await using var reader = await command.ExecuteReaderAsync();
            var targets = new List<(string Table, string From, string To)>();
            while (await reader.ReadAsync()) targets.Add((reader.GetString(2), reader.GetString(3), reader.GetString(4)));

            Assert.Contains(targets, fk => fk.Table == "Lessons" && fk.From == "LessonId" && fk.To == "Id");
            Assert.Contains(targets, fk => fk.Table == "TeachingPackages" && fk.From == "TeachingPackageId" && fk.To == "Id");
        }

        // The test uses a disposable in-memory SQLite database only; no Worker or project DB is started.
        await using var verifyDb = new AppDbContext(options);
        await using var verify = connection.CreateCommand();
        verify.CommandText = "PRAGMA foreign_key_check;";
        await using var violations = await verify.ExecuteReaderAsync();
        Assert.False(await violations.ReadAsync());
    }

    [Fact]
    public async Task Repair_migration_preserves_existing_stored_image_rows()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        var migrations = db.GetService<IMigrator>();

        await migrations.MigrateAsync("20261102090000_StoredImageOwnership");
        await using (var seed = connection.CreateCommand())
        {
            seed.CommandText = """
                INSERT INTO Teachers (FullName, Level, Grade, Subjects, TeachingStyle, PhoneNumber, Email, PasswordHash, CreatedAt, UpdatedAt, IsActive)
                VALUES ('teacher', '', '', '', '', NULL, 'migration-test@example.invalid', 'hash', '2026-01-01', '2026-01-01', 1);
                INSERT INTO Lessons (TeacherId, Title, Subject, Grade, Topic, DurationMinutes, StudentLevel, AdditionalInstructions, PackageStatus, LastError, RequestedSections, CreatedAt, UpdatedAt, StudentCount, SessionStyle, AvailableResources)
                VALUES (1, 'title', 'subject', 'grade', 'topic', 60, 'متوسط', NULL, 0, NULL, '1', '2026-01-01', '2026-01-01', NULL, NULL, NULL);
                INSERT INTO TeachingPackages (LessonId, CompletedSections, CreatedAt, UpdatedAt) VALUES (1, '', '2026-01-01', '2026-01-01');
                INSERT INTO StoredImages (FileName, TeacherId, LessonId, TeachingPackageId, Status, CreatedAt, UpdatedAt)
                VALUES ('fixture.webp', 1, 1, 1, 0, '2026-01-01', '2026-01-01');
                """;
            await seed.ExecuteNonQueryAsync();
        }

        await migrations.MigrateAsync("20261114090000_FixStoredImageForeignKeys");
        await using var verify = connection.CreateCommand();
        verify.CommandText = "SELECT FileName, TeacherId, LessonId, TeachingPackageId FROM StoredImages;";
        await using var reader = await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("fixture.webp", reader.GetString(0));
        Assert.Equal(1, reader.GetInt32(1));
        Assert.Equal(1, reader.GetInt32(2));
        Assert.Equal(1, reader.GetInt32(3));
        Assert.False(await reader.ReadAsync());
    }

    [Fact]
    public async Task Image_outcome_migration_adds_zero_default_counts_and_preserves_existing_usage()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261122102851_ImageUsageAccounting");
        await using (var seed = connection.CreateCommand())
        {
            seed.CommandText = """
                INSERT INTO Teachers (FullName, Level, Grade, Subjects, TeachingStyle, PhoneNumber, Email, PasswordHash, CreatedAt, UpdatedAt, IsActive)
                VALUES ('teacher', '', '', '', '', NULL, 'counts-migration@example.invalid', 'hash', '2026-01-01', '2026-01-01', 1);
                INSERT INTO UsageEvents (TeacherId, Operation, RequestKey, Units, PromptTokens, CompletionTokens, ImageCount,
                    ImageCostStatus, Succeeded, IsReservation, IsRateLimitedRequest, TotalTokens, Attempts, DurationMs,
                    RequestedMaxTokens, CostStatus, CreatedAtUtc)
                VALUES (1, 'image', 'old-event', 1, 0, 0, 1, 'Unknown', 1, 0, 0, 0, 0, 0, 0, 'Unknown', '2026-01-01');
                """;
            await seed.ExecuteNonQueryAsync();
        }
        await migrator.MigrateAsync();
        await using var verify = connection.CreateCommand();
        verify.CommandText = "SELECT ImageCount, ImageRequestedCount, ImageGeneratedCount, ImageStoredCount, ImageStorageFailedCount FROM UsageEvents WHERE RequestKey = 'old-event';";
        await using var reader = await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1, reader.GetInt32(0));
        for (var i = 1; i < 5; i++) Assert.Equal(0, reader.GetInt32(i));
    }
}
