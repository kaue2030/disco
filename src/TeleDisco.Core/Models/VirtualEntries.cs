using System.Text.Json.Serialization;

namespace TeleDisco.Core.Models;

public enum FileSyncState
{
    PendingUpload,
    Uploading,
    Synced,
    Error
}

/// <summary>
/// Metadados reservados para criptografia E2E (Fase 2). Permanece null na Fase 1.
/// </summary>
public sealed class EncryptionMetadata
{
    public string Algorithm { get; set; } = string.Empty;
    public string SaltBase64 { get; set; } = string.Empty;
    public string NonceBase64 { get; set; } = string.Empty;
    public long OriginalSize { get; set; }
}

public sealed class FileChunkRef
{
    public int Index { get; set; }
    public long ChannelId { get; set; }
    public int MessageId { get; set; }
    public long DocumentId { get; set; }
    public long AccessHash { get; set; }
    public string FileReferenceBase64 { get; set; } = string.Empty;
    public int DcId { get; set; }
    public long Offset { get; set; }
    public long Length { get; set; }
    public string? Sha256 { get; set; }

    [JsonIgnore]
    public byte[] FileReferenceBytes
    {
        get => string.IsNullOrEmpty(FileReferenceBase64)
            ? Array.Empty<byte>()
            : Convert.FromBase64String(FileReferenceBase64);
        set => FileReferenceBase64 = value is { Length: > 0 }
            ? Convert.ToBase64String(value)
            : string.Empty;
    }

    public FileChunkRef Clone() => new()
    {
        Index = Index,
        ChannelId = ChannelId,
        MessageId = MessageId,
        DocumentId = DocumentId,
        AccessHash = AccessHash,
        FileReferenceBase64 = FileReferenceBase64,
        DcId = DcId,
        Offset = Offset,
        Length = Length,
        Sha256 = Sha256
    };
}

public sealed class VirtualFolder
{
    public string Path { get; set; } = "/";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime ModifiedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Reservado para mapeamento Pasta -> Canal dedicado na Fase 2. Null na Fase 1.
    /// </summary>
    public long? LinkedChannelId { get; set; }

    public VirtualFolder Clone() => new()
    {
        Path = Path,
        CreatedUtc = CreatedUtc,
        ModifiedUtc = ModifiedUtc,
        LinkedChannelId = LinkedChannelId
    };
}

public sealed class VirtualFile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Path { get; set; } = string.Empty;
    public long Size { get; set; }
    public string ContentType { get; set; } = "application/octet-stream";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime ModifiedUtc { get; set; } = DateTime.UtcNow;
    public string ETag { get; set; } = Guid.NewGuid().ToString("N");
    public FileSyncState SyncState { get; set; } = FileSyncState.PendingUpload;
    public string? LocalStagingPath { get; set; }

    /// <summary>
    /// Reservado para criptografia E2E na Fase 2. Null na Fase 1.
    /// </summary>
    public EncryptionMetadata? Encryption { get; set; }

    public List<FileChunkRef> Chunks { get; set; } = new();

    public VirtualFile Clone() => new()
    {
        Id = Id,
        Path = Path,
        Size = Size,
        ContentType = ContentType,
        CreatedUtc = CreatedUtc,
        ModifiedUtc = ModifiedUtc,
        ETag = ETag,
        SyncState = SyncState,
        LocalStagingPath = LocalStagingPath,
        Encryption = Encryption is null
            ? null
            : new EncryptionMetadata
            {
                Algorithm = Encryption.Algorithm,
                SaltBase64 = Encryption.SaltBase64,
                NonceBase64 = Encryption.NonceBase64,
                OriginalSize = Encryption.OriginalSize
            },
        Chunks = Chunks.Select(c => c.Clone()).ToList()
    };
}

public sealed class TrashEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string OriginalPath { get; set; } = string.Empty;
    public DateTime DeletedAtUtc { get; set; } = DateTime.UtcNow;
    public bool IsFolder { get; set; }
    public VirtualFile? File { get; set; }
    public VirtualFolder? Folder { get; set; }
    public List<VirtualFile> ChildFiles { get; set; } = new();
    public List<VirtualFolder> ChildFolders { get; set; } = new();

    public TrashEntry Clone() => new()
    {
        Id = Id,
        OriginalPath = OriginalPath,
        DeletedAtUtc = DeletedAtUtc,
        IsFolder = IsFolder,
        File = File?.Clone(),
        Folder = Folder?.Clone(),
        ChildFiles = ChildFiles.Select(f => f.Clone()).ToList(),
        ChildFolders = ChildFolders.Select(f => f.Clone()).ToList()
    };
}
