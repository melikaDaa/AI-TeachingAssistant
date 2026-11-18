using System.Net;
using System.Net.Http.Json;
using AI.TeachingAssistant.Web.Services;
using Xunit;

namespace AI.TeachingAssistant.Tests;

public sealed class MadreseAIApiClientDiagnosticTests
{
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Get_teacher_maps_auth_and_server_failures_to_friendly_api_exception(HttpStatusCode status)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(status));
        var client = new MadreseAIApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") });

        var exception = await Assert.ThrowsAsync<MadreseAIApiException>(() => client.GetTeacherAsync());

        Assert.Contains("در انجام درخواست", exception.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-json")]
    public async Task Get_teacher_rejects_empty_or_unreadable_payload(string body)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        var client = new MadreseAIApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") });

        var exception = await Assert.ThrowsAsync<MadreseAIApiException>(() => client.GetTeacherAsync());
        Assert.Contains("پاسخ سامانه", exception.Message);
    }

    [Fact]
    public async Task Get_teacher_rejects_json_null_payload_as_incomplete_response()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("null") });
        var client = new MadreseAIApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") });
        var exception = await Assert.ThrowsAsync<MadreseAIApiException>(() => client.GetTeacherAsync());
        Assert.Contains("پاسخ سامانه کامل نبود", exception.Message);
    }

    [Fact]
    public async Task Get_teacher_propagates_network_and_timeout_failures_for_page_fallback()
    {
        foreach (var failure in new Exception[] { new HttpRequestException("network"), new TaskCanceledException("timeout") })
        {
            var handler = new StubHandler(_ => throw failure);
            var client = new MadreseAIApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") });
            await Assert.ThrowsAnyAsync<Exception>(() => client.GetTeacherAsync());
        }
    }
    [Fact]
    public async Task Create_lesson_surfaces_server_error_message_without_exposing_other_fields()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = JsonContent.Create(new
            {
                error = "diagnostic failure",
                secret = "must-not-appear",
                email = "teacher@example.test",
                title = "private lesson",
                detail = "safe diagnostic detail"
            })
        });
        var client = new MadreseAIApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") });

        var exception = await Assert.ThrowsAsync<MadreseAIApiException>(() => client.CreateLessonAsync(new()));

        Assert.Equal("diagnostic failure", exception.Message);
        Assert.DoesNotContain("must-not-appear", exception.Message);
        Assert.DoesNotContain("teacher@example.test", exception.Message);
        Assert.DoesNotContain("private lesson", exception.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("not-json")]
    public async Task Create_lesson_rejects_empty_or_unreadable_success_payload(string body)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body)
        });
        var client = new MadreseAIApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") });

        var exception = await Assert.ThrowsAsync<MadreseAIApiException>(() => client.CreateLessonAsync(new()));

        Assert.Contains("پاسخ سامانه", exception.Message);
    }

    [Fact]
    public async Task Create_lesson_uses_fallback_for_unreadable_error_body()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("not-json")
        });
        var client = new MadreseAIApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") });

        var exception = await Assert.ThrowsAsync<MadreseAIApiException>(() => client.CreateLessonAsync(new()));

        Assert.Equal("در انجام درخواست مشکلی پیش آمد. لطفاً دوباره تلاش کنید.", exception.Message);
    }

    [Fact]
    public async Task Create_lesson_preserves_server_error_message()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = JsonContent.Create(new { error = "لطفاً ورودی را بررسی کنید." })
        });
        var client = new MadreseAIApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") });

        var exception = await Assert.ThrowsAsync<MadreseAIApiException>(() => client.CreateLessonAsync(new()));

        Assert.Equal("لطفاً ورودی را بررسی کنید.", exception.Message);
    }

    [Fact]
    public async Task Create_lesson_propagates_transport_exceptions_for_component_handling()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("transport details"));
        var client = new MadreseAIApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") });

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => client.CreateLessonAsync(new()));

        Assert.Equal("transport details", exception.Message);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(response(request));
        }
    }
}
