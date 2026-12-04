using TeleDisco.Core.Models;
using TeleDisco.Core.Storage;
using TeleDisco.Tests.Fakes;
using Xunit;

namespace TeleDisco.Tests;

public sealed class ChunkedStreamServiceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "TeleDiscoTests_" + Guid.NewGuid().ToString("N"));

    public ChunkedStreamServiceTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task UploadAndRead_SingleChunk_ReturnsExactBytes()
    {
        var backend = new FakeTelegramBackend();
        var channelId = backend.SeedChannel();
        await using var repo = new IndexRepository(Path.Combine(_tempDir, "index.json"), backend);
        await repo.LoadLocalAsync();

        var service = new ChunkedStreamService(backend, repo, defaultChunkSizeBytes: 1_000_000);
        var payload = CreateDeterministicBytes(120_000);
        var staging = Path.Combine(_tempDir, "single.bin");
        await File.WriteAllBytesAsync(staging, payload);

        var file = await repo.UpsertPendingFileAsync("/single.bin", payload.Length, staging);
        var chunks = await service.UploadFileInChunksAsync(channelId, file.Path, file.Id, staging);
        await repo.MarkFileSyncedAsync(file.Id, chunks);

        Assert.Single(chunks);
        Assert.Equal(0, chunks[0].Offset);
        Assert.Equal(payload.Length, chunks[0].Length);

        var synced = await repo.GetFileAsync("/single.bin");
        var readBack = await service.ReadRangeBytesAsync(synced!, 0, payload.Length - 1);
        Assert.Equal(payload, readBack);
    }

    [Fact]
    public async Task Upload_ExactChunkBoundary_ProducesExactChunkCount()
    {
        var backend = new FakeTelegramBackend();
        var channelId = backend.SeedChannel();
        await using var repo = new IndexRepository(Path.Combine(_tempDir, "index.json"), backend);
        await repo.LoadLocalAsync();

        const long chunkSize = 600_000;
        var service = new ChunkedStreamService(backend, repo, defaultChunkSizeBytes: chunkSize);
        var payload = CreateDeterministicBytes((int)(chunkSize * 2));
        var staging = Path.Combine(_tempDir, "exact.bin");
        await File.WriteAllBytesAsync(staging, payload);

        var file = await repo.UpsertPendingFileAsync("/exact.bin", payload.Length, staging);
        var chunks = await service.UploadFileInChunksAsync(channelId, file.Path, file.Id, staging);

        Assert.Equal(2, chunks.Count);
        Assert.Equal(0, chunks[0].Offset);
        Assert.Equal(chunkSize, chunks[0].Length);
        Assert.Equal(chunkSize, chunks[1].Offset);
        Assert.Equal(chunkSize, chunks[1].Length);
    }

    [Fact]
    public async Task MultiChunk_RangesStartMiddleEndCrossChunkAndUnaligned_SliceExactlyAndAlignBackendCalls()
    {
        var backend = new FakeTelegramBackend();
        var channelId = backend.SeedChannel();
        await using var repo = new IndexRepository(Path.Combine(_tempDir, "index.json"), backend);
        await repo.LoadLocalAsync();

        // 3 chunks de 700 KiB + 4º chunk parcial (~2.3 MiB total) para testar alinhamento 512 KiB e cruzamento
        const long chunkSize = 700 * 1024;
        var totalSize = (int)(chunkSize * 3 + 123_456);
        var payload = CreateDeterministicBytes(totalSize);
        var staging = Path.Combine(_tempDir, "multi.bin");
        await File.WriteAllBytesAsync(staging, payload);

        var service = new ChunkedStreamService(backend, repo, defaultChunkSizeBytes: chunkSize);
        var file = await repo.UpsertPendingFileAsync("/multi.bin", payload.Length, staging);
        var chunks = await service.UploadFileInChunksAsync(channelId, file.Path, file.Id, staging);
        await repo.MarkFileSyncedAsync(file.Id, chunks);

        Assert.Equal(4, chunks.Count);
        var synced = (await repo.GetFileAsync("/multi.bin"))!;

        // 1. Início não alinhado
        var startSlice = await service.ReadRangeBytesAsync(synced, 0, 1234);
        Assert.Equal(payload[..1235], startSlice);

        // 2. Meio com offset não alinhado (ex.: 524288 + 37 = 524325)
        var midStart = 524_288 + 37;
        var midEnd = midStart + 4099;
        var midSlice = await service.ReadRangeBytesAsync(synced, midStart, midEnd);
        Assert.Equal(payload[midStart..(midEnd + 1)], midSlice);

        // 3. Range cruzando chunk 0 -> chunk 1 -> chunk 2
        var crossStart = (int)chunkSize - 5000;
        var crossEnd = (int)(chunkSize * 2) + 7777;
        var crossSlice = await service.ReadRangeBytesAsync(synced, crossStart, crossEnd);
        Assert.Equal(payload[crossStart..(crossEnd + 1)], crossSlice);

        // 4. Fim exato do arquivo
        var endStart = totalSize - 512;
        var endSlice = await service.ReadRangeBytesAsync(synced, endStart, totalSize - 1);
        Assert.Equal(payload[endStart..], endSlice);

        // 5. Intervalo inválido -> ArgumentOutOfRangeException
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            service.ReadRangeBytesAsync(synced, totalSize, totalSize + 10));

        // 6. Valida invariante MTProto: TODAS as chamadas ao backend tiveram offset múltiplo de 512 KiB e limit = 512 KiB
        Assert.NotEmpty(backend.DownloadCalls);
        foreach (var call in backend.DownloadCalls)
        {
            Assert.Equal(0, call.Offset % ChunkedStreamService.BackendAlignmentBytes);
            Assert.Equal(ChunkedStreamService.BackendAlignmentBytes, call.Length);
        }
    }

    [Fact]
    public async Task ReadRange_OnFileReferenceExpired_RefreshesReferenceAndRetriesSuccessfully()
    {
        var backend = new FakeTelegramBackend();
        var channelId = backend.SeedChannel();
        await using var repo = new IndexRepository(Path.Combine(_tempDir, "index.json"), backend);
        await repo.LoadLocalAsync();

        var payload = CreateDeterministicBytes(64_000);
        var staging = Path.Combine(_tempDir, "retry.bin");
        await File.WriteAllBytesAsync(staging, payload);

        var service = new ChunkedStreamService(backend, repo, defaultChunkSizeBytes: 500_000);
        var file = await repo.UpsertPendingFileAsync("/retry.bin", payload.Length, staging);
        var chunks = await service.UploadFileInChunksAsync(channelId, file.Path, file.Id, staging);
        await repo.MarkFileSyncedAsync(file.Id, chunks);

        // Simula FILE_REFERENCE_EXPIRED na primeira leitura do chunk
        backend.ExpireFileRefOnceForMessages[chunks[0].MessageId] = true;

        var synced = (await repo.GetFileAsync("/retry.bin"))!;
        var result = await service.ReadRangeBytesAsync(synced, 100, 999);

        Assert.Equal(payload[100..1000], result);
        Assert.Equal(1, backend.RefreshFileReferenceCallCount);

        // Confirma que a nova referência foi persistida no índice
        var updated = (await repo.GetFileAsync("/retry.bin"))!;
        Assert.NotEqual(chunks[0].FileReferenceBase64, updated.Chunks[0].FileReferenceBase64);
    }

    private static byte[] CreateDeterministicBytes(int length)
    {
        var data = new byte[length];
        for (var i = 0; i < length; i++)
        {
            data[i] = (byte)((i * 31 + 17) % 251);
        }

        return data;
    }
}
