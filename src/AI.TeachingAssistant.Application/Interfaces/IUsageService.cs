namespace AI.TeachingAssistant.Application.Interfaces;

using AI.TeachingAssistant.Application.Common;

public interface IUsageService
{
    int RegenerateUnits { get; }
    Task<bool> CanReserveAsync(int teacherId, IReadOnlyCollection<string> operations, CancellationToken ct = default,
        int imageReservations = 1, int regenerateCount = 1, int? lessonId = null, bool isRegeneration = false,
        int reservedPromptTokens = 0, int reservedCompletionTokens = 0, int reservedTotalTokens = 0);
    Task RecordAsync(int teacherId, string operation, string requestKey, bool succeeded, int units = 1, AiCallMetrics? metrics = null, int imageCount = 0, CancellationToken ct = default);
    Task<bool> WithinShortWindowAsync(int teacherId, CancellationToken ct = default);
    Task<bool> ReserveAsync(int teacherId, IReadOnlyCollection<string> operations, string requestKey, CancellationToken ct = default);
    Task<bool> AdmitAsync(int teacherId, IReadOnlyCollection<string> operations, string requestKey, CancellationToken ct = default,
        int imageReservations = 1, int regenerateCount = 1, int? lessonId = null, bool isRegeneration = false,
        int reservedPromptTokens = 0, int reservedCompletionTokens = 0, int reservedTotalTokens = 0);
    Task ReleaseReservationsAsync(string requestKey, CancellationToken ct = default);
    /// <summary>Releases a single still-pending reservation row (no-op when absent or already finalized).</summary>
    Task ReleaseReservationAsync(int teacherId, string operation, string requestKey, CancellationToken ct = default);
    /// <summary>
    /// Confirms or fails a reserved operation. The reserved policy units are charged as reserved;
    /// token/cost details come from the provider's own report and are persisted for BOTH outcomes —
    /// a failed generation still spent tokens and must remain visible.
    /// </summary>
    Task CompleteReservationAsync(int teacherId, string operation, string requestKey, bool succeeded,
        AiCallMetrics? metrics = null, CancellationToken ct = default, int imageCount = 0,
        int? providerCostMicros = null, string? costStatus = null, bool imageOperation = false,
        int? imageRequestedCount = null, int? imageGeneratedCount = null, int? imageStoredCount = null,
        int? imageStorageFailedCount = null, int? completedUnits = null);
    Task<UsageSnapshot> GetAsync(int teacherId, CancellationToken ct = default);
    Task ReconcileOrphanedReservationsAsync(IReadOnlySet<string> activeRequestKeys, CancellationToken ct = default);
    Task<bool> HasReservationAsync(int teacherId, string operation, string requestKey, CancellationToken ct = default);
    Task<bool> IsEnabledAsync(int teacherId, string operation, string requestKey, CancellationToken ct = default);
    /// <summary>Returns true when a still-pending reservation row exists for the given request key (independent of the usage options flag).</summary>
    Task<bool> HasPendingReservationAsync(int teacherId, string operation, string requestKey, CancellationToken ct = default);
    Task PruneOldRequestMarkersAsync(CancellationToken ct = default);
}

public sealed record UsageSnapshot(int TextLimit, int TextUsed, int ImageLimit, int ImageUsed,
    DateTime ResetsAtUtc, int WarningPercent, IReadOnlyDictionary<string, int> Operations,
    int PromptTokens = 0, int CompletionTokens = 0, int TotalTokens = 0,
    long? ProviderCostMicros = null, string CostStatus = "Unknown",
    IReadOnlyDictionary<string, UsageOperationSnapshot> Details = null!,
    IReadOnlyDictionary<string, int> CostStatuses = null!)
{
    public IReadOnlyDictionary<string, UsageOperationSnapshot> SafeDetails => Details ?? new Dictionary<string, UsageOperationSnapshot>();
    public IReadOnlyDictionary<string, int> SafeCostStatuses => CostStatuses ?? new Dictionary<string, int>();
}

/// <summary>Real, provider-reported consumption for one operation bucket.</summary>
public sealed record UsageOperationSnapshot(int Units, int PromptTokens, int CompletionTokens,
    int TotalTokens, string? Provider, string? Model, string CostStatus, long? ProviderCostMicros,
    int Attempts, int ImageRequestedCount, int ImageGeneratedCount, int ImageStoredCount,
    int ImageStorageFailedCount, bool IsRegeneration);
