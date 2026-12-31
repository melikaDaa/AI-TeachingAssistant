using AI.TeachingAssistant.Application.Common;
using AI.TeachingAssistant.Domain.Entities;
using AI.TeachingAssistant.Infrastructure.Ai;
using AI.TeachingAssistant.Infrastructure.Persistence;
using AI.TeachingAssistant.Infrastructure.Security;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Xunit;

namespace AI.TeachingAssistant.Tests;

public sealed class PhoneOtpServiceTests
{
    [Fact]
    public async Task Wrong_codes_lock_after_five_attempts_and_correct_code_cannot_be_reused()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Auth:OtpHashSecret"] = "long-test-secret",
            ["Auth:RateLimitPepper"] = "rate-test-secret",
        }).Build();
        var sms = new FakeOtpSender();
        var service = new PhoneOtpService(db, sms, config, Options.Create(new KavenegarOptions
        {
            ApiKey = "fake", OtpTemplate = "approved-test-template"
        }), Options.Create(new SmsIrOptions()), Options.Create(new MelipayamakOptions()));

        await service.RequestAsync("09123456789", "127.0.0.1", default);
        var hash = db.PhoneVerificationChallenges.Single().CodeHash;
        Assert.DoesNotContain(sms.Code, hash, StringComparison.Ordinal);
        for (var i = 0; i < 5; i++)
            await Assert.ThrowsAsync<OtpRequestException>(() => service.VerifyAsync("09123456789", "000000", "127.0.0.1", default));
        await Assert.ThrowsAsync<OtpRequestException>(() => service.VerifyAsync("09123456789", sms.Code, "127.0.0.1", default));
        Assert.Empty(db.Teachers);
    }

    [Fact]
    public async Task Correct_code_creates_account_once_then_is_consumed()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Auth:OtpHashSecret"] = "long-test-secret",
            ["Auth:RateLimitPepper"] = "rate-test-secret",
        }).Build();
        var sms = new FakeOtpSender();
        var service = new PhoneOtpService(db, sms, config, Options.Create(new KavenegarOptions
        {
            ApiKey = "fake", OtpTemplate = "approved-test-template"
        }), Options.Create(new SmsIrOptions()), Options.Create(new MelipayamakOptions()));
        await service.RequestAsync("09123456789", "127.0.0.1", default);
        var teacher = await service.VerifyAsync("09123456789", sms.Code, "127.0.0.1", default);
        Assert.Equal("+989123456789", teacher.PhoneNumber);
        await Assert.ThrowsAsync<OtpRequestException>(() => service.VerifyAsync("09123456789", sms.Code, "127.0.0.1", default));
        Assert.Single(db.Teachers);
    }

    [Fact]
    public async Task Failed_sms_delivery_does_not_allow_verification_or_account_creation()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Auth:OtpHashSecret"] = "long-test-secret",
            ["Auth:RateLimitPepper"] = "rate-test-secret",
        }).Build();
        var sender = new FailingOtpSender();
        var service = new PhoneOtpService(db, sender, config, Options.Create(new KavenegarOptions
        {
            ApiKey = "fake", OtpTemplate = "approved-test-template"
        }), Options.Create(new SmsIrOptions()), Options.Create(new MelipayamakOptions()));
        await Assert.ThrowsAsync<OtpRequestException>(() => service.RequestAsync("09123456789", "127.0.0.1", default));
        Assert.Empty(db.Teachers);
        Assert.NotNull(db.PhoneVerificationChallenges.Single().ConsumedAt);
    }

    [Fact]
    public async Task Resend_after_cooldown_supersedes_previous_challenge_and_invalidates_old_code()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Auth:OtpHashSecret"] = "long-test-secret",
            ["Auth:RateLimitPepper"] = "rate-test-secret",
        }).Build();
        var sms = new FakeOtpSender();
        var service = new PhoneOtpService(db, sms, config, Options.Create(new KavenegarOptions
        {
            ApiKey = "fake", OtpTemplate = "approved-test-template"
        }), Options.Create(new SmsIrOptions()), Options.Create(new MelipayamakOptions()));

        await service.RequestAsync("09123456789", "127.0.0.1", default);
        var firstCode = sms.Code;
        var first = db.PhoneVerificationChallenges.Single();
        first.CreatedAt = DateTime.UtcNow.AddSeconds(-61);
        await db.SaveChangesAsync();

        // Regression: the second request used to violate the one-unconsumed-challenge
        // unique index and surface as an unhandled HTTP 500.
        await service.RequestAsync("09123456789", "127.0.0.1", default);

        Assert.Equal(2, db.PhoneVerificationChallenges.Count());
        Assert.NotNull(first.ConsumedAt);
        await Assert.ThrowsAsync<OtpRequestException>(() => service.VerifyAsync("09123456789", firstCode, "127.0.0.1", default));
        var teacher = await service.VerifyAsync("09123456789", sms.Code, "127.0.0.1", default);
        Assert.Equal("+989123456789", teacher.PhoneNumber);
        Assert.Single(db.Teachers);
    }

    [Fact]
    public async Task Expired_unverified_challenge_does_not_block_future_requests()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Auth:OtpHashSecret"] = "long-test-secret",
            ["Auth:RateLimitPepper"] = "rate-test-secret",
        }).Build();
        var sms = new FakeOtpSender();
        var service = new PhoneOtpService(db, sms, config, Options.Create(new KavenegarOptions
        {
            ApiKey = "fake", OtpTemplate = "approved-test-template"
        }), Options.Create(new SmsIrOptions()), Options.Create(new MelipayamakOptions()));

        await service.RequestAsync("09123456789", "127.0.0.1", default);
        var expiredCode = sms.Code;
        var stale = db.PhoneVerificationChallenges.Single();
        stale.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        stale.CreatedAt = DateTime.UtcNow.AddSeconds(-61);
        await db.SaveChangesAsync();

        var expired = await Assert.ThrowsAsync<OtpRequestException>(() => service.VerifyAsync("09123456789", expiredCode, "127.0.0.1", default));
        Assert.Equal(400, expired.StatusCode);

        // Previously this request hit the unique index forever (permanent 500 for the phone).
        await service.RequestAsync("09123456789", "127.0.0.1", default);
        var teacher = await service.VerifyAsync("09123456789", sms.Code, "127.0.0.1", default);
        Assert.Single(db.Teachers);
        Assert.Equal("+989123456789", teacher.PhoneNumber);
    }

    [Fact]
    public async Task Sms_ir_sender_without_configuration_fails_with_persian_503_before_any_sms()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Auth:OtpHashSecret"] = "long-test-secret",
            ["Auth:RateLimitPepper"] = "rate-test-secret",
        }).Build();
        using var http = new HttpClient(new NoCallHandler()) { BaseAddress = new Uri("https://api.sms.ir/v1/") };
        var sender = new SmsIrOtpSender(http, Options.Create(new SmsIrOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SmsIrOtpSender>.Instance);
        var service = new PhoneOtpService(db, sender, config,
            Options.Create(new KavenegarOptions { ApiKey = "fake", OtpTemplate = "approved-test-template" }),
            Options.Create(new SmsIrOptions()), Options.Create(new MelipayamakOptions()));

        var error = await Assert.ThrowsAsync<OtpRequestException>(() => service.RequestAsync("09123456789", "127.0.0.1", default));

        Assert.Equal(503, error.StatusCode);
        Assert.Contains("SMS.ir", error.Message, StringComparison.Ordinal);
        Assert.Empty(db.PhoneVerificationChallenges);
    }

    [Fact]
    public async Task Invalid_phone_is_400_and_resend_within_cooldown_is_429_with_persian_messages()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Auth:OtpHashSecret"] = "long-test-secret",
            ["Auth:RateLimitPepper"] = "rate-test-secret",
        }).Build();
        var sms = new FakeOtpSender();
        var service = new PhoneOtpService(db, sms, config,
            Options.Create(new KavenegarOptions { ApiKey = "fake", OtpTemplate = "approved-test-template" }),
            Options.Create(new SmsIrOptions()), Options.Create(new MelipayamakOptions()));

        var invalid = await Assert.ThrowsAsync<OtpRequestException>(() => service.RequestAsync("12345", "127.0.0.1", default));
        Assert.Equal(400, invalid.StatusCode);
        Assert.Contains("معتبر", invalid.Message, StringComparison.Ordinal);

        await service.RequestAsync("09123456789", "127.0.0.1", default);
        var cooldown = await Assert.ThrowsAsync<OtpRequestException>(() => service.RequestAsync("09123456789", "127.0.0.1", default));
        Assert.Equal(429, cooldown.StatusCode);
        Assert.Contains("صبر", cooldown.Message, StringComparison.Ordinal);
    }

    private sealed class NoCallHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No HTTP call must happen for configuration failures.");
    }

    private sealed class FakeOtpSender : IPhoneOtpSender
    {
        public string Code { get; private set; } = "";
        public Task SendAsync(string phoneNumber, string code, CancellationToken cancellationToken = default)
        {
            Code = code;
            return Task.CompletedTask;
        }
    }

    private sealed class FailingOtpSender : IPhoneOtpSender
    {
        public Task SendAsync(string phoneNumber, string code, CancellationToken cancellationToken = default) =>
            throw new KavenegarDeliveryException("fake failure", false);
    }
}
