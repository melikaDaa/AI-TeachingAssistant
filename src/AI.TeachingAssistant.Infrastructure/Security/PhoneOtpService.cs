using System.Security.Cryptography;
using System.Text;
using AI.TeachingAssistant.Application.Common;
using AI.TeachingAssistant.Domain.Entities;
using AI.TeachingAssistant.Infrastructure.Persistence;
using AI.TeachingAssistant.Infrastructure.Ai;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AI.TeachingAssistant.Infrastructure.Security;

public sealed class PhoneOtpService
{
    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ResendCooldown = TimeSpan.FromSeconds(60);
    private const int MaxFailedAttempts = 5;
    private const int MaxPhoneRequestsPerHour = 5;
    private const int MaxIpRequestsPerHour = 20;

    private readonly AppDbContext _db;
    private readonly IPhoneOtpSender _sender;
    private readonly IConfiguration _configuration;
    private readonly KavenegarOptions _kavenegar;
    private readonly SmsIrOptions _smsIr;
    private readonly MelipayamakOptions _melipayamak;
    private readonly ILogger<PhoneOtpService>? _logger;

    public PhoneOtpService(AppDbContext db, IPhoneOtpSender sender, IConfiguration configuration,
        IOptions<KavenegarOptions> kavenegar, IOptions<SmsIrOptions> smsIr, IOptions<MelipayamakOptions> melipayamak,
        ILogger<PhoneOtpService>? logger = null)
    {
        _db = db;
        _sender = sender;
        _configuration = configuration;
        _kavenegar = kavenegar.Value;
        _smsIr = smsIr.Value;
        _melipayamak = melipayamak.Value;
        _logger = logger;
    }

