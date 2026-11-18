namespace AI.TeachingAssistant.Domain.Entities;

public enum StoredImageStatus
{
    Pending = 0,
    Ready = 1,
}

/// <summary>Ownership and lifecycle metadata for a locally stored image.</summary>
public sealed class StoredImageRecord : BaseEntity
{
    public string FileName { get; set; } = string.Empty;
    public int TeacherId { get; set; }
    public int LessonId { get; set; }
    public int TeachingPackageId { get; set; }
    public StoredImageStatus Status { get; set; } = StoredImageStatus.Pending;
}
