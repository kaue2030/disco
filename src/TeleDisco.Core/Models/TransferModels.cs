namespace TeleDisco.Core.Models;

public enum TransferDirection
{
    Upload,
    Download
}

public enum TransferStatus
{
    Queued,
    InProgress,
    PausedFloodWait,
    Completed,
    Failed,
    Cancelled
}

public sealed class TransferJob
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string FileId { get; set; } = string.Empty;
    public string VirtualPath { get; set; } = string.Empty;
    public string LocalStagingPath { get; set; } = string.Empty;
    public TransferDirection Direction { get; set; } = TransferDirection.Upload;
    public long TotalBytes { get; set; }
    public long TransferredBytes { get; set; }
    public TransferStatus Status { get; set; } = TransferStatus.Queued;
    public string? ErrorMessage { get; set; }
    public int CurrentChunkIndex { get; set; }
    public int TotalChunks { get; set; } = 1;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public double ProgressPercent => TotalBytes <= 0
        ? (Status == TransferStatus.Completed ? 100.0 : 0.0)
        : Math.Clamp((double)TransferredBytes / TotalBytes * 100.0, 0.0, 100.0);

    public TransferJob Clone() => new()
    {
        Id = Id,
        FileId = FileId,
        VirtualPath = VirtualPath,
        LocalStagingPath = LocalStagingPath,
        Direction = Direction,
        TotalBytes = TotalBytes,
        TransferredBytes = TransferredBytes,
        Status = Status,
        ErrorMessage = ErrorMessage,
        CurrentChunkIndex = CurrentChunkIndex,
        TotalChunks = TotalChunks,
        CreatedAtUtc = CreatedAtUtc,
        UpdatedAtUtc = UpdatedAtUtc
    };
}

public sealed record QueueSnapshot(
    bool IsPaused,
    DateTime? FloodWaitUntilUtc,
    int ActiveCount,
    int QueuedCount,
    int CompletedCount,
    int FailedCount,
    IReadOnlyList<TransferJob> Jobs);
