using AI.TeachingAssistant.Application.Common;
using AI.TeachingAssistant.Application.Interfaces;
using AI.TeachingAssistant.Domain.Entities;
using AI.TeachingAssistant.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using System.Data;
using Microsoft.EntityFrameworkCore.Storage;

namespace AI.TeachingAssistant.Application.Services;

public sealed class UsageService : IUsageService
{
    public int RegenerateUnits => options.RegenerateUnits;
    private readonly AppDbContext db;
    private readonly UsageOptions options;
    private readonly AiPriceCatalog _prices;

    public UsageService(AppDbContext db, UsageOptions options, AiPriceCatalog? prices = null)
    {
        this.db = db;
        this.options = options;
        _prices = prices ?? new AiPriceCatalog();
    }

    public async Task<UsageSnapshot> GetAsync(int teacherId, CancellationToken ct = default)
    {
        var start = ResetStart(DateTime.UtcNow);
        var rows = await db.UsageEvents.AsNoTracking()
            .Where(x => x.TeacherId == teacherId && !x.IsReservation && x.Operation != "request"
                && x.CreatedAtUtc >= start).ToListAsync(ct);
        var details = rows.GroupBy(x => x.Operation).ToDictionary(g => g.Key, g => new UsageOperationSnapshot(
            g.Sum(x => x.Units), g.Sum(x => x.PromptTokens), g.Sum(x => x.CompletionTokens), g.Sum(x => x.TotalTokens),
            g.Select(x => x.Provider).LastOrDefault(x => !string.IsNullOrWhiteSpace(x)),
            g.Select(x => x.Model).LastOrDefault(x => !string.IsNullOrWhiteSpace(x)),
            g.Any(x => string.Equals(x.CostStatus, "Unknown", StringComparison.OrdinalIgnoreCase)) ? "Unknown" : "Known",
            g.Any(x => x.ProviderCostMicros is not null) ? g.Where(x => x.ProviderCostMicros is not null).Sum(x => x.ProviderCostMicros!.Value) : null,
            g.Sum(x => x.Attempts), g.Sum(x => x.ImageRequestedCount), g.Sum(x => x.ImageGeneratedCount),
            g.Sum(x => x.ImageStoredCount), g.Sum(x => x.ImageStorageFailedCount), g.Any(x => x.IsRegeneration)));
        var knownCosts = rows.Where(x => x.ProviderCostMicros is not null).Sum(x => x.ProviderCostMicros!.Value);
        var anyUnknown = rows.Any(x => string.Equals(x.CostStatus, "Unknown", StringComparison.OrdinalIgnoreCase));
        return new UsageSnapshot(
            options.DailyTextUnits, rows.Where(x => x.Operation != "image").Sum(x => x.Units),
            options.DailyImageUnits, rows.Where(x => x.Operation == "image").Sum(x => x.Units),
            start.AddDays(1), options.WarningPercent,
            rows.GroupBy(x => x.Operation).ToDictionary(g => g.Key, g => g.Sum(x => x.Units)),
            rows.Sum(x => x.PromptTokens), rows.Sum(x => x.CompletionTokens), rows.Sum(x => x.TotalTokens),
            anyUnknown ? null : knownCosts == 0 ? null : knownCosts,
            rows.Count == 0 ? "Unknown" : anyUnknown ? "Unknown" : "Known",
            details,
            rows.GroupBy(x => x.CostStatus).ToDictionary(g => g.Key, g => g.Count()));
    }

