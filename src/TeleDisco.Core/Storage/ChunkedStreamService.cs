using System.Security.Cryptography;
using TeleDisco.Core.Config;
using TeleDisco.Core.Models;

namespace TeleDisco.Core.Storage;

public sealed record UploadChunkProgress(
    int CurrentChunkIndex,
    int TotalChunks,
    long UploadedBytesTotal,
    long TotalFileBytes);

public sealed class ChunkedStreamService
{
    public const int BackendAlignmentBytes = 512 * 1024; // 524_288 bytes (512 KiB)

    private readonly ITelegramBackend _backend;
    private readonly IndexRepository _indexRepository;
    private readonly ITeleDiscoLogger _logger;
    private readonly long _defaultChunkSizeBytes;

    public ChunkedStreamService(
        ITelegramBackend backend,
        IndexRepository indexRepository,
        ITeleDiscoLogger? logger = null,
        long defaultChunkSizeBytes = AppSettings.DefaultChunkSizeBytes)
    {
        _backend = backend;
        _indexRepository = indexRepository;
        _logger = logger ?? new FileTeleDiscoLogger();
        _defaultChunkSizeBytes = defaultChunkSizeBytes > 0
            ? defaultChunkSizeBytes
            : AppSettings.DefaultChunkSizeBytes;
    }

    public async Task<List<FileChunkRef>> UploadFileInChunksAsync(
        long channelId,
        string virtualPath,
        string fileId,
        string localStagingPath,
        long? chunkSizeOverride = null,
        IProgress<UploadChunkProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(localStagingPath))
        {
            throw new FileNotFoundException("Arquivo de staging não encontrado.", localStagingPath);
        }

        var chunkSize = chunkSizeOverride is > 0 ? chunkSizeOverride.Value : _defaultChunkSizeBytes;
        var fileInfo = new FileInfo(localStagingPath);
        var totalSize = fileInfo.Length;

        if (totalSize == 0)
        {
            // Telegram não permite upload de documento com 0 bytes: mantemos metadado com 0 chunks.
            progress?.Report(new UploadChunkProgress(0, 0, 0, 0));
            return new List<FileChunkRef>();
        }

