using System.Collections.Concurrent;
using TeleDisco.Core.Models;
using TeleDisco.Core.Storage;

namespace TeleDisco.Tests.Fakes;

public sealed record DownloadCallRecord(long ChannelId, int MessageId, long Offset, int Length);

public sealed class FakeTelegramBackend : ITelegramBackend
{
    private sealed class StoredMessage
    {
        public required long ChannelId { get; init; }
        public required int MessageId { get; init; }
        public required long DocumentId { get; init; }
        public required long AccessHash { get; init; }
        public required byte[] Data { get; init; }
        public required string FileName { get; init; }
        public string? Caption { get; init; }
        public required DateTime DateUtc { get; init; }
        public byte[] ValidFileReference { get; set; } = [1, 2, 3, 4];
        public bool IsIndexSnapshot { get; init; }
    }

    private readonly ConcurrentDictionary<long, List<StoredMessage>> _channels = new();
    private readonly object _lock = new();
    private int _nextMessageId = 100;
    private long _nextDocumentId = 10_000;
    private int _currentUploads;
    private int _maxObservedUploads;

    public AuthState State { get; private set; } = AuthState.Authenticated;
    public TelegramAccountInfo? CurrentAccount { get; private set; } =
        new(123456, "Teste TeleDisco", "teledisco_test", "+55******1234", false);

    public event Action<AuthState>? AuthStateChanged;

    public TimeSpan UploadDelay { get; set; } = TimeSpan.Zero;
    public ConcurrentQueue<int> FloodWaitSecondsQueue { get; } = new();
    public ConcurrentDictionary<int, bool> ExpireFileRefOnceForMessages { get; } = new();
    public ConcurrentBag<DownloadCallRecord> DownloadCalls { get; } = new();
    public int RefreshFileReferenceCallCount => Volatile.Read(ref _refreshCount);
    public int MaxObservedConcurrentUploads => Volatile.Read(ref _maxObservedUploads);
    public int UploadCallCount => Volatile.Read(ref _uploadCount);
    public bool FailNextUpload { get; set; }

    private int _refreshCount;
    private int _uploadCount;

    public long SeedChannel(long channelId = 999_001)
    {
        _channels.GetOrAdd(channelId, _ => new List<StoredMessage>());
        return channelId;
    }

    public int SeedRawDocument(long channelId, string fileName, byte[] data, string? caption = null)
    {
        var list = _channels.GetOrAdd(channelId, _ => new List<StoredMessage>());
        lock (_lock)
        {
            var msgId = Interlocked.Increment(ref _nextMessageId);
            var docId = Interlocked.Increment(ref _nextDocumentId);
            list.Add(new StoredMessage
            {
                ChannelId = channelId,
                MessageId = msgId,
                DocumentId = docId,
                AccessHash = docId * 7,
                Data = (byte[])data.Clone(),
                FileName = fileName,
                Caption = caption,
                DateUtc = DateTime.UtcNow,
                ValidFileReference = BitConverter.GetBytes(msgId)
            });
            return msgId;
        }
    }

    public Task<bool> TryRestoreSessionAsync(int apiId, string apiHash, CancellationToken ct = default)
    {
        State = AuthState.Authenticated;
        AuthStateChanged?.Invoke(State);
        return Task.FromResult(true);
    }

    public Task<TelegramAccountInfo> LoginWithQrCodeAsync(
        int apiId,
        string apiHash,
        Action<string, DateTime> onQrUrlGenerated,
        Func<Task<string>>? twoFactorPasswordProvider = null,
        CancellationToken ct = default)
    {
        onQrUrlGenerated("tg://login?token=fake_token", DateTime.UtcNow.AddSeconds(30));
        State = AuthState.Authenticated;
        AuthStateChanged?.Invoke(State);
        return Task.FromResult(CurrentAccount!);
    }

    public Task<string> StartPhoneLoginAsync(int apiId, string apiHash, string phoneNumber, CancellationToken ct = default)
        => Task.FromResult("verification_code");

    public Task<string> SubmitLoginStepAsync(string value, CancellationToken ct = default)
    {
        State = AuthState.Authenticated;
        AuthStateChanged?.Invoke(State);
        return Task.FromResult("authenticated");
    }

    public Task LogoutAsync(CancellationToken ct = default)
    {
        State = AuthState.Disconnected;
        CurrentAccount = null;
        AuthStateChanged?.Invoke(State);
        return Task.CompletedTask;
    }

    public Task<long> EnsureStorageChannelAsync(string channelTitle, CancellationToken ct = default)
    {
        var id = SeedChannel(999_001);
        return Task.FromResult(id);
    }

