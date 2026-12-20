using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;

namespace AI.TeachingAssistant.Api;

/// <summary>
/// Shared rate-limiting configuration for the Web+API host and the standalone API host.
/// Policies are attached explicitly with [EnableRateLimiting] (<see cref="AuthPolicy"/>,
/// <see cref="AiPolicy"/>, <see cref="GeneralPolicy"/>). No global limiter is registered:
/// ASP.NET Core runs a GlobalLimiter additively before the endpoint policy, so polling
/// traffic would consume two buckets and could 429 generation calls early.
/// </summary>
public static class RateLimitingSetup
{
    public const string GeneralPolicy = "general";
    public const string AiPolicy = "ai";
    public const string AuthPolicy = "auth";
    public const string RejectedMessage = "درخواست‌های زیادی ارسال شده است. لطفاً کمی صبر کنید و دوباره تلاش کنید.";

    public static IServiceCollection AddMadreseyarRateLimiting(this IServiceCollection services)
    {
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, cancellationToken) =>
            {
                context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.HttpContext.Response.Headers.RetryAfter = "60";
                await context.HttpContext.Response.WriteAsJsonAsync(
                    new { error = RejectedMessage }, cancellationToken);
            };

            // Default policy for ordinary API endpoints: 300 requests/min per authenticated
            // teacher (partitioned by teacher id) or per client IP when anonymous. That leaves
            // headroom for a lesson page polling every 1.5s (~40/min) alongside navigation calls,
            // including multiple open tabs. Chatty AI endpoints use "ai" (20/min) and
            // login/register use "auth" (10/min) instead.
            options.AddPolicy(GeneralPolicy, context => RateLimitPartition.GetFixedWindowLimiter(
                PartitionKey(context), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 300,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                }));

            options.AddPolicy(AiPolicy, context => RateLimitPartition.GetFixedWindowLimiter(
                PartitionKey(context), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 20,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                }));

            options.AddPolicy(AuthPolicy, context => RateLimitPartition.GetFixedWindowLimiter(
                PartitionKey(context), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 10,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                }));
        });

        return services;
    }

    /// <summary>
    /// Authenticated requests (including in-process Web→API bridge calls arriving from loopback)
    /// partition by teacher id so one teacher's traffic does not consume another's bucket;
    /// anonymous requests partition by client IP.
    /// </summary>
    public static string PartitionKey(HttpContext context)
    {
        var userId = context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!string.IsNullOrWhiteSpace(userId))
            return "user:" + userId;

        return "ip:" + (context.Connection.RemoteIpAddress?.ToString() ?? "unknown");
    }
}
