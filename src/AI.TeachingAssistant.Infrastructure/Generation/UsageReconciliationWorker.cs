using AI.TeachingAssistant.Application.Common;
using AI.TeachingAssistant.Application.Interfaces;
using AI.TeachingAssistant.Infrastructure.Persistence;
using AI.TeachingAssistant.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AI.TeachingAssistant.Infrastructure.Generation;

/// <summary>
/// Periodically reconciles expired usage reservations against durable jobs. The hosted-service
/// registration creates one process-local loop; reconciliation itself retains any reservation
/// whose parent job is Pending or Processing and removes only expired orphans.
/// </summary>
public sealed class UsageReconciliationWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly UsageOptions _options;
    private readonly ILogger<UsageReconciliationWorker> _logger;
    private readonly TimeSpan _interval;
    public TimeSpan Interval => _interval;

    public UsageReconciliationWorker(IServiceScopeFactory scopeFactory, UsageOptions options,
        ILogger<UsageReconciliationWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options;
        _logger = logger;
        _interval = TimeSpan.FromMinutes(Math.Max(1, options.ReconciliationIntervalMinutes));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Run once on startup to recover work left by a crash, then use the configured cadence.
        using var timer = new PeriodicTimer(_interval);
        do
        {
            try
            {
                await ReconcileOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // An individual DB failure must not permanently stop future reconciliation.
                _logger.LogError(ex, "Usage reservation reconciliation failed; it will retry next interval");
            }
        }
        while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task ReconcileOnceAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var usage = scope.ServiceProvider.GetRequiredService<IUsageService>();
        var active = await db.GenerationJobs.AsNoTracking()
            .Where(x => x.Status == GenerationJobStatus.Pending || x.Status == GenerationJobStatus.Processing)
            .Select(x => x.RequestKey)
            .ToHashSetAsync(ct);

        await usage.ReconcileOrphanedReservationsAsync(active, ct);
        await usage.PruneOldRequestMarkersAsync(ct);
    }
}
