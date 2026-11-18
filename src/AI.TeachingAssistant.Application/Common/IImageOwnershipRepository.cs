namespace AI.TeachingAssistant.Application.Common;

public sealed record ImageOwnership(int TeacherId, int LessonId, int PackageId, bool Ready);

public interface IImageOwnershipRepository
{
    Task<bool> HasLessonOwnershipAsync(int teacherId, int lessonId, int packageId, CancellationToken ct);
    Task RegisterPendingAsync(string fileName, int teacherId, int lessonId, int packageId, CancellationToken ct);
    Task MarkReadyAsync(string fileName, CancellationToken ct);
    Task<ImageOwnership?> GetAsync(string fileName, CancellationToken ct);
}
