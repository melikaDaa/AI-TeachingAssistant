using AI.TeachingAssistant.Application.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace AI.TeachingAssistant.Api.Middleware;

/// <summary>
/// Converts expected and unexpected failures into clean JSON responses.
/// The teacher never sees stack traces, provider errors, or API keys (spec §18).
/// </summary>
public sealed class ErrorHandlingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ErrorHandlingMiddleware> _logger;

    public ErrorHandlingMiddleware(RequestDelegate next, ILogger<ErrorHandlingMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context);
        }
        catch (ValidationException ex)
        {
            await WriteError(context, StatusCodes.Status400BadRequest, ex.Message);
        }
        catch (Exception ex)
        {
            // A client aborted mid-request: there is no response left to write and this is not an
            // application error, so avoid logging noise and a secondary write exception.
            if (ex is OperationCanceledException && context.RequestAborted.IsCancellationRequested)
                return;

            var correlationId = context.TraceIdentifier;
            context.Response.Headers["X-Correlation-ID"] = correlationId;
            // Do not pass the Exception object to ILogger: its Message/InnerException can contain
            // request data or credentials. Keep the type and stack for server-side diagnosis.
            _logger.LogError(
                "Unhandled request exception. CorrelationId={CorrelationId} Method={Method} Route={Route} ExceptionType={ExceptionType} SafeMessage={SafeMessage} StackTrace={StackTrace}",
                correlationId,
                context.Request.Method,
                context.GetEndpoint()?.DisplayName ?? "unmatched-endpoint",
                ex.GetType().FullName,
                SafeExceptionMessage(ex),
                ex.StackTrace);
            await WriteError(context, StatusCodes.Status500InternalServerError,
                "خطای غیرمنتظره‌ای پیش آمد. لطفاً دوباره تلاش کنید.", correlationId);
        }
    }

    private static string SafeExceptionMessage(Exception exception) => exception switch
    {
        OperationCanceledException => "Operation was canceled or timed out.",
        System.Text.Json.JsonException => "JSON processing failed.",
        Microsoft.EntityFrameworkCore.DbUpdateException => "Database update failed.",
        Microsoft.Data.Sqlite.SqliteException => "SQLite operation failed.",
        _ => "Unexpected exception; details are restricted."
    };

    private static async Task WriteError(HttpContext context, int statusCode, string message, string? correlationId = null)
    {
        if (context.Response.HasStarted) return;

        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        var payload = JsonSerializer.Serialize(new { error = message, correlationId });
        try
        {
            await context.Response.WriteAsync(payload, context.RequestAborted);
        }
        catch (OperationCanceledException)
        {
            // Client disconnected while the error envelope was being written.
        }
        catch (ObjectDisposedException)
        {
            // Response stream already torn down with the aborted connection.
        }
    }
}