    public async Task RequestAsync(string? rawPhone, string? ip, CancellationToken ct)
    {
        var phone = PhoneNumberNormalizer.NormalizeIranianMobile(rawPhone);
        if (phone is null) throw new OtpRequestException("شماره تلفن همراه معتبر وارد کنید.", 400);
        if (_sender is KavenegarOtpSender && (string.IsNullOrWhiteSpace(_kavenegar.ApiKey) || string.IsNullOrWhiteSpace(_kavenegar.OtpTemplate)))
            throw new OtpRequestException("تنظیمات Kavenegar کامل نیست. کلید API و نام الگوی تأیید را در تنظیمات امن وارد کنید.", 503);
        if (_sender is SmsIrOtpSender && (string.IsNullOrWhiteSpace(_smsIr.ApiKey) || _smsIr.TemplateId <= 0))
            throw new OtpRequestException("تنظیمات SMS.ir کامل نیست. کلید API و شناسه الگوی تأیید را در تنظیمات امن وارد کنید.", 503);
        if (_sender is MelipayamakOtpSender &&
            (string.IsNullOrWhiteSpace(_melipayamak.Username) || string.IsNullOrWhiteSpace(_melipayamak.Password) || _melipayamak.BodyId <= 0 ||
             !Uri.TryCreate(_melipayamak.BaseUrl, UriKind.Absolute, out var melipayamakUri) ||
             !string.Equals(melipayamakUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
            throw new OtpRequestException("تنظیمات ملی پیامک کامل نیست. نام کاربری، API Key، کد الگوی تأییدشده (پترن) و آدرس HTTPS وب‌سرویس را در تنظیمات امن وارد کنید.", 503);

        var now = DateTime.UtcNow;
        var ipHash = Hash(_configuration["Auth:RateLimitPepper"] ?? _configuration["InternalAssertion:Secret"] ?? string.Empty, ip ?? "unknown");
        var phoneHistory = await _db.PhoneVerificationChallenges.Where(x => x.PhoneNumber == phone && x.CreatedAt > now.AddHours(-1)).ToListAsync(ct);
        var ipHistory = await _db.PhoneVerificationChallenges.Where(x => x.RequestIpHash == ipHash && x.CreatedAt > now.AddHours(-1)).CountAsync(ct);
        if (phoneHistory.Count >= MaxPhoneRequestsPerHour || ipHistory >= MaxIpRequestsPerHour ||
            phoneHistory.Any(x => x.CreatedAt > now.Subtract(ResendCooldown)))
            throw new OtpRequestException("برای درخواست کد کمی صبر کنید و دوباره تلاش کنید.", 429);

        var teacherExists = await _db.Teachers.AnyAsync(x => x.PhoneNumber == phone && x.IsActive, ct);
        var isRegistration = !teacherExists;
        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        var secret = _configuration["Auth:OtpHashSecret"];
        if (string.IsNullOrWhiteSpace(secret)) throw new OtpRequestException("تنظیمات احراز هویت کد تأیید کامل نیست؛ کلید Auth:OtpHashSecret را تنظیم کنید.", 503);

        // The partial unique index allows only one unconsumed challenge per phone.
        // Supersede any previous one (resent, expired or abandoned) so a new request
        // never violates the index and never leaves the phone permanently blocked.
        var priorChallenges = await _db.PhoneVerificationChallenges
            .Where(x => x.PhoneNumber == phone && x.ConsumedAt == null)
            .ToListAsync(ct);
        foreach (var prior in priorChallenges)
        {
            prior.ConsumedAt = now;
            prior.UpdatedAt = now;
        }

        var challenge = new PhoneVerificationChallenge
        {
            PhoneNumber = phone,
            CodeHash = Hash(secret, $"{phone}:{code}"),
            ExpiresAt = now.Add(CodeLifetime),
            FailedAttempts = 0,
            RequestIpHash = ipHash,
            IsRegistration = isRegistration,
            CreatedAt = now,
            UpdatedAt = now,
        };
        _db.PhoneVerificationChallenges.Add(challenge);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqliteException { SqliteExtendedErrorCode: 2067 })
        {
            // Concurrent request for the same phone won the race on the partial unique index.
            throw new OtpRequestException("کد قبلی هنوز فعال است؛ کمی بعد درخواست کد تازه کنید.", 429);
        }

        try
        {
            await _sender.SendAsync(phone, code, ct);
        }
        catch (KavenegarDeliveryException ex)
        {
            await MarkChallengeConsumedAsync();
            throw new OtpRequestException(ex.IsTransient
                ? "ارسال پیامک موقتاً در دسترس نیست. کمی بعد کد تازه درخواست کنید."
                : "ارسال پیامک انجام نشد. کلید API و نام الگوی تأییدشده Kavenegar را بررسی کنید.", ex.IsTransient ? 503 : 502);
        }
        catch (SmsIrDeliveryException ex)
        {
            await MarkChallengeConsumedAsync();
            throw new OtpRequestException(ex.IsTransient
                ? "ارسال پیامک موقتاً در دسترس نیست. کمی بعد کد تازه درخواست کنید."
                : "ارسال پیامک انجام نشد. کلید API و شناسه الگوی تأیید SMS.ir را بررسی کنید.", ex.IsTransient ? 503 : 502);
        }
        catch (MelipayamakDeliveryException ex)
        {
            await MarkChallengeConsumedAsync();
            throw new OtpRequestException(ex.IsTransient
                ? "ارسال پیامک موقتاً در دسترس نیست. کمی بعد کد تازه درخواست کنید."
                : "ارسال پیامک انجام نشد. نام کاربری، API Key و کد پترن ملی پیامک را بررسی کنید.", ex.IsTransient ? 503 : 502);
        }
        catch (Exception exception) when (exception is not OtpRequestException && !ct.IsCancellationRequested)
        {
            await MarkChallengeConsumedAsync();
            // Type + message only: no phone number, OTP code or provider payload is ever logged.
            _logger?.LogWarning(exception, "Phone OTP request failed with {ExceptionType}.", exception.GetType().Name);
            throw new OtpRequestException("ارسال پیامک انجام نشد. کمی بعد دوباره تلاش کنید.", 503);
        }

        // A failed cleanup must never replace the intended delivery error with a 500.
        async Task MarkChallengeConsumedAsync()
        {
            try
            {
                challenge.ConsumedAt = DateTime.UtcNow;
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception markFailure) when (markFailure is not OperationCanceledException)
            {
            }
        }
    }

    public async Task<Teacher> VerifyAsync(string? rawPhone, string? rawCode, string? ip, CancellationToken ct)
    {
        var phone = PhoneNumberNormalizer.NormalizeIranianMobile(rawPhone);
        if (phone is null || string.IsNullOrWhiteSpace(rawCode) || rawCode.Length != 6 || rawCode.Any(c => c is < '0' or > '9'))
            throw new OtpRequestException("شماره یا کد تأیید معتبر نیست.", 400);

        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        var now = DateTime.UtcNow;
        var challenge = await _db.PhoneVerificationChallenges
            .Where(x => x.PhoneNumber == phone && x.ConsumedAt == null)
            .OrderByDescending(x => x.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (challenge is null || challenge.ExpiresAt <= now || challenge.FailedAttempts >= MaxFailedAttempts)
            throw new OtpRequestException("کد تأیید منقضی یا نامعتبر است. درخواست کد تازه کنید.", 400);

        var secret = _configuration["Auth:OtpHashSecret"];
        if (string.IsNullOrWhiteSpace(secret)) throw new OtpRequestException("تنظیمات احراز هویت کد تأیید کامل نیست؛ کلید Auth:OtpHashSecret را تنظیم کنید.", 503);
        var expected = Convert.FromHexString(challenge.CodeHash);
        var actual = Convert.FromHexString(Hash(secret, $"{phone}:{rawCode}"));
        if (!CryptographicOperations.FixedTimeEquals(expected, actual))
        {
            challenge.FailedAttempts++;
            challenge.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            throw new OtpRequestException("کد تأیید معتبر نیست.", 400);
        }

        challenge.ConsumedAt = now;
        challenge.UpdatedAt = now;
        Teacher teacher;
        if (challenge.IsRegistration)
        {
            if (await _db.Teachers.AnyAsync(x => x.PhoneNumber == phone && x.IsActive, ct))
                throw new OtpRequestException("این شماره به حساب فعالی متصل است؛ با همان شماره وارد شوید.", 409);
            if (await _db.Teachers.AnyAsync(x => x.PhoneNumber == phone, ct))
                throw new OtpRequestException("این شماره قبلاً ثبت شده ولی حساب آن غیرفعال است؛ برای فعال‌سازی با پشتیبانی تماس بگیرید.", 409);
            teacher = new Teacher
            {
                PhoneNumber = phone,
                FullName = "معلم عزیز",
                Level = "متوسطه اول",
                Grade = "هفتم",
                Subjects = "",
                TeachingStyle = "تعاملی",
                IsActive = true,
                CreatedAt = now,
                UpdatedAt = now,
            };
            _db.Teachers.Add(teacher);
        }
        else
        {
            teacher = await _db.Teachers.FirstOrDefaultAsync(x => x.PhoneNumber == phone && x.IsActive, ct)
                ?? throw new OtpRequestException("حساب فعال یافت نشد.", 401);
        }

        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return teacher;
    }

    private static string Hash(string key, string value) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(value)));

}

public sealed class OtpRequestException(string message, int statusCode) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
