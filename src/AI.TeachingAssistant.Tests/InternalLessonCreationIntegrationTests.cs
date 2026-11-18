using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using AI.TeachingAssistant.Api.Controllers;
using AI.TeachingAssistant.Api.Middleware;
using AI.TeachingAssistant.Application.Common;
using AI.TeachingAssistant.Application.Dtos;
using AI.TeachingAssistant.Domain.Entities;
using AI.TeachingAssistant.Infrastructure;
using AI.TeachingAssistant.Infrastructure.Persistence;
using AI.TeachingAssistant.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AI.TeachingAssistant.Tests;

public sealed class InternalLessonCreationIntegrationTests
{
    [Fact]
    public async Task Signed_internal_request_creates_lesson_through_real_controller_and_sqlite()
    {
        const string secret = "integration-test-only-secret";
        var connectionString = $"Data Source=lesson-create-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();

        using var host = await new HostBuilder()
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["InternalAssertion:Secret"] = secret,
                        ["ConnectionStrings:Default"] = connectionString,
                        ["AI:Provider"] = "mock",
                        ["ImageGeneration:Provider"] = "disabled"
                    }));
                web.ConfigureTestServices(services =>
                {
                    services.AddAuthentication("Integration")
                        .AddScheme<AuthenticationSchemeOptions, IntegrationAuthenticationHandler>("Integration", _ => { });
                });
                web.Configure(app =>
                {
                    app.UseAuthentication();
                    app.UseMiddleware<InternalAssertionMiddleware>();
                    app.UseRouting();
                    app.UseAuthorization();
                    app.UseEndpoints(endpoints => endpoints.MapControllers());
                });
            })
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddAuthentication();
                services.AddAuthorization(options => options.FallbackPolicy =
                    new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
                services.AddTeachingAssistantInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["AI:Provider"] = "mock",
                        ["ImageGeneration:Provider"] = "disabled",
                        ["ConnectionStrings:Default"] = connectionString
                    }).Build());
                services.AddControllers().AddApplicationPart(typeof(LessonsController).Assembly);
            })
            .StartAsync();

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Teachers.Add(new Teacher
            {
                FullName = "Integration Teacher", Level = "متوسط", Grade = "هفتم",
                Subjects = "علوم", TeachingStyle = "تعامل‌محور"
            });
            await db.SaveChangesAsync();
        }

        var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-MadreseAI-Teacher", "1");
        var expiry = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds();
        client.DefaultRequestHeaders.Add("X-MadreseAI-Expiry", expiry.ToString());
        client.DefaultRequestHeaders.Add("X-MadreseAI-Issuer", "madreseai-web");
        client.DefaultRequestHeaders.Add("X-MadreseAI-Audience", "madreseai-api");
        var nonce = Guid.NewGuid().ToString("N");
        client.DefaultRequestHeaders.Add("X-MadreseAI-Nonce", nonce);
        client.DefaultRequestHeaders.Add("X-MadreseAI-Signature", Sign(secret, "1", expiry, nonce, "POST", "/api/lessons"));

        var response = await client.PostAsJsonAsync("/api/lessons", new CreateLessonRequest
        {
            Title = "درس آزمون", Subject = "علوم", Grade = "هفتم", Topic = "سلول",
            DurationMinutes = 45, StudentLevel = "متوسط", RequestedSections = [1]
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<LessonSummaryDto>();
        Assert.NotNull(created);
        await using var verifyScope = host.Services.CreateAsyncScope();
        var verify = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await verify.Lessons.AnyAsync(x => x.Id == created.Id && x.TeacherId == 1));
    }

    private static string Sign(string secret, string teacherId, long expiry, string nonce, string method, string path)
    {
        var payload = $"{teacherId}\nmadreseai-web\nmadreseai-api\n{expiry}\n{nonce}\n{method}\n{path}";
        return Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(payload)));
    }

    private sealed class IntegrationAuthenticationHandler(
        Microsoft.Extensions.Options.IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1")], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