    public async Task<UploadedTelegramFile> UploadChunkAsync(
        long channelId,
        Stream content,
        string fileName,
        string? caption,
        IProgress<long>? progress = null,
        CancellationToken ct = default)
    {
        var active = Interlocked.Increment(ref _currentUploads);
        UpdateMaxConcurrency(active);
        Interlocked.Increment(ref _uploadCount);

        try
        {
            if (FloodWaitSecondsQueue.TryDequeue(out var waitSeconds))
            {
                throw new TelegramFloodWaitException(waitSeconds);
            }

            if (FailNextUpload)
            {
                FailNextUpload = false;
                throw new IOException("Erro simulado de rede no upload.");
            }

            if (UploadDelay > TimeSpan.Zero)
            {
                await Task.Delay(UploadDelay, ct).ConfigureAwait(false);
            }

            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct).ConfigureAwait(false);
            var bytes = ms.ToArray();
            progress?.Report(bytes.Length);

            var list = _channels.GetOrAdd(channelId, _ => new List<StoredMessage>());
            StoredMessage stored;
            lock (_lock)
            {
                var msgId = Interlocked.Increment(ref _nextMessageId);
                var docId = Interlocked.Increment(ref _nextDocumentId);
                stored = new StoredMessage
                {
                    ChannelId = channelId,
                    MessageId = msgId,
                    DocumentId = docId,
                    AccessHash = docId * 13,
                    Data = bytes,
                    FileName = fileName,
                    Caption = caption,
                    DateUtc = DateTime.UtcNow,
                    ValidFileReference = BitConverter.GetBytes(msgId)
                };
                list.Add(stored);
            }

            return new UploadedTelegramFile(
                ChannelId: channelId,
                MessageId: stored.MessageId,
                DocumentId: stored.DocumentId,
                AccessHash: stored.AccessHash,
                FileReference: stored.ValidFileReference,
                DcId: 2,
                Size: bytes.Length,
                FileName: fileName);
        }
        finally
        {
            Interlocked.Decrement(ref _currentUploads);
        }
    }

    public Task<byte[]> DownloadChunkRangeAsync(
        FileChunkRef chunk,
        long offset,
        int length,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        DownloadCalls.Add(new DownloadCallRecord(chunk.ChannelId, chunk.MessageId, offset, length));

        if (ExpireFileRefOnceForMessages.TryRemove(chunk.MessageId, out var shouldExpire) && shouldExpire)
        {
            throw new TelegramFileReferenceExpiredException(chunk.ChannelId, chunk.MessageId);
        }

        if (!_channels.TryGetValue(chunk.ChannelId, out var list))
        {
            throw new FileNotFoundException($"Canal {chunk.ChannelId} não encontrado no Fake.");
        }

        StoredMessage? msg;
        lock (_lock)
        {
            msg = list.FirstOrDefault(m => m.MessageId == chunk.MessageId);
        }

        if (msg is null)
        {
            throw new FileNotFoundException($"Mensagem {chunk.MessageId} não encontrada no Fake.");
        }

        if (offset >= msg.Data.Length)
        {
            return Task.FromResult(Array.Empty<byte>());
        }

        var available = (int)Math.Min(length, msg.Data.Length - offset);
        var slice = new byte[available];
        Buffer.BlockCopy(msg.Data, (int)offset, slice, 0, available);
        return Task.FromResult(slice);
    }

    public Task<FileChunkRef> RefreshFileReferenceAsync(FileChunkRef chunk, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _refreshCount);
        var refreshed = chunk.Clone();
        refreshed.FileReferenceBytes = [9, 9, 9, (byte)(chunk.MessageId & 0xFF)];
        return Task.FromResult(refreshed);
    }

    public Task<int> PublishIndexSnapshotAsync(long channelId, byte[] gzipPayload, long revision, CancellationToken ct = default)
    {
        var list = _channels.GetOrAdd(channelId, _ => new List<StoredMessage>());
        lock (_lock)
        {
            var msgId = Interlocked.Increment(ref _nextMessageId);
            var docId = Interlocked.Increment(ref _nextDocumentId);
            list.Add(new StoredMessage
            {
                ChannelId = channelId,
                MessageId = msgId,
                DocumentId = docId,
                AccessHash = docId * 11,
                Data = (byte[])gzipPayload.Clone(),
                FileName = WTelegramBackend.IndexFileName,
                Caption = $"{WTelegramBackend.IndexCaptionPrefix}rev={revision}",
                DateUtc = DateTime.UtcNow,
                IsIndexSnapshot = true
            });
            return Task.FromResult(msgId);
        }
    }

    public Task<byte[]?> DownloadLatestIndexSnapshotAsync(long channelId, CancellationToken ct = default)
    {
        if (!_channels.TryGetValue(channelId, out var list))
        {
            return Task.FromResult<byte[]?>(null);
        }

        lock (_lock)
        {
            var latest = list.Where(m => m.IsIndexSnapshot).OrderByDescending(m => m.MessageId).FirstOrDefault();
            return Task.FromResult(latest is null ? null : (byte[])latest.Data.Clone());
        }
    }

    public Task<IReadOnlyList<ChannelFileHeader>> ScanChannelHistoryAsync(long channelId, CancellationToken ct = default)
    {
        if (!_channels.TryGetValue(channelId, out var list))
        {
            return Task.FromResult<IReadOnlyList<ChannelFileHeader>>(Array.Empty<ChannelFileHeader>());
        }

        lock (_lock)
        {
            IReadOnlyList<ChannelFileHeader> headers = list
                .Where(m => !m.IsIndexSnapshot)
                .Select(m => new ChannelFileHeader(
                    ChannelId: m.ChannelId,
                    MessageId: m.MessageId,
                    DocumentId: m.DocumentId,
                    AccessHash: m.AccessHash,
                    FileReference: m.ValidFileReference,
                    DcId: 2,
                    Size: m.Data.Length,
                    FileName: m.FileName,
                    Caption: m.Caption,
                    DateUtc: m.DateUtc))
                .ToList();

            return Task.FromResult(headers);
        }
    }

    private void UpdateMaxConcurrency(int current)
    {
        while (true)
        {
            var snapshot = Volatile.Read(ref _maxObservedUploads);
            if (current <= snapshot)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _maxObservedUploads, current, snapshot) == snapshot)
            {
                return;
            }
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
