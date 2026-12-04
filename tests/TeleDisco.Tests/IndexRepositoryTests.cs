using TeleDisco.Core.Models;
using TeleDisco.Core.Storage;
using TeleDisco.Tests.Fakes;
using Xunit;

namespace TeleDisco.Tests;

public sealed class IndexRepositoryTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "TeleDiscoIndexTests_" + Guid.NewGuid().ToString("N"));

    public IndexRepositoryTests()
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
    [InlineData("/../segredo.txt")]
    [InlineData("/docs/../../etc/passwd")]
    [InlineData("/docs\\sub\\a.txt")]
    [InlineData("/docs/./a.txt")]
    [InlineData("/docs/bad\0name.txt")]
    [InlineData("")]
    public void NormalizePath_BlocksPathTraversalBackslashAndControlChars(string invalidPath)
    {
        Assert.Throws<ArgumentException>(() => IndexRepository.NormalizePath(invalidPath));
    }

    [Fact]
    public async Task CrudMoveCopyTrashRestorePurge_AndAtomicPersistence_WorkEndToEnd()
    {
        var indexPath = Path.Combine(_tempDir, "index.json");
        await using var repo = new IndexRepository(indexPath);
        await repo.LoadLocalAsync();

        await repo.CreateFolderAsync("/Docs");
        await repo.CreateFolderAsync("/Backup");

        var file = await repo.UpsertPendingFileAsync("/Docs/relatorio.pdf", 2048, Path.Combine(_tempDir, "stage.bin"));
        await repo.MarkFileSyncedAsync(file.Id, [new FileChunkRef { Index = 0, MessageId = 10, Offset = 0, Length = 2048 }]);

        var statsAfterAdd = await repo.GetStatsAsync();
        Assert.Equal(1, statsAfterAdd.FileCount);
        Assert.Equal(2, statsAfterAdd.FolderCount);
        Assert.True(statsAfterAdd.Revision >= 4);

        // Copy O(1)
        await repo.CopyAsync("/Docs/relatorio.pdf", "/Backup/relatorio_copia.pdf");
        var copied = await repo.GetFileAsync("/Backup/relatorio_copia.pdf");
        Assert.NotNull(copied);
        Assert.NotEqual(file.Id, copied!.Id);
        Assert.Single(copied.Chunks);

        // Move O(1) de pasta inteira com filhos
        await repo.MoveAsync("/Docs", "/Documentos");
        Assert.Null(await repo.GetFolderAsync("/Docs"));
        Assert.NotNull(await repo.GetFileAsync("/Documentos/relatorio.pdf"));

        // Soft-delete para Lixeira
        var trashEntry = await repo.DeleteToTrashAsync("/Documentos/relatorio.pdf");
        Assert.Null(await repo.GetFileAsync("/Documentos/relatorio.pdf"));
        var trashList = await repo.ListTrashAsync();
        Assert.Single(trashList);
        Assert.Equal("/Documentos/relatorio.pdf", trashList[0].OriginalPath);

        // Restore da Lixeira
        var restoredPath = await repo.RestoreFromTrashAsync(trashEntry.Id);
        Assert.Equal("/Documentos/relatorio.pdf", restoredPath);
        Assert.NotNull(await repo.GetFileAsync("/Documentos/relatorio.pdf"));
        Assert.Empty(await repo.ListTrashAsync());

        // Delete + Purge
        var trash2 = await repo.DeleteToTrashAsync("/Backup/relatorio_copia.pdf");
        await repo.PurgeTrashEntryAsync(trash2.Id);
        Assert.Empty(await repo.ListTrashAsync());

        // Persistência atômica: recarrega em nova instância do repositório e valida ausência de .tmp residual
        Assert.False(File.Exists(indexPath + ".tmp"));
        await using var repoReloaded = new IndexRepository(indexPath);
        await repoReloaded.LoadLocalAsync();
        Assert.NotNull(await repoReloaded.GetFileAsync("/Documentos/relatorio.pdf"));
        Assert.Equal((await repo.GetStatsAsync()).Revision, (await repoReloaded.GetStatsAsync()).Revision);
    }

    [Fact]
    public async Task RebuildFromChannelAsync_ReconstructsMultiChunkAndStandaloneFiles()
    {
        var backend = new FakeTelegramBackend();
        var channelId = backend.SeedChannel(777_001);

        // Simula 1 arquivo dividido em 2 chunks com caption TD1 + 1 arquivo solto enviado direto ao canal
        backend.SeedRawDocument(
            channelId,
            "video.mp4.part001of002",
            new byte[1000],
            "TD1|id=abc123|idx=0|tot=2|off=0|len=1000|path=/Videos/ferias.mp4");
        backend.SeedRawDocument(
            channelId,
            "video.mp4.part002of002",
            new byte[500],
            "TD1|id=abc123|idx=1|tot=2|off=1000|len=500|path=/Videos/ferias.mp4");
        backend.SeedRawDocument(
            channelId,
            "nota.txt",
            new byte[120],
            caption: null);

        await using var repo = new IndexRepository(Path.Combine(_tempDir, "rebuild.json"), backend);
        await repo.LoadLocalAsync();

        var count = await repo.RebuildFromChannelAsync(channelId);
        Assert.Equal(2, count);

        var video = await repo.GetFileAsync("/Videos/ferias.mp4");
        Assert.NotNull(video);
        Assert.Equal(1500, video!.Size);
        Assert.Equal(2, video.Chunks.Count);
        Assert.Equal(0, video.Chunks[0].Offset);
        Assert.Equal(1000, video.Chunks[1].Offset);

        var recovered = await repo.GetFileAsync("/Recuperados/nota.txt");
        Assert.NotNull(recovered);
        Assert.Equal(120, recovered!.Size);
    }

    [Fact]
    public async Task RebuildFromChannelAsync_DeduplicatesDuplicateChunksAndMarksMissingPartsAsError()
    {
        var backend = new FakeTelegramBackend();
        var channelId = backend.SeedChannel(888_001);

        // Arquivo 1: chunk 0 duplicado (mensagem antiga + mensagem mais recente) + chunk 1 completo
        var oldChunk0Msg = backend.SeedRawDocument(
            channelId,
            "dup.bin.part001of002",
            new byte[300],
            "TD1|id=dup1|idx=0|tot=2|off=0|len=300|path=/Dados/dup.bin");
        var newerChunk0Msg = backend.SeedRawDocument(
            channelId,
            "dup.bin.part001of002",
            new byte[400],
            "TD1|id=dup1|idx=0|tot=2|off=0|len=400|path=/Dados/dup.bin");
        backend.SeedRawDocument(
            channelId,
            "dup.bin.part002of002",
            new byte[250],
            "TD1|id=dup1|idx=1|tot=2|off=400|len=250|path=/Dados/dup.bin");

        // Arquivo 2: falta chunk 1 de 2 (incompleto -> deve ficar SyncState.Error)
        backend.SeedRawDocument(
            channelId,
            "incompleto.bin.part001of002",
            new byte[500],
            "TD1|id=inc1|idx=0|tot=2|off=0|len=500|path=/Dados/incompleto.bin");

        await using var repo = new IndexRepository(Path.Combine(_tempDir, "rebuild_edge.json"), backend);
        await repo.LoadLocalAsync();

        var count = await repo.RebuildFromChannelAsync(channelId);
        Assert.Equal(2, count);

        var dup = await repo.GetFileAsync("/Dados/dup.bin");
        Assert.NotNull(dup);
        Assert.Equal(FileSyncState.Synced, dup!.SyncState);
        Assert.Equal(2, dup.Chunks.Count);
        Assert.Equal(newerChunk0Msg, dup.Chunks[0].MessageId);
        Assert.NotEqual(oldChunk0Msg, dup.Chunks[0].MessageId);
        Assert.Equal(650, dup.Size);

        var incomplete = await repo.GetFileAsync("/Dados/incompleto.bin");
        Assert.NotNull(incomplete);
        Assert.Equal(FileSyncState.Error, incomplete!.SyncState);
        Assert.Single(incomplete.Chunks);
    }

    [Fact]
    public async Task UpsertPendingFileAsync_OverwriteCleansUpObsoleteStagingFile()
    {
        await using var repo = new IndexRepository(Path.Combine(_tempDir, "overwrite.json"));
        await repo.LoadLocalAsync();

        var oldStaging = Path.Combine(_tempDir, "old.staging");
        var newStaging = Path.Combine(_tempDir, "new.staging");
        await File.WriteAllBytesAsync(oldStaging, new byte[128]);
        await File.WriteAllBytesAsync(newStaging, new byte[256]);

        await repo.UpsertPendingFileAsync("/doc.bin", 128, oldStaging);
        Assert.True(File.Exists(oldStaging));

        await repo.UpsertPendingFileAsync("/doc.bin", 256, newStaging);
        Assert.False(File.Exists(oldStaging));
        Assert.True(File.Exists(newStaging));
    }

    [Fact]
    public async Task GetRootFolderSummariesAsync_CountsFilesRecursivelyPerRootFolder()
    {
        await using var repo = new IndexRepository(Path.Combine(_tempDir, "summaries.json"));
        await repo.LoadLocalAsync();

        await repo.CreateFolderAsync("/Fotos");
        await repo.CreateFolderAsync("/Fotos/2026");
        await repo.CreateFolderAsync("/Documentos");

        await repo.UpsertPendingFileAsync("/Fotos/a.jpg", 10, Path.Combine(_tempDir, "s1"));
        await repo.UpsertPendingFileAsync("/Fotos/2026/b.jpg", 20, Path.Combine(_tempDir, "s2"));
        await repo.UpsertPendingFileAsync("/Documentos/cv.pdf", 30, Path.Combine(_tempDir, "s3"));

        var summaries = await repo.GetRootFolderSummariesAsync();
        Assert.Equal(2, summaries.Count);

        var docs = summaries.Single(s => s.Name == "Documentos");
        var fotos = summaries.Single(s => s.Name == "Fotos");
        Assert.Equal(1, docs.FileCount);
        Assert.Equal(2, fotos.FileCount);
    }
}
