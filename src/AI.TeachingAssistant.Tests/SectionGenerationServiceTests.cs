using AI.TeachingAssistant.Application.Ai;
using AI.TeachingAssistant.Application.Common;
using AI.TeachingAssistant.Application.Services;
using AI.TeachingAssistant.Domain.Entities;
using AI.TeachingAssistant.Infrastructure.Ai;
using Xunit;

namespace AI.TeachingAssistant.Tests;

/// <summary>A provider that always fails, to prove errors turn into graceful Persian failures.</summary>
internal sealed class FailingProvider : IAIProvider
{
    public string Name => "failing";
    public Task<AiResponse> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        => throw new AiProviderException("boom");
}

/// <summary>A provider that fails with a safe Persian message (mirrors the real provider mapping).</summary>
internal sealed class PersianFailingProvider : IAIProvider
{
    public string Name => "persian-failing";
    public Task<AiResponse> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        => throw new AiProviderException("احراز هویت سرویس هوش مصنوعی ناموفق بود.");
}

/// <summary>A provider that returns garbage instead of JSON.</summary>
internal sealed class GarbageProvider : IAIProvider
{
    public string Name => "garbage";
    public Task<AiResponse> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(new AiResponse("متاسفانه نمی‌توانم پاسخ JSON بدهم"));
}

/// <summary>A provider that always returns one fixed JSON payload (language-guard tests).</summary>
internal sealed class FixedJsonProvider(string json) : IAIProvider
{
    public string Name => "fixed";
    public Task<AiResponse> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(new AiResponse(json));
}

internal sealed class SequenceJsonProvider(params string[] responses) : IAIProvider
{
    private int _index;
    public string Name => "sequence";
    public int Calls => _index;
    public Task<AiResponse> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var index = Interlocked.Increment(ref _index) - 1;
        return Task.FromResult(new AiResponse(responses[Math.Min(index, responses.Length - 1)]));
    }
}

public class SectionGenerationServiceTests
{
    private static GenerationContext Context() => new(
        new Teacher { FullName = "مریم", Level = "متوسطه اول", Grade = "هفتم", Subjects = "علوم", TeachingStyle = "تعاملی" },
        new Lesson { Title = "سلول چیست؟", Subject = "علوم", Grade = "هفتم", Topic = "سلول", DurationMinutes = 60, StudentLevel = "متوسط" },
        ContentTypes.Quiz);

    [Fact]
    public async Task Provider_Failure_Becomes_Friendly_Persian_Error()
    {
        var service = new SectionGenerationService(new FailingProvider());
        var result = await service.GenerateQuizAsync(Context());
        Assert.False(result.Ok);
        Assert.Equal("در تولید محتوا مشکلی پیش آمد. لطفاً دوباره تلاش کنید.", result.Error);
    }

    [Fact]
    public async Task Safe_Provider_Message_Is_Passed_To_The_Teacher()
    {
        var service = new SectionGenerationService(new PersianFailingProvider());
        var result = await service.GenerateQuizAsync(Context());
        Assert.False(result.Ok);
        Assert.Equal("احراز هویت سرویس هوش مصنوعی ناموفق بود.", result.Error);
    }

    [Fact]
    public async Task Garbage_Response_Becomes_Friendly_Error_After_Retries()
    {
        var provider = new SequenceJsonProvider("garbage", "still garbage");
        var service = new SectionGenerationService(provider);
        var result = await service.GenerateQuizAsync(Context());
        Assert.False(result.Ok);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        Assert.Equal(2, provider.Calls);
    }

    [Fact]
    public async Task Explicit_null_collection_is_retried_and_valid_response_is_accepted()
    {
        var validJson = await RawQuizJson();
        var provider = new SequenceJsonProvider("""{"questions":null}""", validJson);
        var result = await new SectionGenerationService(provider).GenerateQuizAsync(Context());

        Assert.True(result.Ok, result.Error);
        Assert.Equal(2, provider.Calls);
        Assert.Equal(8, result.Value!.Questions.Count);
    }

    [Fact]
    public async Task Explicit_null_element_is_retried_without_null_reference()
    {
        var validJson = await RawQuizJson();
        var provider = new SequenceJsonProvider("""{"questions":[null]}""", validJson);
        var result = await new SectionGenerationService(provider).GenerateQuizAsync(Context());

        Assert.True(result.Ok, result.Error);
        Assert.Equal(2, provider.Calls);
    }