    public async Task<bool> ReserveAsync(int teacherId, IReadOnlyCollection<string> operations, string requestKey, CancellationToken ct = default)
    {
        if (!options.Enabled) return true;
        if (db.Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) != true)
            throw new NotSupportedException("Atomic usage reservation currently requires SQLite BEGIN IMMEDIATE.");
        return await InImmediateTransactionAsync(async () =>
        {
            if (await db.UsageEvents.AnyAsync(x => x.ParentRequestKey == requestKey, ct)) return false;
            if (!await CanReserveAsync(teacherId, operations, ct)) return false;
            var now = DateTime.UtcNow;
            foreach (var operation in operations.Where(x => x != "image"))
                db.UsageEvents.Add(new UsageEvent { TeacherId = teacherId, Operation = operation, RequestKey = requestKey + ":" + operation,
                    ParentRequestKey = requestKey, Units = OperationUnits(operation),
                    IsReservation = true, Succeeded = false, CreatedAtUtc = now,
                    LeaseExpiresAtUtc = now.AddMinutes(Math.Max(1, options.ReservationLeaseMinutes)) });
            if (operations.Contains("image"))
                db.UsageEvents.Add(new UsageEvent { TeacherId = teacherId, Operation = "image", RequestKey = UsageReservationKeys.Image(requestKey, 0),
                    ParentRequestKey = requestKey, Units = options.ImageUnits, IsReservation = true, Succeeded = false, CreatedAtUtc = now,
                    LeaseExpiresAtUtc = now.AddMinutes(Math.Max(1, options.ReservationLeaseMinutes)) });
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);
    }

    public async Task<bool> AdmitAsync(int teacherId, IReadOnlyCollection<string> operations, string requestKey, CancellationToken ct = default,
        int imageReservations = 1, int regenerateCount = 1, int? lessonId = null, bool isRegeneration = false,
        int reservedPromptTokens = 0, int reservedCompletionTokens = 0, int reservedTotalTokens = 0)
    {
        if (!options.Enabled) return true;
        if (db.Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) != true)
            throw new NotSupportedException("Atomic usage admission currently requires SQLite BEGIN IMMEDIATE.");
        return await InImmediateTransactionAsync(async () =>
        {
            var now = DateTime.UtcNow;
            var window = Math.Max(1, options.ShortWindowMinutes);
            if (await db.UsageEvents.AnyAsync(x => x.ParentRequestKey == requestKey, ct))
            {
                var existing = await db.UsageEvents.Where(x => x.ParentRequestKey == requestKey).ToListAsync(ct);
                var expected = operations.Where(x => x != "image").GroupBy(x => x)
                    .ToDictionary(g => g.Key, g => OperationUnits(g.Key) * (g.Key == "regenerate" ? Math.Max(1, regenerateCount) : 1));
                var actual = existing.Where(x => x.Operation != "request" && (x.IsReservation || x.Succeeded))
                    .GroupBy(x => x.IsRegeneration ? "regenerate" : x.Operation)
                    .ToDictionary(g => g.Key, g => g.Sum(x => x.Units));
                return existing.All(x => x.TeacherId == teacherId)
                    && expected.All(kv => actual.TryGetValue(kv.Key, out var units) && units == kv.Value)
                    && actual.Count == expected.Count
                    && existing.Where(x => x.Operation == "image").Count() ==
                       (operations.Contains("image") ? Math.Clamp(imageReservations, 1, 20) : 0);
            }
            // The rate-limited reservations written below are the request markers; counting a
            // separate "request" row that is never written would make this ceiling inert.
            var count = await db.UsageEvents.CountAsync(x => x.TeacherId == teacherId
                && x.IsReservation && x.IsRateLimitedRequest
                && x.CreatedAtUtc >= now.AddMinutes(-window), ct);
            if (count >= Math.Max(1, options.ShortWindowRequests)) return false;
            if (!await CanReserveAsync(teacherId, operations, ct, imageReservations, regenerateCount,
                    lessonId, isRegeneration, reservedPromptTokens, reservedCompletionTokens, reservedTotalTokens)) return false;
            var unitsToReserve = new List<(string Operation, string Key, int Units)>();
            foreach (var operation in operations)
            {
                if (operation == "image") continue;
                var key = operation == "regenerate"
                    ? requestKey + ":regenerate"
                    : requestKey + ":" + operation;
                if (unitsToReserve.Any(x => x.Key == key)) continue;
                unitsToReserve.Add((operation, key, operation == "regenerate"
                    ? OperationUnits(operation) * Math.Max(1, regenerateCount) : OperationUnits(operation)));
            }
            if (operations.Contains("image"))
                for (var i = 0; i < Math.Clamp(imageReservations, 1, 20); i++)
                    unitsToReserve.Add(("image", UsageReservationKeys.Image(requestKey, i), options.ImageUnits));
            var reservedBudget = ReservedBudget(reservedPromptTokens, reservedCompletionTokens);
            var tokenCapacityApplied = false;
            foreach (var (operation, key, units) in unitsToReserve)
            {
                // The whole request holds one token budget, recorded on its first reservation.
                // Duplicating it on every row would double-count pending capacity.
                var holdsTokens = !tokenCapacityApplied;
                tokenCapacityApplied = true;
                db.UsageEvents.Add(new UsageEvent { TeacherId = teacherId, Operation = operation, RequestKey = key,
                    ParentRequestKey = requestKey, Units = units, IsRateLimitedRequest = true,
                    IsReservation = true, Succeeded = false, CreatedAtUtc = now, LessonId = lessonId,
                    IsRegeneration = isRegeneration && operation != "image",
                    ReservedPromptTokens = holdsTokens ? reservedPromptTokens : 0,
                    ReservedCompletionTokens = holdsTokens ? reservedCompletionTokens : 0,
                    ReservedTotalTokens = holdsTokens ? reservedTotalTokens : 0,
                    ReservedBudgetMicros = holdsTokens ? reservedBudget : null,
                    LeaseExpiresAtUtc = now.AddMinutes(Math.Max(1, options.ReservationLeaseMinutes)) });
            }
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);
    }

