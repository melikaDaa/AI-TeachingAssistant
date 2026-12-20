using AI.TeachingAssistant.Application.Common;
using AI.TeachingAssistant.Domain.Entities;
using AI.TeachingAssistant.Infrastructure.Persistence;
using AI.TeachingAssistant.Infrastructure.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AI.TeachingAssistant.Tests;

public sealed class PasswordAuthenticationTests
{
    [Fact]
    public async Task Registration_hashes_password_and_login_accepts_case_insensitive_email()
    {
        await using var fixture = await Fixture.CreateAsync();
        var account = await fixture.Service.RegisterAsync(new("Teacher One", "Teacher@example.com", "LongPassword123", "LongPassword123"), default);
        Assert.NotEqual("LongPassword123", account.PasswordHash);
        Assert.StartsWith("AQAAAA", account.PasswordHash);
        Assert.Equal(account.Id, (await fixture.Service.LoginAsync(new("teacher@example.com", "LongPassword123"), default)).Id);
        await Assert.ThrowsAsync<AccountException>(() => fixture.Service.LoginAsync(new("teacher@example.com", "wrong-password"), default));
    }

    [Fact]
    public async Task Duplicate_email_and_invalid_password_are_rejected()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Service.RegisterAsync(new("Teacher One", "teacher@example.com", "LongPassword123", "LongPassword123"), default);
        var duplicate = await Assert.ThrowsAsync<AccountException>(() => fixture.Service.RegisterAsync(new("Teacher Two", "TEACHER@example.com", "LongPassword123", "LongPassword123"), default));
        Assert.Equal(409, duplicate.StatusCode);
        await Assert.ThrowsAsync<AccountException>(() => fixture.Service.RegisterAsync(new("Teacher Two", "teacher2@example.com", "short", "short"), default));
    }

    [Fact]
    public async Task Invalid_email_is_rejected_and_phone_registration_is_not_enabled()
    {
        await using var fixture = await Fixture.CreateAsync();
        var error = await Assert.ThrowsAsync<AccountException>(() => fixture.Service.RegisterAsync(new("Teacher", "not-email", "LongPassword123", "LongPassword123"), default));
        Assert.Equal(400, error.StatusCode);
        var phone = await Assert.ThrowsAsync<AccountException>(() => fixture.Service.RegisterAsync(new("Teacher", "09123456789", "LongPassword123", "LongPassword123"), default));
        Assert.Equal(400, phone.StatusCode);
    }

    [Fact]
    public async Task Registration_preserves_teacher_identity_and_unrelated_lessons()
    {
        await using var fixture = await Fixture.CreateAsync();
        var account = await fixture.Service.RegisterAsync(new("Teacher One", "teacher@example.com", "LongPassword123", "LongPassword123"), default);
        var lesson = new Lesson { TeacherId = account.Id, Title = "Existing", Subject = "Science", Grade = "7", Topic = "Topic", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        fixture.Db.Lessons.Add(lesson);
        await fixture.Db.SaveChangesAsync();
        Assert.Equal(account.Id, (await fixture.Db.Lessons.SingleAsync()).TeacherId);
        Assert.Null(account.PhoneNumber);
    }

    [Fact]
    public async Task Minimum_length_password_is_accepted_and_can_login()
    {
        await using var fixture = await Fixture.CreateAsync();
        const string password = "Abcdefgh12"; // 10 characters with a letter and a digit.
        var account = await fixture.Service.RegisterAsync(new("Teacher Ten", "ten@example.com", password, password), default);
        Assert.Equal(account.Id, (await fixture.Service.LoginAsync(new("ten@example.com", password), default)).Id);
    }

    [Fact]
    public async Task Password_shorter_than_minimum_is_rejected_without_creating_account()
    {
        await using var fixture = await Fixture.CreateAsync();
        const string password = "Abcdefg12"; // 9 characters with a letter and a digit.
        var error = await Assert.ThrowsAsync<AccountException>(() =>
            fixture.Service.RegisterAsync(new("Teacher Short", "short@example.com", password, password), default));
        Assert.Equal(400, error.StatusCode);
        Assert.Equal("گذرواژه باید بین ۱۰ تا ۱۲۸ نویسه باشد.", error.Message);
        Assert.Equal(0, await fixture.Db.Teachers.CountAsync());
    }

    [Fact]
    public async Task Maximum_length_password_is_accepted_and_can_login()
    {
        await using var fixture = await Fixture.CreateAsync();
        var password = new string('a', PasswordPolicy.MaximumLength - 1) + "1";
        var account = await fixture.Service.RegisterAsync(new("Teacher Max", "max@example.com", password, password), default);
        Assert.Equal(account.Id, (await fixture.Service.LoginAsync(new("max@example.com", password), default)).Id);
    }

    [Fact]
    public async Task Password_longer_than_maximum_is_rejected_without_creating_account()
    {
        await using var fixture = await Fixture.CreateAsync();
        var password = new string('a', PasswordPolicy.MaximumLength) + "1";
        var error = await Assert.ThrowsAsync<AccountException>(() =>
            fixture.Service.RegisterAsync(new("Teacher Too Long", "toolong@example.com", password, password), default));
        Assert.Equal(400, error.StatusCode);
        Assert.Equal("گذرواژه باید بین ۱۰ تا ۱۲۸ نویسه باشد.", error.Message);
        Assert.Equal(0, await fixture.Db.Teachers.CountAsync());
    }

    [Theory]
    [InlineData("abcdefghij")] // 10 letters, no digit.
    [InlineData("1234567890")] // 10 digits, no letter.
    public async Task Password_without_both_letter_and_digit_is_rejected(string password)
    {
        await using var fixture = await Fixture.CreateAsync();
        var error = await Assert.ThrowsAsync<AccountException>(() =>
            fixture.Service.RegisterAsync(new("Teacher Composition", "composition@example.com", password, password), default));
        Assert.Equal(400, error.StatusCode);
        Assert.Equal("گذرواژه باید دست‌کم یک حرف و یک عدد داشته باشد.", error.Message);
        Assert.Equal(0, await fixture.Db.Teachers.CountAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Abcdefgh13")]
    public async Task Missing_or_mismatched_confirmation_is_rejected_without_creating_account(string? confirmPassword)
    {
        await using var fixture = await Fixture.CreateAsync();
        var error = await Assert.ThrowsAsync<AccountException>(() =>
            fixture.Service.RegisterAsync(new("Teacher Confirm", "confirm@example.com", "Abcdefgh12", confirmPassword), default));
        Assert.Equal(400, error.StatusCode);
        Assert.Equal("تکرار گذرواژه با گذرواژه یکسان نیست.", error.Message);
        Assert.Equal(0, await fixture.Db.Teachers.CountAsync());
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly AppDbContext _db;
        public AppDbContext Db => _db;
        public PasswordAuthenticationService Service { get; }
        private Fixture(SqliteConnection connection, AppDbContext db)
        {
            _connection = connection; _db = db;
            Service = new PasswordAuthenticationService(db, new PasswordHasher<Teacher>());
        }
        public static async Task<Fixture> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
            var db = new AppDbContext(options); await db.Database.EnsureCreatedAsync();
            return new Fixture(connection, db);
        }
        public async ValueTask DisposeAsync() { await _db.DisposeAsync(); await _connection.DisposeAsync(); }
    }
}
