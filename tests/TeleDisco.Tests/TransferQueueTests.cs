using TeleDisco.Core.Models;
using TeleDisco.Core.Storage;
using TeleDisco.Tests.Fakes;
using Xunit;

namespace TeleDisco.Tests;

public sealed class TransferQueueTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "TeleDiscoQueueTests_" + Guid.NewGuid().ToString("N"));

    public TransferQueueTests()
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

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Queue_RespectsMaxConcurrencyLimit(int maxConcurrency)
    {
        var backend = new FakeTelegramBackend
        {
            UploadDelay = TimeSpan.FromMilliseconds(80)
        };
        var channelId = backend.SeedChannel();
        await using var repo = new IndexRepository(Path.Combine(_tempDir, $"index_{maxConcurrency}.json"), backend);
        await repo.LoadLocalAsync();
        await repo.SetPrimaryChannelAsync(channelId);

        var chunkService = new ChunkedStreamService(backend, repo);
        await using var queue = new TransferQueue(chunkService, repo, maxConcurrency: maxConcurrency);
        queue.Start();

        for (var i = 0; i < 4; i++)
        {
            var stage = Path.Combine(_tempDir, $"f_{maxConcurrency}_{i}.stage");
            await File.WriteAllBytesAsync(stage, new byte[1024]);
            var vf = await repo.UpsertPendingFileAsync($"/arq_{i}.bin", 1024, stage);
            queue.EnqueueUpload(vf);
        }

        await queue.WaitUntilIdleAsync(TimeSpan.FromSeconds(10));

        Assert.True(backend.MaxObservedConcurrentUploads <= maxConcurrency);
        if (maxConcurrency == 2)
        {
            Assert.Equal(2, backend.MaxObservedConcurrentUploads);
        }

        var snap = queue.GetSnapshot();
        Assert.Equal(4, snap.CompletedCount);
        Assert.Equal(0, snap.FailedCount);
    }

    [Fact]
    public async Task Queue_OnFloodWait_BackoffsGloballyWithoutLosingJob()
    {
        var backend = new FakeTelegramBackend();
        var channelId = backend.SeedChannel();
        backend.FloodWaitSecondsQueue.Enqueue(5); // Simula FLOOD_WAIT_5 na primeira tentativa

        await using var repo = new IndexRepository(Path.Combine(_tempDir, "flood.json"), backend);
        await repo.LoadLocalAsync();
        await repo.SetPrimaryChannelAsync(channelId);

        var recordedDelays = new List<TimeSpan>();
        var chunkService = new ChunkedStreamService(backend, repo);
        await using var queue = new TransferQueue(
            chunkService,
            repo,
            maxConcurrency: 1,
            floodWaitExtraBuffer: TimeSpan.FromSeconds(2),
            delayAsync: (span, _) =>
            {
                recordedDelays.Add(span);
                return Task.CompletedTask;
            });

        var stage = Path.Combine(_tempDir, "flood.stage");
        await File.WriteAllBytesAsync(stage, new byte[2048]);
        var vf = await repo.UpsertPendingFileAsync("/importante.bin", 2048, stage);
        queue.EnqueueUpload(vf);

        await queue.WaitUntilIdleAsync(TimeSpan.FromSeconds(5));

        // Deve ter registrado espera de ~7s (5s + 2s de margem) e concluído na 2ª tentativa
        Assert.Single(recordedDelays);
        Assert.True(recordedDelays[0].TotalSeconds >= 6.0 && recordedDelays[0].TotalSeconds <= 8.0);
        Assert.Equal(2, backend.UploadCallCount);

        var synced = await repo.GetFileAsync("/importante.bin");
        Assert.NotNull(synced);
        Assert.Equal(FileSyncState.Synced, synced!.SyncState);
        Assert.False(File.Exists(stage)); // Staging deletado após Synced
    }

    [Fact]
    public async Task Queue_KeepsStagingOnFailure_AndDeletesStagingOnlyAfterSynced()
    {
        var backend = new FakeTelegramBackend { FailNextUpload = true };
        var channelId = backend.SeedChannel();

        await using var repo = new IndexRepository(Path.Combine(_tempDir, "staging.json"), backend);
        await repo.LoadLocalAsync();
        await repo.SetPrimaryChannelAsync(channelId);

        var chunkService = new ChunkedStreamService(backend, repo);
        await using var queue = new TransferQueue(chunkService, repo, maxConcurrency: 1);

        var stageFail = Path.Combine(_tempDir, "fail.stage");
        await File.WriteAllBytesAsync(stageFail, new byte[512]);
        var failFile = await repo.UpsertPendingFileAsync("/falha.bin", 512, stageFail);
        queue.EnqueueUpload(failFile);

        await queue.WaitUntilIdleAsync(TimeSpan.FromSeconds(5));

        // Falhou -> staging DEVE continuar existindo para não haver perda de dados
        Assert.True(File.Exists(stageFail));
        var failedMeta = await repo.GetFileAsync("/falha.bin");
        Assert.Equal(FileSyncState.Error, failedMeta!.SyncState);

        // Novo upload bem-sucedido -> staging DEVE ser removido após Synced
        var stageOk = Path.Combine(_tempDir, "ok.stage");
        await File.WriteAllBytesAsync(stageOk, new byte[512]);
        var okFile = await repo.UpsertPendingFileAsync("/sucesso.bin", 512, stageOk);
        queue.EnqueueUpload(okFile);

        await queue.WaitUntilIdleAsync(TimeSpan.FromSeconds(5));

        Assert.False(File.Exists(stageOk));
        var syncedMeta = await repo.GetFileAsync("/sucesso.bin");
        Assert.Equal(FileSyncState.Synced, syncedMeta!.SyncState);
    }

    [Fact]
    public async Task Queue_Enqueue2000Jobs_GetSnapshotIsBoundedAndFastWithoutQuadraticExplosion()
    {
        var backend = new FakeTelegramBackend();
        var channelId = backend.SeedChannel();
        await using var repo = new IndexRepository(Path.Combine(_tempDir, "scale.json"), backend);
        await repo.LoadLocalAsync();
        await repo.SetPrimaryChannelAsync(channelId);

        var chunkService = new ChunkedStreamService(backend, repo);
        await using var queue = new TransferQueue(chunkService, repo, maxConcurrency: 1);

        var uiNotifications = 0;
        queue.QueueUpdated += _ => Interlocked.Increment(ref uiNotifications);
        queue.Pause();

        var sw = System.Diagnostics.Stopwatch.StartNew();

        for (var i = 0; i < 2000; i++)
        {
            var vf = new VirtualFile
            {
                Id = $"id_{i}",
                Path = $"/lote/arq_{i:D5}.txt",
                Size = 128,
                SyncState = FileSyncState.PendingUpload,
                LocalStagingPath = Path.Combine(_tempDir, $"s_{i}.stage")
            };
            queue.EnqueueUpload(vf);
        }

        var snapshot = queue.GetSnapshot();
        sw.Stop();

        Assert.Equal(2000, snapshot.QueuedCount);
        Assert.True(snapshot.Jobs.Count <= TransferQueue.DefaultMaxVisibleJobs);
        Assert.Equal(40, snapshot.Jobs.Count);
        // Garante que não houve explosão O(N²) nem 2000 notificações síncronas à UI
        Assert.True(sw.ElapsedMilliseconds < 500, $"Enfileirar 2000 jobs + GetSnapshot demorou {sw.ElapsedMilliseconds} ms (limite 500 ms).");
        Assert.True(uiNotifications < 50, $"Throttling falhou: disparou {uiNotifications} notificações para 2000 enfileiramentos.");
    }
}