    [Fact]
    public async Task Invalid_response_on_all_attempts_fails_after_exactly_two_calls()
    {
        var provider = new SequenceJsonProvider("""{"questions":null}""", """{"questions":null}""");
        var result = await new SectionGenerationService(provider).GenerateQuizAsync(Context());

        Assert.False(result.Ok);
        Assert.Equal(2, provider.Calls);
        Assert.Contains("ناقص", result.Error);
    }

    [Fact]
    public async Task Provider_transient_failure_is_retried_once()
    {
        var validJson = await RawQuizJson();
        var provider = new TransientThenJsonProvider(validJson);
        var result = await new SectionGenerationService(provider).GenerateQuizAsync(Context());

        Assert.True(result.Ok, result.Error);
        Assert.Equal(2, provider.Calls);
    }

    [Fact]
    public async Task Cancellation_is_propagated_without_retry()
    {
        var provider = new CancelingProvider();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new SectionGenerationService(provider).GenerateQuizAsync(Context()));
        Assert.Equal(1, provider.Calls);
    }

    private static async Task<string> RawQuizJson()
    {
        var context = Context();
        var prompt = AI.TeachingAssistant.Application.Prompts.QuizPromptBuilder.BuildUserPrompt(context);
        return (await new MockAIProvider().CompleteAsync(new AiRequest(AI.TeachingAssistant.Application.Prompts.QuizPromptBuilder.System, prompt))).Content;
    }

    [Fact]
    public async Task Mock_Provider_Produces_Valid_Content_End_To_End()
    {
        var service = new SectionGenerationService(new MockAIProvider());
        var result = await service.GenerateQuizAsync(Context());
        Assert.True(result.Ok, result.Error);
        Assert.Equal(8, result.Value!.Questions.Count);
    }

    /// <summary>
    /// Phase 2 regression: «برگه A4» is a standard classroom term. The language guard used to
    /// reject it as leaked Latin and burned a retry per attempt (10/10 false positives observed
    /// on the activity section in one real session).
    /// </summary>
    [Fact]
    public async Task Paper_Size_A4_In_Persian_Text_Is_Not_A_Foreign_Leak()
    {
        const string activity = """
            {"title":"کارگاه گروهی سلول","objective":"تثبیت مفهوم سلول","materials":["برگه A4 سفید","مداد رنگی"],"studentCount":"گروه‌های ۴ نفره","durationMinutes":15,"instructions":["گام ۱: گروه‌بندی کنید","گام ۲: هر گروه بخش‌های سلول را بکشد","گام ۳: هر گروه نتیجه را ارائه دهد","گام ۴: جمع‌بندی روی تخته"],"expectedResult":"هر گروه یک نقشه‌ی سلول ارائه می‌کند"}
            """;
        var service = new SectionGenerationService(new FixedJsonProvider(activity));
        var result = await service.GenerateActivityAsync(Context());
        Assert.True(result.Ok, result.Error);
    }

    /// <summary>The original leak («سلول‌های Tiny») must still be rejected after the whitelist.</summary>
    [Fact]
    public async Task Stray_Latin_Word_Is_Still_Rejected()
    {
        const string activity = """
            {"title":"کارگاه گروهی سلول","objective":"تثبیت مفهوم سلول","materials":["سلول‌های Tiny","مداد رنگی"],"studentCount":"گروه‌های ۴ نفره","durationMinutes":15,"instructions":["گام ۱: گروه‌بندی کنید","گام ۲: هر گروه بخش‌های سلول را بکشد","گام ۳: هر گروه نتیجه را ارائه دهد","گام ۴: جمع‌بندی روی تخته"],"expectedResult":"هر گروه یک نقشه‌ی سلول ارائه می‌کند"}
            """;
        var service = new SectionGenerationService(new FixedJsonProvider(activity));
        var result = await service.GenerateActivityAsync(Context());
        Assert.False(result.Ok);
        Assert.Contains("زبان‌های دیگر", result.Error);
    }
}

internal sealed class TransientThenJsonProvider(string json) : IAIProvider
{
    public string Name => "transient-then-valid";
    public int Calls { get; private set; }
    public Task<AiResponse> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
    {
        if (++Calls == 1) throw new AiProviderException("temporary", isTransient: true);
        return Task.FromResult(new AiResponse(json));
    }
}

internal sealed class CancelingProvider : IAIProvider
{
    public string Name => "cancel";
    public int Calls { get; private set; }
    public Task<AiResponse> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
    {
        Calls++;
        throw new OperationCanceledException(cancellationToken);
    }
}
