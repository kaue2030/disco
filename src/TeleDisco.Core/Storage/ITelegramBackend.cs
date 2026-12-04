using TeleDisco.Core.Models;

namespace TeleDisco.Core.Storage;

public sealed class TelegramFloodWaitException : Exception
{
    public int Seconds { get; }

    public TelegramFloodWaitException(int seconds, string? message = null, Exception? inner = null)
        : base(message ?? $"Telegram solicitou espera (FLOOD_WAIT) de {seconds}s.", inner)
    {
        Seconds = Math.Max(1, seconds);
    }
}

public sealed class TelegramFileReferenceExpiredException : Exception
{
    public long ChannelId { get; }
    public int MessageId { get; }

    public TelegramFileReferenceExpiredException(long channelId, int messageId, string? message = null, Exception? inner = null)
        : base(message ?? $"FILE_REFERENCE_EXPIRED para canal {channelId}, mensagem {messageId}.", inner)
    {
        ChannelId = channelId;
        MessageId = messageId;
    }
}

public interface ITelegramBackend : IAsyncDisposable
{
    AuthState State { get; }
    TelegramAccountInfo? CurrentAccount { get; }

    event Action<AuthState>? AuthStateChanged;

    Task<bool> TryRestoreSessionAsync(int apiId, string apiHash, CancellationToken ct = default);

    Task<TelegramAccountInfo> LoginWithQrCodeAsync(
        int apiId,
        string apiHash,
        Action<string, DateTime> onQrUrlGenerated,
        Func<Task<string>>? twoFactorPasswordProvider = null,
        CancellationToken ct = default);

    Task<string> StartPhoneLoginAsync(int apiId, string apiHash, string phoneNumber, CancellationToken ct = default);

    Task<string> SubmitLoginStepAsync(string value, CancellationToken ct = default);

    Task LogoutAsync(CancellationToken ct = default);

    Task<long> EnsureStorageChannelAsync(string channelTitle, CancellationToken ct = default);

    Task<UploadedTelegramFile> UploadChunkAsync(
        long channelId,
        Stream content,
        string fileName,
        string? caption,
        IProgress<long>? progress = null,
        CancellationToken ct = default);

    Task<byte[]> DownloadChunkRangeAsync(
        FileChunkRef chunk,
        long offset,
        int length,
        CancellationToken ct = default);

    Task<FileChunkRef> RefreshFileReferenceAsync(FileChunkRef chunk, CancellationToken ct = default);

    Task<int> PublishIndexSnapshotAsync(
        long channelId,
        byte[] gzipPayload,
        long revision,
        CancellationToken ct = default);

    Task<byte[]?> DownloadLatestIndexSnapshotAsync(long channelId, CancellationToken ct = default);

    Task<IReadOnlyList<ChannelFileHeader>> ScanChannelHistoryAsync(long channelId, CancellationToken ct = default);
}