        var totalChunks = (int)((totalSize + chunkSize - 1) / chunkSize);
        var baseName = IndexRepository.GetName(virtualPath);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = fileId;
        }

        var chunks = new List<FileChunkRef>(totalChunks);

        await using var fs = new FileStream(
            localStagingPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 128 * 1024,
            useAsync: true);

        long completedBytes = 0;

        for (var i = 0; i < totalChunks; i++)
        {
            ct.ThrowIfCancellationRequested();

            var chunkOffset = i * chunkSize;
            var chunkLength = Math.Min(chunkSize, totalSize - chunkOffset);

            var chunkFileName = totalChunks == 1
                ? baseName
                : $"{baseName}.part{i + 1:D3}of{totalChunks:D3}";

            var safeCaptionPath = virtualPath.Length > 750 ? virtualPath[..750] : virtualPath;
            var caption = $"TD1|id={fileId}|idx={i}|tot={totalChunks}|off={chunkOffset}|len={chunkLength}|path={safeCaptionPath}";

            var sha256 = ComputeRangeSha256(fs, chunkOffset, chunkLength);
            fs.Position = chunkOffset;

            using var boundedStream = new BoundedReadOnlyStream(fs, chunkOffset, chunkLength);
            var chunkIndex = i;
            var bytesBeforeChunk = completedBytes;

            var chunkProgress = new Progress<long>(uploadedInChunk =>
            {
                var clamped = Math.Min(uploadedInChunk, chunkLength);
                progress?.Report(new UploadChunkProgress(
                    chunkIndex,
                    totalChunks,
                    bytesBeforeChunk + clamped,
                    totalSize));
            });

            var uploaded = await _backend.UploadChunkAsync(
                channelId,
                boundedStream,
                chunkFileName,
                caption,
                chunkProgress,
                ct).ConfigureAwait(false);

            chunks.Add(new FileChunkRef
            {
                Index = i,
                ChannelId = uploaded.ChannelId,
                MessageId = uploaded.MessageId,
                DocumentId = uploaded.DocumentId,
                AccessHash = uploaded.AccessHash,
                FileReferenceBytes = uploaded.FileReference,
                DcId = uploaded.DcId,
                Offset = chunkOffset,
                Length = chunkLength,
                Sha256 = sha256
            });

            completedBytes += chunkLength;
            progress?.Report(new UploadChunkProgress(i, totalChunks, completedBytes, totalSize));
        }

        return chunks;
    }

    public async Task CopyRangeToStreamAsync(
        VirtualFile file,
        long rangeStart,
        long rangeEndInclusive,
        Stream destination,
        CancellationToken ct = default)
    {
        if (file.Size == 0)
        {
            return;
        }

        if (rangeStart < 0 || rangeEndInclusive < rangeStart || rangeEndInclusive >= file.Size)
        {
            throw new ArgumentOutOfRangeException(nameof(rangeStart), $"Intervalo [{rangeStart}-{rangeEndInclusive}] inválido para arquivo de {file.Size} bytes.");
        }

        var remaining = rangeEndInclusive - rangeStart + 1;

        // Se ainda estiver em staging local (PendingUpload/Uploading), serve diretamente do disco local
        if (file.SyncState != FileSyncState.Synced &&
            !string.IsNullOrWhiteSpace(file.LocalStagingPath) &&
            File.Exists(file.LocalStagingPath))
        {
            await CopyFromLocalFileRangeAsync(file.LocalStagingPath, rangeStart, remaining, destination, ct).ConfigureAwait(false);
            return;
        }

        var orderedChunks = file.Chunks.OrderBy(c => c.Offset).ToList();
        if (orderedChunks.Count == 0)
        {
            throw new InvalidOperationException($"Arquivo '{file.Path}' não possui chunks disponíveis para leitura.");
        }

        foreach (var chunk in orderedChunks)
        {
            ct.ThrowIfCancellationRequested();

            var chunkStart = chunk.Offset;
            var chunkEndInclusive = chunk.Offset + chunk.Length - 1;

            if (chunkEndInclusive < rangeStart)
            {
                continue;
            }

            if (chunkStart > rangeEndInclusive)
            {
                break;
            }

            var intersectStart = Math.Max(rangeStart, chunkStart);
            var intersectEndInclusive = Math.Min(rangeEndInclusive, chunkEndInclusive);

            var localStart = intersectStart - chunkStart;
            var localLength = intersectEndInclusive - intersectStart + 1;

            await ReadAlignedFromChunkAsync(file.Id, chunk, localStart, localLength, destination, ct).ConfigureAwait(false);
        }
    }

    public async Task<byte[]> ReadRangeBytesAsync(
        VirtualFile file,
        long rangeStart,
        long rangeEndInclusive,
        CancellationToken ct = default)
    {
        if (file.Size == 0)
        {
            return Array.Empty<byte>();
        }

        var totalToRead = checked((int)(rangeEndInclusive - rangeStart + 1));
        await using var ms = new MemoryStream(totalToRead);
        await CopyRangeToStreamAsync(file, rangeStart, rangeEndInclusive, ms, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    private async Task ReadAlignedFromChunkAsync(
        string fileId,
        FileChunkRef chunk,
        long localStart,
        long localLength,
        Stream destination,
        CancellationToken ct)
    {
        var activeChunk = chunk;
        var targetEnd = localStart + localLength;
        var currentBlockOffset = (localStart / BackendAlignmentBytes) * BackendAlignmentBytes;

        while (currentBlockOffset < targetEnd)
        {
            ct.ThrowIfCancellationRequested();

            byte[] blockBytes;
            try
            {
                blockBytes = await _backend.DownloadChunkRangeAsync(
                    activeChunk,
                    currentBlockOffset,
                    BackendAlignmentBytes,
                    ct).ConfigureAwait(false);
            }
            catch (TelegramFileReferenceExpiredException)
            {
                _logger.Warn("ChunkedStreamService", $"FILE_REFERENCE_EXPIRED ao ler chunk {activeChunk.Index} (msg={activeChunk.MessageId}). Renovando referência e tentando novamente...");
                activeChunk = await _backend.RefreshFileReferenceAsync(activeChunk, ct).ConfigureAwait(false);
                await _indexRepository.UpdateChunkRefAsync(fileId, activeChunk, ct).ConfigureAwait(false);

                blockBytes = await _backend.DownloadChunkRangeAsync(
                    activeChunk,
                    currentBlockOffset,
                    BackendAlignmentBytes,
                    ct).ConfigureAwait(false);
            }

            if (blockBytes.Length == 0)
            {
                break;
            }

            var blockStart = currentBlockOffset;
            var blockEnd = currentBlockOffset + blockBytes.Length;

            var sliceStart = Math.Max(localStart, blockStart);
            var sliceEnd = Math.Min(targetEnd, blockEnd);

            if (sliceEnd > sliceStart)
            {
                var srcOffset = (int)(sliceStart - blockStart);
                var count = (int)(sliceEnd - sliceStart);
                await destination.WriteAsync(blockBytes.AsMemory(srcOffset, count), ct).ConfigureAwait(false);
            }

            if (blockBytes.Length < BackendAlignmentBytes)
            {
                break;
            }

            currentBlockOffset += BackendAlignmentBytes;
        }
    }

    private static async Task CopyFromLocalFileRangeAsync(
        string path,
        long offset,
        long length,
        Stream destination,
        CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, useAsync: true);
        fs.Position = offset;
        var buffer = new byte[64 * 1024];
        var remaining = length;

        while (remaining > 0)
        {
            var toRead = (int)Math.Min(buffer.Length, remaining);
            var read = await fs.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            remaining -= read;
        }
    }

    private static string ComputeRangeSha256(Stream stream, long offset, long length)
    {
        stream.Position = offset;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        var remaining = length;
        while (remaining > 0)
        {
            var toRead = (int)Math.Min(buffer.Length, remaining);
            var read = stream.Read(buffer, 0, toRead);
            if (read <= 0)
            {
                break;
            }

            sha.AppendData(buffer, 0, read);
            remaining -= read;
        }

        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>
    /// Visão somente leitura de uma fatia exata de um Stream pai, sem copiar dados para RAM.
    /// </summary>
    private sealed class BoundedReadOnlyStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _startOffset;
        private readonly long _length;
        private long _position;

        public BoundedReadOnlyStream(Stream inner, long startOffset, long length)
        {
            _inner = inner;
            _startOffset = startOffset;
            _length = length;
            _position = 0;
        }

        public override bool CanRead => true;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _length;

        public override long Position
        {
            get => _position;
            set
            {
                if (value < 0 || value > _length)
                {
                    throw new ArgumentOutOfRangeException(nameof(value));
                }

                _position = value;
                _inner.Position = _startOffset + _position;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var remaining = _length - _position;
            if (remaining <= 0)
            {
                return 0;
            }

            var toRead = (int)Math.Min(count, remaining);
            if (_inner.Position != _startOffset + _position)
            {
                _inner.Position = _startOffset + _position;
            }

            var read = _inner.Read(buffer, offset, toRead);
            _position += read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var remaining = _length - _position;
            if (remaining <= 0)
            {
                return 0;
            }

            var toRead = (int)Math.Min(buffer.Length, remaining);
            if (_inner.Position != _startOffset + _position)
            {
                _inner.Position = _startOffset + _position;
            }

            var read = await _inner.ReadAsync(buffer[..toRead], cancellationToken).ConfigureAwait(false);
            _position += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };

            Position = target;
            return _position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
