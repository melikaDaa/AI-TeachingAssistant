using AI.TeachingAssistant.Application.Common;
using AI.TeachingAssistant.Application.Interfaces;
using AI.TeachingAssistant.Application.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AI.TeachingAssistant.Api.Controllers;

[ApiController]
[Route("api/usage")]
[EnableRateLimiting("general")]
public sealed class UsageController(IUsageService usage, ICurrentTeacher current) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var snapshot = await usage.GetAsync(current.TeacherId, ct);
        return Ok(new
        {
            text = new { limit = snapshot.TextLimit, used = snapshot.TextUsed, remaining = Math.Max(0, snapshot.TextLimit - snapshot.TextUsed) },
            image = new { limit = snapshot.ImageLimit, used = snapshot.ImageUsed, remaining = Math.Max(0, snapshot.ImageLimit - snapshot.ImageUsed) },
            resetsAtUtc = snapshot.ResetsAtUtc, warningPercent = snapshot.WarningPercent,
            operations = snapshot.Operations,
            tokens = new
            {
                promptTokens = snapshot.PromptTokens,
                completionTokens = snapshot.CompletionTokens,
                totalTokens = snapshot.TotalTokens,
                costStatus = snapshot.CostStatus,
                providerCostMicros = snapshot.ProviderCostMicros
            },
            costStatuses = snapshot.SafeCostStatuses,
            details = snapshot.SafeDetails.ToDictionary(kv => kv.Key, kv => new
            {
                units = kv.Value.Units,
                promptTokens = kv.Value.PromptTokens,
                completionTokens = kv.Value.CompletionTokens,
                totalTokens = kv.Value.TotalTokens,
                provider = kv.Value.Provider,
                model = kv.Value.Model,
                costStatus = kv.Value.CostStatus,
                providerCostMicros = kv.Value.ProviderCostMicros,
                attempts = kv.Value.Attempts,
                imageRequestedCount = kv.Value.ImageRequestedCount,
                imageGeneratedCount = kv.Value.ImageGeneratedCount,
                imageStoredCount = kv.Value.ImageStoredCount,
                imageStorageFailedCount = kv.Value.ImageStorageFailedCount,
                isRegeneration = kv.Value.IsRegeneration
            })
        });
    }
}
