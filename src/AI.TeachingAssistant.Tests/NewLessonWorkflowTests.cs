using System.Net;
using AI.TeachingAssistant.Application.Dtos;
using AI.TeachingAssistant.Web.Components.Pages;
using AI.TeachingAssistant.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AI.TeachingAssistant.Tests;

public sealed class NewLessonWorkflowTests
{
    [Fact]
    public async Task Create_and_generate_success_navigates_to_created_lesson()
    {
        var handler = new ScriptedHandler((request, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/teacher" => JsonResponse(TeacherJson),
            "/api/lessons" => JsonResponse(LessonJson(42)),
            "/api/lessons/42/generate" => new HttpResponseMessage(HttpStatusCode.Accepted),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        }));
        await using var harness = await RenderHarness.CreateAsync(handler);
        await harness.SetValidFormState();
        await harness.ClickButtonAsync("ساخت محتوای آموزشی");

        Assert.Equal(1, handler.Count(HttpMethod.Post, "/api/lessons"));
        Assert.Equal(1, handler.Count(HttpMethod.Post, "/api/lessons/42/generate"));
        Assert.Equal("http://localhost/lessons/42", harness.Navigation.Uri);
    }

    [Fact]
    public async Task Failed_generation_retry_uses_same_id_without_creating_another_lesson()
    {
        var generationCalls = 0;
        var handler = new ScriptedHandler((request, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/teacher" => JsonResponse(TeacherJson),
            "/api/lessons" => JsonResponse(LessonJson(42)),
            "/api/lessons/42/generate" when ++generationCalls == 1 => ErrorResponse("خطای موقت تولید"),
            "/api/lessons/42/generate" => new HttpResponseMessage(HttpStatusCode.Accepted),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        }));
        await using var harness = await RenderHarness.CreateAsync(handler);

        await harness.SetValidFormState();
        await harness.ClickButtonAsync("ساخت محتوای آموزشی");
        Assert.Contains("درس ذخیره شد", GetComponentField<string>(harness.Component, "_error"));
        Assert.Contains("خطای موقت تولید", GetComponentField<string>(harness.Component, "_error"));
        Assert.False(GetComponentField<bool>(harness.Component, "_generating"));

        await harness.ClickButtonAsync("ساخت محتوای آموزشی");

        Assert.Equal(1, handler.Count(HttpMethod.Post, "/api/lessons"));
        Assert.Equal(2, handler.Count(HttpMethod.Post, "/api/lessons/42/generate"));
        Assert.Equal("http://localhost/lessons/42", harness.Navigation.Uri);
    }

    [Fact]
    public async Task Generation_failure_is_logged_as_generation_and_retains_created_lesson()
    {
        var logger = new CapturingLogger<NewLesson>();
        var generationCalls = 0;
        var handler = new ScriptedHandler((request, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/teacher" => JsonResponse(TeacherJson),
            "/api/lessons" => JsonResponse(LessonJson(83)),
            "/api/lessons/83/generate" when ++generationCalls == 1 => throw new InvalidOperationException("private topic must not be logged"),
            "/api/lessons/83/generate" => new HttpResponseMessage(HttpStatusCode.Accepted),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        }));
        await using var harness = await RenderHarness.CreateAsync(handler, logger);
        await harness.SetValidFormState();

        await harness.ClickButtonAsync("ساخت محتوای آموزشی");

        Assert.Equal(1, handler.Count(HttpMethod.Post, "/api/lessons"));
        Assert.Equal(1, handler.Count(HttpMethod.Post, "/api/lessons/83/generate"));
        Assert.Equal(83, GetComponentField<int?>(harness.Component, "_createdLessonId"));
        Assert.Contains("درس ذخیره شد", GetComponentField<string>(harness.Component, "_error"));
        var record = Assert.Single(logger.Records, r => r.Level == LogLevel.Error);
        Assert.Contains("Stage=Generation", record.Message);
        Assert.Contains("CorrelationId=", record.Message);
        Assert.Contains(nameof(InvalidOperationException), record.Message);
        Assert.DoesNotContain("private topic", record.Message);
        Assert.Contains("StackTrace=", record.Message);

        await harness.ClickButtonAsync("ساخت محتوای آموزشی");
        Assert.Equal(1, handler.Count(HttpMethod.Post, "/api/lessons"));
        Assert.Equal(2, handler.Count(HttpMethod.Post, "/api/lessons/83/generate"));
    }

    [Fact]
    public async Task Failed_create_can_be_retried()
    {
        var createCalls = 0;
        var handler = new ScriptedHandler((request, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/teacher" => JsonResponse(TeacherJson),
            "/api/lessons" when ++createCalls == 1 => ErrorResponse("خطای ساخت درس"),
            "/api/lessons" => JsonResponse(LessonJson(47)),
            "/api/lessons/47/generate" => new HttpResponseMessage(HttpStatusCode.Accepted),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        }));
        await using var harness = await RenderHarness.CreateAsync(handler);

        await harness.SetValidFormState();
        await harness.ClickButtonAsync("ساخت محتوای آموزشی");
        Assert.Equal("خطای ساخت درس", GetComponentField<string>(harness.Component, "_error"));
        await harness.ClickButtonAsync("ساخت محتوای آموزشی");

        Assert.Equal(2, handler.Count(HttpMethod.Post, "/api/lessons"));
        Assert.Equal(1, handler.Count(HttpMethod.Post, "/api/lessons/47/generate"));
        Assert.Equal("http://localhost/lessons/47", harness.Navigation.Uri);
    }

    [Fact]
    public async Task Simultaneous_generate_events_are_guarded_while_create_is_pending()
    {
        var createStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCreate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new ScriptedHandler(async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/teacher") return JsonResponse(TeacherJson);
            if (request.RequestUri.AbsolutePath == "/api/lessons")
            {
                createStarted.TrySetResult();
                return await releaseCreate.Task;
            }
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });
        await using var harness = await RenderHarness.CreateAsync(handler);

        await harness.SetValidFormState();
        var first = harness.ClickButtonAsync("ساخت محتوای آموزشی");
        await createStarted.Task;
        var second = harness.ClickButtonAsync("در حال آماده‌سازی");
        releaseCreate.SetResult(JsonResponse(LessonJson(51)));
        await Task.WhenAll(first, second);

        Assert.Equal(1, handler.Count(HttpMethod.Post, "/api/lessons"));
        Assert.Equal(1, handler.Count(HttpMethod.Post, "/api/lessons/51/generate"));
    }

    [Theory]
    [InlineData("network")]
    [InlineData("timeout")]
    [InlineData("unexpected")]
    public async Task Generate_exceptions_show_persian_message_reset_loading_and_keep_id(string failure)
    {
        var generationCount = 0;
        var handler = new ScriptedHandler((request, _) => Task.FromResult(Respond(request)));

        HttpResponseMessage Respond(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/teacher") return JsonResponse(TeacherJson);
            if (path == "/api/lessons") return JsonResponse(LessonJson(61));
            if (path == "/api/lessons/61/generate")
            {
                generationCount++;
                if (generationCount == 1)
                    throw failure switch
                    {
                        "network" => new HttpRequestException("network details"),
                        "timeout" => new TaskCanceledException("timeout details"),
                        _ => new InvalidOperationException("unexpected details")
                    };
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
        await using var harness = await RenderHarness.CreateAsync(handler);

        await harness.SetValidFormState();
        await harness.ClickButtonAsync("ساخت محتوای آموزشی");

        var error = GetComponentField<string>(harness.Component, "_error");
        Assert.NotNull(error);
        Assert.DoesNotContain(error, character => char.IsAsciiLetter(character));
        Assert.False(error.Contains("details", StringComparison.OrdinalIgnoreCase));
        Assert.False(GetComponentField<bool>(harness.Component, "_generating"));

        await harness.ClickButtonAsync("ساخت محتوای آموزشی");
        Assert.Equal(1, handler.Count(HttpMethod.Post, "/api/lessons"));
        Assert.Equal(2, handler.Count(HttpMethod.Post, "/api/lessons/61/generate"));
        Assert.Equal("http://localhost/lessons/61", harness.Navigation.Uri);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("not-json")]
    public async Task Empty_null_or_invalid_create_response_is_reported_without_generation(string body)
    {
        var handler = new ScriptedHandler((request, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/teacher" => JsonResponse(TeacherJson),
            "/api/lessons" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) },
            _ => new HttpResponseMessage(HttpStatusCode.Accepted)
        }));
        await using var harness = await RenderHarness.CreateAsync(handler);

        await harness.SetValidFormState();
        await harness.ClickButtonAsync("ساخت محتوای آموزشی");

        Assert.Contains("پاسخ سامانه", GetComponentField<string>(harness.Component, "_error"));
        Assert.False(GetComponentField<bool>(harness.Component, "_generating"));
        Assert.Equal(0, handler.Count(HttpMethod.Post, "/api/lessons/0/generate"));
        Assert.Equal("http://localhost/lessons/new", harness.Navigation.Uri);
    }

    private const string TeacherJson = """{"id":1,"fullName":"معلم","level":"متوسط","grade":"هفتم","subjects":"علوم","teachingStyle":""}""";

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage ErrorResponse(string message) => new(HttpStatusCode.ServiceUnavailable)
    {
        Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new { error = message }), System.Text.Encoding.UTF8, "application/json")
    };

    private static string LessonJson(int id) => System.Text.Json.JsonSerializer.Serialize(new
    {
        id, title = "عنوان", subject = "علوم", grade = "هفتم", topic = "موضوع",
        durationMinutes = 60, studentLevel = "متوسط", status = 0, createdAt = DateTime.UtcNow
    });

    private static T GetComponentField<T>(NewLesson component, string name) =>
        (T)typeof(NewLesson).GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(component)!;

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _response;
        private readonly List<(HttpMethod Method, string Path)> _requests = [];
        private readonly object _gate = new();

        public ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> response)
            : this((request, _) => Task.FromResult(response(request))) { }

        public ScriptedHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) => _response = response;

        public int Count(HttpMethod method, string path)
        {
            lock (_gate) return _requests.Count(request => request.Method == method && request.Path == path);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_gate) _requests.Add((request.Method, request.RequestUri!.AbsolutePath));
            return await _response(request, cancellationToken);
        }
    }

    private sealed class RenderHarness : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly HtmlRenderer _renderer;
        private readonly NewLesson _component;

        private RenderHarness(ServiceProvider services, HtmlRenderer renderer, NewLesson component, TestNavigationManager navigation)
        {
            _services = services;
            _renderer = renderer;
            _component = component;
            Navigation = navigation;
        }

        public TestNavigationManager Navigation { get; }
        public string Markup => string.Empty;
        public NewLesson Component => _component;
        public Dispatcher Dispatcher => _renderer.Dispatcher;

        public async Task SetValidFormState()
        {
            await _renderer.Dispatcher.InvokeAsync(() =>
            {
                SetField("_title", "عنوان آزمایشی");
                SetField("_topic", "موضوع آزمایشی");
                SetField("_step", 2);
            });
        }

        private void SetField(string name, object value) =>
            typeof(NewLesson).GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(Component, value);

        public static Task<RenderHarness> CreateAsync(HttpMessageHandler handler, ILogger<NewLesson>? logger = null)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(new MadreseAIApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") }));
            services.AddSingleton<NavigationManager, TestNavigationManager>();
            var provider = services.BuildServiceProvider();
            var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
            var component = new NewLesson();
            typeof(NewLesson).GetProperty("Api", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!
                .SetValue(component, provider.GetRequiredService<MadreseAIApiClient>());
            typeof(NewLesson).GetProperty("Nav", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!
                .SetValue(component, provider.GetRequiredService<NavigationManager>());
            typeof(NewLesson).GetProperty("Logger", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!
                .SetValue(component, logger ?? provider.GetRequiredService<ILogger<NewLesson>>());
            return Task.FromResult(new RenderHarness(provider, renderer, component, provider.GetRequiredService<NavigationManager>() as TestNavigationManager ?? throw new InvalidOperationException()));
        }

        public async Task ClickButtonAsync(string label)
        {
            var component = Component;
            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                var method = label == "ادامه — انتخاب محتوا" ? "GoStep2" : "Generate";
                var invocation = typeof(NewLesson).GetMethod(method, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(component, null);
                if (invocation is Task task) await task;
            });
        }

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _services.DisposeAsync();
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Records { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Records) Records.Add((logLevel, formatter(state, exception)));
        }
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("http://localhost/", "http://localhost/lessons/new");
        protected override void NavigateToCore(string uri, bool forceLoad) => Uri = ToAbsoluteUri(uri).ToString();
    }
}
