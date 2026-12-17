using System.Net;
using AI.TeachingAssistant.Application.Common;
using AI.TeachingAssistant.Application.Services;
using AI.TeachingAssistant.Domain.Entities;
using AI.TeachingAssistant.Infrastructure.Ai;
using AI.TeachingAssistant.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AI.TeachingAssistant.Tests;

/// <summary>Regression tests for the Critical token-accounting fixes (CR1–CR5).</summary>
public sealed class TokenManagementCriticalTests
{
    // ---------- CR3: gateway stop reason / real model / requested budget ----------

    [Fact]
    public async Task Gateway_finish_reason_model_and_budget_are_reported()
    {
        const string body = """
        {
          "model": "gateway-served-model",
          "choices": [ { "message": { "role": "assistant", "content": "{}" }, "finish_reason": "length" } ],
          "usage": { "prompt_tokens": 812, "completion_tokens": 356, "total_tokens": 1168 }
        }
        """;
        var provider = new OpenAiCompatibleProvider(
            new HttpClient(new QueueHandler(Ok(body))) { BaseAddress = new Uri("https://gateway.test/v1/") },
            new OpenAiCompatibleOptions
            {
                ApiKey = "test-key", Model = "configured-model", ProviderId = "xkiro",
                MaxTokens = 3000, TimeoutSeconds = 10,
            },
            NullLogger<OpenAiCompatibleProvider>.Instance,
            failureWindow: new OpenAiCompatibleProvider.FailureWindow());

        var response = await provider.CompleteAsync(new AiRequest("s", "u", MaxTokens: 2000));

        Assert.Equal("length", response.FinishReason);
        Assert.True(AiCallMetrics.IsTruncatedFinishReason(response.FinishReason));
        Assert.Equal("gateway-served-model", response.Model);
        Assert.Equal("xkiro", response.Provider);
        Assert.Equal(2000, response.RequestedMaxTokens);
        Assert.Equal(1168, response.Usage!.TotalTokens);
    }

    [Fact]
    public async Task Failover_reports_the_model_that_actually_answered()
    {
        var primary = Status(HttpStatusCode.InternalServerError);
        var fallback = Ok("""
        { "model": "fallback-served-model",
          "choices": [ { "message": { "role": "assistant", "content": "{}" }, "finish_reason": "stop" } ],
          "usage": { "prompt_tokens": 10, "completion_tokens": 20, "total_tokens": 30 } }
        """);
        var provider = new OpenAiCompatibleProvider(
            new HttpClient(new QueueHandler(primary, fallback)) { BaseAddress = new Uri("https://gateway.test/v1/") },
            new OpenAiCompatibleOptions
            {
                ApiKey = "test-key", Model = "primary-model", FallbackModel = "fallback-model",
                ProviderId = "xkiro", TimeoutSeconds = 10,
            },
            NullLogger<OpenAiCompatibleProvider>.Instance,
            failureWindow: SeedFailureWindow());

        var response = await provider.CompleteAsync(new AiRequest("s", "u"));

        Assert.Equal("fallback-served-model", response.Model);
        Assert.Equal("xkiro", response.Provider);
    }

    private static OpenAiCompatibleProvider.FailureWindow SeedFailureWindow()
    {
        var window = new OpenAiCompatibleProvider.FailureWindow();
        for (var i = 0; i < 4; i++) window.RecordFailure(DateTimeOffset.UtcNow);
        return window;
    }

    // ---------- CR3: truncation triggers one bounded retry; metrics survive failure ----------

    [Fact]
    public async Task Truncated_answer_is_retried_once_and_all_attempts_are_measured()
    {
        const string valid = """
        {"keyConcepts":["مفهوم"],"examples":["مثال"],"commonMisconceptions":["اشتباه"],"simpleExplanation":"توضیح فارسی کامل"}
        """;
        var provider = new SequenceProvider(
            new AiResponse(valid, new AiUsage(100, 50, 150), "test", "model-a", "length", 2000),
            new AiResponse(valid, new AiUsage(100, 60, 160), "test", "model-a", "stop", 2000));
        var service = new SectionGenerationService(provider);
        AiCallMetrics? reported = null;
        service.MetricsReported += m => reported = m;

        var result = await service.GenerateEducationalContentAsync(Context());

        Assert.True(result.Ok);
        Assert.Equal(2, provider.Calls);
        Assert.NotNull(reported);
        Assert.Equal(2, reported!.Attempts);
        Assert.Equal(200, reported.PromptTokens);
        Assert.Equal(110, reported.CompletionTokens);
        Assert.Equal(310, reported.TotalTokens);
        Assert.True(reported.Truncated);
        Assert.Equal("model-a", reported.Model);
        Assert.Equal(2000, reported.RequestedMaxTokens);
    }

    [Fact]
    public async Task Failed_section_reports_consumption_instead_of_losing_it()
    {
        const string invalid = """{"keyConcepts":null}""";
        var provider = new SequenceProvider(
            new AiResponse(invalid, new AiUsage(100, 50, 150), "test", "model-a", "stop", 2000),
            new AiResponse(invalid, new AiUsage(100, 70, 170), "test", "model-a", "stop", 2000));
        var service = new SectionGenerationService(provider);
        AiCallMetrics? reported = null;
        service.MetricsReported += m => reported = m;

        var result = await service.GenerateEducationalContentAsync(Context());

        Assert.False(result.Ok);
        Assert.NotNull(reported);
        Assert.Equal(2, reported!.Attempts);
        Assert.Equal(320, reported.TotalTokens);
        Assert.Equal("model-a", reported.Model);
    }