    public async Task CompleteReservationAsync(int teacherId, string operation, string requestKey, bool succeeded,
        AiCallMetrics? metrics = null, CancellationToken ct = default, int imageCount = 0,
        int? providerCostMicros = null, string? costStatus = null, bool imageOperation = false,
        int? imageRequestedCount = null, int? imageGeneratedCount = null, int? imageStoredCount = null,
        int? imageStorageFailedCount = null, int? completedUnits = null)
    {
        if (db.Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) != true
            || !options.Enabled)
        {
            await CompleteReservationCoreAsync(teacherId, operation, requestKey, succeeded, metrics, ct, imageCount,
                providerCostMicros, costStatus, imageOperation, imageRequestedCount, imageGeneratedCount,
                imageStoredCount, imageStorageFailedCount, completedUnits);
            return;
        }
        // Atomic finalization: a duplicate completion and a concurrent reconciliation cannot
        // both observe the same reservation and double-charge it.
        await InImmediateTransactionAsync(() => CompleteReservationCoreAsync(teacherId, operation, requestKey,
            succeeded, metrics, ct, imageCount, providerCostMicros, costStatus, imageOperation,
            imageRequestedCount, imageGeneratedCount, imageStoredCount, imageStorageFailedCount, completedUnits), ct);
    }

    private async Task CompleteReservationCoreAsync(int teacherId, string operation, string requestKey, bool succeeded,
        AiCallMetrics? metrics, CancellationToken ct, int imageCount,
        int? providerCostMicros, string? costStatus, bool imageOperation,
        int? imageRequestedCount, int? imageGeneratedCount, int? imageStoredCount,
        int? imageStorageFailedCount, int? completedUnits)
    {
        metrics ??= new AiCallMetrics();
        if (operation == "image") imageOperation = true;
        var reservationOperation = operation;
        var regenerateAdmission = operation == "regenerate";
        if (regenerateAdmission && succeeded && !string.IsNullOrWhiteSpace(metrics.Operation))
            operation = metrics.Operation;
        var imageCostStatus = NormalizeImageCostStatus(costStatus, providerCostMicros);
        var reservation = await db.UsageEvents.SingleOrDefaultAsync(x => x.TeacherId == teacherId && x.RequestKey == requestKey, ct);
        if (reservation is null)
        {
            // No reservation (usage disabled, legacy caller, or a late failure after release).
            // A spent call must still be recorded — never silently drop observed consumption.
            var row = BuildEvent(teacherId, operation, requestKey, succeeded, metrics);
            row.IsRegeneration = reservationOperation == "regenerate" || metrics.Operation == "regenerate";
            row.LessonId ??= metrics.LessonId;
            row.Units = completedUnits is not null
                ? Math.Max(0, completedUnits.Value)
                : succeeded ? (operation == "regenerate" ? options.RegenerateUnits : options.TextSectionUnits) : 0;
            row.ImageCount = succeeded && imageOperation ? Math.Max(0, imageCount) : 0;
            SetImageOutcomes(row, imageRequestedCount, imageGeneratedCount, imageStoredCount, imageStorageFailedCount);
            if (imageOperation)
            {
                row.ImageCostMicros = providerCostMicros;
                row.ImageCostStatus = imageCostStatus;
            }
            ApplyCost(row, succeeded, imageOperation ? null : providerCostMicros, imageOperation ? null : costStatus);
            db.UsageEvents.Add(row);
            try { await db.SaveChangesAsync(ct); } catch (DbUpdateException) { db.ChangeTracker.Clear(); }
            return;
        }
        if (!reservation.IsReservation)
        {
            // A storage retry may report better local persistence outcome for the same
            // provider call. Preserve quota/cost data and fill only the storage outcome.
            if (imageOperation && imageRequestedCount is not null && imageGeneratedCount is not null)
            {
                SetImageOutcomes(reservation, imageRequestedCount, imageGeneratedCount, imageStoredCount, imageStorageFailedCount);
                await db.SaveChangesAsync(ct);
            }
            return;
        }

        var reservedUnits = reservation.Units;
        reservation.Units = completedUnits is not null
            ? Math.Clamp(completedUnits.Value, 0, reservedUnits)
            : succeeded ? reservedUnits : 0;
        reservation.Operation = regenerateAdmission && !succeeded ? "regenerate" : operation;
        reservation.IsReservation = false;
        reservation.Succeeded = succeeded;
        // Failed provider calls retain token/cost metrics, but do not consume quota units.
        reservation.ImageCount = succeeded ? Math.Max(0, imageCount) : 0;
        SetImageOutcomes(reservation, imageRequestedCount, imageGeneratedCount, imageStoredCount, imageStorageFailedCount);
        if (imageOperation)
        {
            reservation.ImageCostMicros = providerCostMicros;
            reservation.ImageCostStatus = imageCostStatus;
        }
        ApplyProviderMetrics(reservation, metrics);
        ApplyCost(reservation, succeeded,
            imageOperation && providerCostMicros is null ? null : providerCostMicros,
            imageOperation && providerCostMicros is null ? null : costStatus);
        if (succeeded) reservation.CreatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    private static void SetImageOutcomes(UsageEvent row, int? requested, int? generated, int? stored, int? storageFailed)
    {
        // Null means this call site predates outcome accounting; explicit zero is meaningful.
        if (requested is not null) row.ImageRequestedCount = Math.Max(0, requested.Value);
        if (generated is not null) row.ImageGeneratedCount = Math.Max(0, generated.Value);
        if (stored is not null) row.ImageStoredCount = Math.Max(0, stored.Value);
        if (storageFailed is not null) row.ImageStorageFailedCount = Math.Max(0, storageFailed.Value);
    }

    private static string NormalizeImageCostStatus(string? status, int? costMicros)
    {
        if (costMicros is null) return "Unknown";
        return string.Equals(status, "Known", StringComparison.OrdinalIgnoreCase) ? "Known" : "Unknown";
    }

    private static void ApplyProviderMetrics(UsageEvent row, AiCallMetrics m)
    {
        // An aggregate carries per-model breakdowns; the stored totals must equal the sum of
        // those real reports, not just one representative section's numbers.
        if (m.ModelUsage.Count > 0)
        {
            row.PromptTokens = m.ModelUsage.Sum(x => x.PromptTokens);
            row.CompletionTokens = m.ModelUsage.Sum(x => x.CompletionTokens);
            row.TotalTokens = m.ModelUsage.Sum(x => x.TotalTokens);
        }
        else
        {
            row.PromptTokens = m.PromptTokens;
            row.CompletionTokens = m.CompletionTokens;
            row.TotalTokens = m.TotalTokens;
        }
        row.Attempts = m.Attempts;
        row.DurationMs = m.DurationMs;
        if (!string.IsNullOrWhiteSpace(m.Provider)) row.Provider = m.Provider;
        if (!string.IsNullOrWhiteSpace(m.Model)) row.Model = m.Model;
        if (m.FinishReason is not null) row.FinishReason = m.FinishReason;
        row.RequestedMaxTokens = m.RequestedMaxTokens;
        row.RequestedMaxInputTokens = m.RequestedMaxInputTokens;
        row.LessonId ??= m.LessonId;
        row.GenerationJobId ??= m.GenerationJobId;
        if (m.ModelUsage.Count > 0) row.ModelUsageJson = System.Text.Json.JsonSerializer.Serialize(m.ModelUsage);
    }

    private static UsageEvent BuildEvent(int teacherId, string operation, string requestKey, bool succeeded, AiCallMetrics m)
    {
        var row = new UsageEvent
        {
            TeacherId = teacherId, Operation = operation, RequestKey = requestKey,
            Units = succeeded ? 1 : 0, Succeeded = succeeded, CreatedAtUtc = DateTime.UtcNow,
            IsReservation = false,
        };
        ApplyProviderMetrics(row, m);
        return row;
    }

    /// <summary>
    /// Cost is computed only from a configured model price. Unknown models/prices remain
    /// explicitly Unknown — never zero, never fabricated.
    /// </summary>
    private void ApplyCost(UsageEvent row, bool succeeded, int? explicitCostMicros = null, string? explicitCostStatus = null)
    {
        if (explicitCostMicros is not null &&
            string.Equals(explicitCostStatus, "Known", StringComparison.OrdinalIgnoreCase))
        {
            row.ProviderCostMicros = explicitCostMicros;
            row.CostStatus = "Known";
            row.OutcomeDetail = succeeded
                ? "provider-cost-reported"
                : "attempt-failed";
            return;
        }
        if (row.PromptTokens <= 0 && row.CompletionTokens <= 0)
        {
            row.ProviderCostMicros = null;
            row.CostStatus = "Unknown";
            row.OutcomeDetail = succeeded ? "usage-unreported" : "attempt-failed";
            return;
        }
        var perModel = row.ModelUsageJson is null
            ? [new AiModelUsage(row.Provider, row.Model, row.PromptTokens, row.CompletionTokens, row.TotalTokens)]
            : System.Text.Json.JsonSerializer.Deserialize<AiModelUsage[]>(row.ModelUsageJson) ?? [];
        var estimates = perModel.Where(x => x.PromptTokens > 0 || x.CompletionTokens > 0)
            .Select(x => _prices.Estimate(x.Model, x.PromptTokens, x.CompletionTokens)).ToArray();
        var known = estimates.Length > 0 && estimates.All(x => x.Known);
        var totalMicros = known ? estimates.Sum(x => x.Micros ?? 0) : (long?)null;
        row.ProviderCostMicros = totalMicros is null ? null : (int)Math.Min(totalMicros.Value, int.MaxValue);
        row.CostStatus = known ? "Known" : "Unknown";
        row.OutcomeDetail = succeeded
            ? (known ? "cost-estimated" : "price-unavailable")
            : "attempt-failed";
    }

    public async Task ReleaseReservationsAsync(string requestKey, CancellationToken ct = default)
    {
        var rows = await db.UsageEvents.Where(x => (x.ParentRequestKey == requestKey || x.RequestKey == requestKey) && x.IsReservation).ToListAsync(ct);
        db.UsageEvents.RemoveRange(rows);
        await db.SaveChangesAsync(ct);
    }

    public async Task ReleaseReservationAsync(int teacherId, string operation, string requestKey, CancellationToken ct = default)
    {
        var rows = await db.UsageEvents.Where(x => x.TeacherId == teacherId && x.Operation == operation
            && x.RequestKey == requestKey && x.IsReservation).ToListAsync(ct);
        if (rows.Count == 0) return;
        db.UsageEvents.RemoveRange(rows);
        await db.SaveChangesAsync(ct);
    }

    public async Task ReconcileOrphanedReservationsAsync(IReadOnlySet<string> activeRequestKeys, CancellationToken ct = default)
    {
        if (db.Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) != true)
        {
            await ReconcileCoreAsync(activeRequestKeys, ct);
            return;
        }
        await InImmediateTransactionAsync(() => ReconcileCoreAsync(activeRequestKeys, ct), ct);
    }

    private async Task ReconcileCoreAsync(IReadOnlySet<string> activeRequestKeys, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var cutoff = now.AddMinutes(-Math.Max(1, options.ReservationLeaseMinutes));
        // A reservation with no lease is treated as stale only once it is older than one lease;
        // freshly-created rows are never removed by reconciliation (crash/restart safety).
        var stale = await db.UsageEvents.Where(x => x.IsReservation
            && ((x.LeaseExpiresAtUtc != null && x.LeaseExpiresAtUtc <= now)
                || (x.LeaseExpiresAtUtc == null && x.CreatedAtUtc <= cutoff))).ToListAsync(ct);
        var activeJobs = await db.GenerationJobs.AsNoTracking()
            .Where(x => x.Status == GenerationJobStatus.Pending || x.Status == GenerationJobStatus.Processing)
            .Select(x => x.RequestKey).ToHashSetAsync(ct);
        foreach (var row in stale)
        {
            var parent = row.ParentRequestKey;
            var jobActive = parent is not null && activeJobs.Contains(parent);
            var keyActive = parent is not null && activeRequestKeys.Contains(parent);
            if (jobActive || keyActive)
            {
                // Live work still owns this capacity: extend the lease instead of deleting it.
                row.LeaseExpiresAtUtc = now.AddMinutes(Math.Max(1, options.ReservationLeaseMinutes));
                continue;
            }
            // Only a reservation can be removed. Finalized consumption — including failed
            // attempts that spent tokens — is never deleted by reconciliation.
            db.UsageEvents.Remove(row);
        }
        var abandonedEvents = await db.UsageEvents.Where(x => x.ParentRequestKey != null && x.Operation != "request"
            && x.CreatedAtUtc <= cutoff && x.IsRateLimitedRequest && !x.IsReservation && !x.Succeeded && x.OutcomeDetail == null).ToListAsync(ct);
        foreach (var row in abandonedEvents)
            if (row.ParentRequestKey is null || (!activeRequestKeys.Contains(row.ParentRequestKey) && !activeJobs.Contains(row.ParentRequestKey)))
                db.UsageEvents.Remove(row);
        await db.SaveChangesAsync(ct);
    }

    public async Task PruneOldRequestMarkersAsync(CancellationToken ct = default)
    {
        var cutoff = DateTime.UtcNow.AddMinutes(-Math.Max(1, options.ShortWindowMinutes));
        await db.UsageEvents.Where(x => x.Operation == "request" && x.IsRateLimitedRequest && x.CreatedAtUtc < cutoff
            && !db.UsageEvents.Any(r => r.ParentRequestKey == x.ParentRequestKey && r.IsReservation)).ExecuteDeleteAsync(ct);
    }

    public async Task<bool> CanReserveAsync(int teacherId, IReadOnlyCollection<string> operations, CancellationToken ct = default,
        int imageReservations = 1, int regenerateCount = 1, int? lessonId = null, bool isRegeneration = false,
        int reservedPromptTokens = 0, int reservedCompletionTokens = 0, int reservedTotalTokens = 0)
    {
        if (!options.Enabled) return true;
        var now = DateTime.UtcNow;
        var reset = ResetStart(now);
        var usage = await GetAsync(teacherId, ct);
        var pending = await db.UsageEvents.AsNoTracking().Where(x => x.TeacherId == teacherId && x.IsReservation
            && x.CreatedAtUtc >= reset).ToListAsync(ct);

        // High-5: regeneration ceilings. Finalized regeneration rows keep their stable marker,
        // so a completed call still counts towards the daily and per-lesson limits.
        if (isRegeneration)
        {
            // Only successful work consumes the quota; failed attempts still spend tokens but
            // are not charged as completed regenerations. Pending reservations are counted too.
            var todayRegenerations = await db.UsageEvents.AsNoTracking().CountAsync(x => x.TeacherId == teacherId
                && x.IsRegeneration && !x.IsReservation && x.Succeeded && x.CreatedAtUtc >= reset, ct);
            if (options.DailyRegenerateLimit > 0 &&
                todayRegenerations + pending.Count(x => x.IsRegeneration) >= options.DailyRegenerateLimit) return false;
            if (lessonId is not null && options.LessonRegenerateLimit > 0)
            {
                var lessonRegenerations = await db.UsageEvents.AsNoTracking().CountAsync(x => x.TeacherId == teacherId
                    && x.IsRegeneration && !x.IsReservation && x.Succeeded && x.LessonId == lessonId && x.CreatedAtUtc >= reset, ct);
                if (lessonRegenerations + pending.Count(x => x.IsRegeneration && x.LessonId == lessonId) >= options.LessonRegenerateLimit) return false;
            }
            // One active regenerate per lesson: blocks duplicate and concurrent requests before
            // any provider call or extra reservation is created.
            if (lessonId is not null && await db.GenerationJobs.AsNoTracking().AnyAsync(x => x.LessonId == lessonId
                && (x.Status == GenerationJobStatus.Pending || x.Status == GenerationJobStatus.Processing), ct)) return false;
        }

        // High-7: per-call ceilings are applied by UsageOptions when resolving each section's
        // budget; the request-level reservation below checks the daily/monthly ceilings
        // atomically with admission (caller holds BEGIN IMMEDIATE).
        var monthly = new DateTime(now.Year, now.Month, 1, options.ResetUtcHour, 0, 0, DateTimeKind.Utc);
        var tokenRows = await db.UsageEvents.AsNoTracking().Where(x => x.TeacherId == teacherId && !x.IsReservation
            && x.Operation != "request" && x.CreatedAtUtc >= monthly).Select(x => new { x.CreatedAtUtc, x.TotalTokens, x.ProviderCostMicros, x.CostStatus }).ToListAsync(ct);
        var monthTokens = tokenRows.Sum(x => x.TotalTokens) + pending.Sum(x => x.ReservedTotalTokens) + reservedTotalTokens;
        if (options.MonthlyTokenLimit > 0 && monthTokens > options.MonthlyTokenLimit) return false;
        var dayTokens = tokenRows.Where(x => x.CreatedAtUtc >= reset).Sum(x => x.TotalTokens)
            + pending.Sum(x => x.ReservedTotalTokens) + reservedTotalTokens;
        if (options.DailyTokenLimit > 0 && dayTokens > options.DailyTokenLimit) return false;

        var reservedCost = ReservedBudget(reservedPromptTokens, reservedCompletionTokens);
        if (reservedCost is not null)
        {
            var monthlyCost = tokenRows.Sum(x => x.ProviderCostMicros ?? 0) + pending.Sum(x => x.ReservedBudgetMicros ?? 0)
                + reservedCost.Value;
            if (options.MonthlyBudgetMicros > 0 && monthlyCost > options.MonthlyBudgetMicros) return false;
            var dayCost = tokenRows.Where(x => x.CreatedAtUtc >= reset).Sum(x => x.ProviderCostMicros ?? 0)
                + pending.Sum(x => x.ReservedBudgetMicros ?? 0) + reservedCost.Value;
            if (options.DailyBudgetMicros > 0 && dayCost > options.DailyBudgetMicros) return false;
        }

        var textNeeded = operations.Where(x => x != "image").Sum(x => x == "regenerate"
            ? OperationUnits(x) * Math.Max(1, regenerateCount) : OperationUnits(x)) + pending.Where(x => x.Operation != "image").Sum(x => x.Units);
        var requestedImageCount = operations.Contains("image") ? Math.Clamp(imageReservations, 1, 20) : 0;
        var imageNeeded = requestedImageCount * options.ImageUnits + pending.Where(x => x.Operation == "image").Sum(x => x.Units);
        return usage.TextUsed + textNeeded <= options.DailyTextUnits && usage.ImageUsed + imageNeeded <= options.DailyImageUnits;
    }

    /// <summary>Price-based capacity estimate. Returns null when the model has no configured
    /// price — an unknown price is never treated as zero, and token limits still apply.</summary>
    private long? ReservedBudget(int promptTokens, int completionTokens)
    {
        if (string.IsNullOrWhiteSpace(options.PricingModel) || (promptTokens <= 0 && completionTokens <= 0)) return null;
        var (micros, known) = _prices.Estimate(options.PricingModel, promptTokens, completionTokens);
        return known ? micros : null;
    }

    private int OperationUnits(string operation) => operation == "regenerate" ? options.RegenerateUnits : options.TextSectionUnits;


    public async Task RecordAsync(int teacherId, string operation, string requestKey, bool succeeded,
        int units = 1, AiCallMetrics? metrics = null, int imageCount = 0, CancellationToken ct = default)
    {
        if (await db.UsageEvents.AnyAsync(x => x.RequestKey == requestKey, ct)) return;
        var row = BuildEvent(teacherId, operation, requestKey, succeeded, metrics ?? new AiCallMetrics());
        row.Units = succeeded ? units : 0;
        row.ImageCount = imageCount;
        ApplyCost(row, succeeded);
        db.UsageEvents.Add(row);
        try { await db.SaveChangesAsync(ct); } catch (DbUpdateException) { db.ChangeTracker.Clear(); }
    }

    public async Task<bool> WithinShortWindowAsync(int teacherId, CancellationToken ct = default)
    {
        if (!options.Enabled) return true;
        var since = DateTime.UtcNow.AddMinutes(-Math.Max(1, options.ShortWindowMinutes));
        return await db.UsageEvents.CountAsync(x => x.TeacherId == teacherId && x.IsRateLimitedRequest
            && x.IsReservation && x.CreatedAtUtc >= since, ct) < options.ShortWindowRequests;
    }

    public async Task<bool> IsEnabledAsync(int teacherId, string operation, string requestKey, CancellationToken ct = default) =>
        !options.Enabled || await db.UsageEvents.AnyAsync(x => x.TeacherId == teacherId && x.Operation == operation
            && x.RequestKey == requestKey && x.IsReservation, ct);

    public Task<bool> HasReservationAsync(int teacherId, string operation, string requestKey, CancellationToken ct = default) =>
        IsEnabledAsync(teacherId, operation, requestKey, ct);

    public async Task<bool> HasPendingReservationAsync(int teacherId, string operation, string requestKey, CancellationToken ct = default) =>
        await db.UsageEvents.AnyAsync(x => x.TeacherId == teacherId && x.Operation == operation
            && x.RequestKey == requestKey && x.IsReservation, ct);


    private async Task InImmediateTransactionAsync(Func<Task> action, CancellationToken ct) =>
        await InImmediateTransactionAsync(async () => { await action(); return true; }, ct);

    private async Task<T> InImmediateTransactionAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(ct);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var transaction = connection.BeginTransaction(IsolationLevel.Serializable, deferred: false);
                await using var efTransaction = await db.Database.UseTransactionAsync(transaction, ct);
                try
                {
                    var result = await action();
                    await efTransaction!.CommitAsync(ct);
                    return result;
                }
                catch
                {
                    try { await efTransaction!.RollbackAsync(CancellationToken.None); } catch { }
                    db.ChangeTracker.Clear();
                    throw;
                }
            }
            catch (SqliteException ex) when ((ex.SqliteErrorCode == 5 || ex.SqliteErrorCode == 6) && attempt < 2)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(40 * (attempt + 1)), ct);
            }
        }
    }

    private DateTime ResetStart(DateTime utc)
    {
        var today = utc.Date.AddHours(Math.Clamp(options.ResetUtcHour, 0, 23));
        return utc < today ? today.AddDays(-1) : today;
    }
}