    // ---------- CR1/CR2/CR4: persistence of success, failure, provider and cost ----------

    [Fact]
    public async Task Failed_reservation_keeps_consumption_and_known_cost()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var teacher = new Teacher { FullName = "تست", Level = "x", Grade = "1", Subjects = "x", TeachingStyle = "x" };
        db.Teachers.Add(teacher); await db.SaveChangesAsync();
        var prices = new AiPriceCatalog
        {
            Models = [new AiPriceEntry { Model = "model-a", InputMicrosPerToken = 100m, OutputMicrosPerToken = 200m }],
        };
        var usage = new UsageService(db, new UsageOptions(), prices);

        Assert.True(await usage.ReserveAsync(teacher.Id, ["quiz"], "job-1"));
        await usage.CompleteReservationAsync(teacher.Id, "quiz", "job-1:quiz", false, new AiCallMetrics(
            PromptTokens: 100, CompletionTokens: 50, TotalTokens: 150, Attempts: 2, DurationMs: 4200,
            Provider: "xkiro", Model: "model-a", FinishReason: "stop", RequestedMaxTokens: 2000,
            LessonId: 7, GenerationJobId: 9), CancellationToken.None);

        var row = await db.UsageEvents.SingleAsync(x => x.RequestKey == "job-1:quiz");
        Assert.False(row.IsReservation);
        Assert.False(row.Succeeded);
        Assert.Equal(0, row.Units);
        Assert.Equal(150, row.TotalTokens);
        Assert.Equal(2, row.Attempts);
        Assert.Equal(4200, row.DurationMs);
        Assert.Equal("xkiro", row.Provider);
        Assert.Equal("model-a", row.Model);
        Assert.Equal(2000, row.RequestedMaxTokens);
        Assert.Equal(7, row.LessonId);
        Assert.Equal(9, row.GenerationJobId);
        Assert.Equal("Known", row.CostStatus);
        Assert.Equal(100 * 100 + 50 * 200, row.ProviderCostMicros);
        Assert.Equal("attempt-failed", row.OutcomeDetail);
        Assert.Equal(0, (await usage.GetAsync(teacher.Id)).TextUsed);
    }

    [Fact]
    public async Task Unpriced_model_is_reported_as_unknown_not_zero()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var teacher = new Teacher { FullName = "تست", Level = "x", Grade = "1", Subjects = "x", TeachingStyle = "x" };
        db.Teachers.Add(teacher); await db.SaveChangesAsync();
        var usage = new UsageService(db, new UsageOptions(), new AiPriceCatalog());

        await usage.ReserveAsync(teacher.Id, ["lesson-plan"], "job-2");
        await usage.CompleteReservationAsync(teacher.Id, "lesson-plan", "job-2:lesson-plan", true, new AiCallMetrics(
            PromptTokens: 100, CompletionTokens: 50, TotalTokens: 150, Provider: "xkiro", Model: "unlisted-model"), CancellationToken.None);

        var row = await db.UsageEvents.SingleAsync(x => x.RequestKey == "job-2:lesson-plan");
        Assert.Equal("Unknown", row.CostStatus);
        Assert.Null(row.ProviderCostMicros);
        Assert.Equal("price-unavailable", row.OutcomeDetail);
        Assert.True(row.Succeeded);
    }

    // ---------- CR5: image prompt text generation consumes its reserved quota unit ----------

    [Fact]
    public async Task Image_prompt_section_is_charged_its_reserved_unit()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var teacher = new Teacher { FullName = "تست", Level = "x", Grade = "1", Subjects = "x", TeachingStyle = "x" };
        db.Teachers.Add(teacher); await db.SaveChangesAsync();
        var usage = new UsageService(db, new UsageOptions());

        Assert.True(await usage.ReserveAsync(teacher.Id, ["image-prompt"], "job-3"));
        await usage.CompleteReservationAsync(teacher.Id, "image-prompt", "job-3:image-prompt", true, new AiCallMetrics(
            PromptTokens: 100, CompletionTokens: 50, TotalTokens: 150), CancellationToken.None);

        var row = await db.UsageEvents.SingleAsync(x => x.RequestKey == "job-3:image-prompt");
        Assert.Equal(1, row.Units);
        Assert.Equal(1, (await usage.GetAsync(teacher.Id)).TextUsed);
    }

    // ---------- helpers ----------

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

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    private static HttpResponseMessage Status(HttpStatusCode code) => new(code) { Content = new StringContent("{}") };

    private sealed class QueueHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _queue = new(responses);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_queue.Count > 0 ? _queue.Dequeue() : Ok("{}"));
    }

    private sealed class SequenceProvider(params AiResponse[] responses) : IAIProvider
    {
        private readonly Queue<AiResponse> _queue = new(responses);
        public int Calls { get; private set; }
        public string Name => "sequence-test";
        public Task<AiResponse> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(_queue.Count > 0 ? _queue.Dequeue() : responses[^1]);
        }
    }
}
