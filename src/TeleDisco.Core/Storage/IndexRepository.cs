using System.IO.Compression;
using System.Text;
using System.Text.Json;
using TeleDisco.Core.Config;
using TeleDisco.Core.Models;

namespace TeleDisco.Core.Storage;

public sealed record IndexStats(
    int FolderCount,
    int FileCount,
    int TrashCount,
    long TotalBytes,
    long Revision,
    DateTime UpdatedAtUtc);

public sealed record CopyResult(
    bool ExistedAtDestination,
    IReadOnlyList<VirtualFile> ClonedPendingFiles);

public sealed record RootFolderSummary(
    string Name,
    string Path,
    int FileCount);

public sealed class IndexRepository : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _indexFilePath;
    private readonly ITelegramBackend? _backend;
    private readonly ITeleDiscoLogger _logger;
    private readonly TimeSpan _syncDebounce;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _debounceLock = new();

    private VirtualIndex _index = VirtualIndex.CreateEmpty();
    private CancellationTokenSource? _debounceCts;
    private long _lastPublishedRevision = -1;
    private bool _disposed;

    public event Action<IndexStats>? IndexChanged;

    public IndexRepository(
        string indexFilePath,
        ITelegramBackend? backend = null,
        ITeleDiscoLogger? logger = null,
        TimeSpan? syncDebounce = null)
    {
        _indexFilePath = indexFilePath;
        _backend = backend;
        _logger = logger ?? new FileTeleDiscoLogger();
        _syncDebounce = syncDebounce ?? TimeSpan.FromSeconds(45);
    }

    public static string NormalizePath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw new ArgumentException("Caminho não pode ser vazio.", nameof(rawPath));
        }

        if (rawPath.Contains('\\'))
        {
            throw new ArgumentException("Caractere '\\' não é permitido em caminhos virtuais.", nameof(rawPath));
        }

        foreach (var ch in rawPath)
        {
            if (ch < 0x20 || ch == 0x7F)
            {
                throw new ArgumentException("Caracteres de controle não são permitidos em caminhos virtuais.", nameof(rawPath));
            }
        }

        var trimmed = rawPath.Trim();
        if (!trimmed.StartsWith('/'))
        {
            trimmed = "/" + trimmed;
        }

        var segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (seg == "." || seg == "..")
            {
                throw new ArgumentException("Sequência de path traversal ('.' ou '..') bloqueada.", nameof(rawPath));
            }

            if (string.IsNullOrWhiteSpace(seg))
            {
                throw new ArgumentException("Segmento de caminho inválido.", nameof(rawPath));
            }
        }

        return segments.Length == 0 ? "/" : "/" + string.Join('/', segments);
    }

    public static string GetParentPath(string normalizedPath)
    {
        if (normalizedPath == "/")
        {
            return "/";
        }

        var lastSlash = normalizedPath.LastIndexOf('/');
        return lastSlash <= 0 ? "/" : normalizedPath[..lastSlash];
    }

    public static string GetName(string normalizedPath)
    {
        if (normalizedPath == "/")
        {
            return string.Empty;
        }

        var lastSlash = normalizedPath.LastIndexOf('/');
        return lastSlash < 0 ? normalizedPath : normalizedPath[(lastSlash + 1)..];
    }

    public async Task LoadLocalAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_indexFilePath))
            {
                _index = VirtualIndex.CreateEmpty();
                PersistLocalAtomicLocked();
                return;
            }

            await using var fs = new FileStream(_indexFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
            var loaded = await JsonSerializer.DeserializeAsync<VirtualIndex>(fs, JsonOptions, ct).ConfigureAwait(false);
            if (loaded is null)
            {
                _index = VirtualIndex.CreateEmpty();
            }
            else
            {
                _index = NormalizeIndexDictionaries(loaded);
            }

            EnsureRootFolderLocked();
            NotifyChangedLocked();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetPrimaryChannelAsync(long channelId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_index.PrimaryChannelId != channelId)
            {
                _index.PrimaryChannelId = channelId;
                PersistLocalAtomicLocked();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<long> GetPrimaryChannelIdAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return _index.PrimaryChannelId;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IndexStats> GetStatsAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return BuildStatsLocked();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<VirtualFolder?> GetFolderAsync(string rawPath, CancellationToken ct = default)
    {
        var path = NormalizePath(rawPath);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return _index.Folders.TryGetValue(path, out var folder) ? folder.Clone() : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<VirtualFile?> GetFileAsync(string rawPath, CancellationToken ct = default)
    {
        var path = NormalizePath(rawPath);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return _index.Files.TryGetValue(path, out var file) ? file.Clone() : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<VirtualFile?> GetFileByIdAsync(string fileId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var found = _index.Files.Values.FirstOrDefault(f => string.Equals(f.Id, fileId, StringComparison.Ordinal));
            return found?.Clone();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<(IReadOnlyList<VirtualFolder> Folders, IReadOnlyList<VirtualFile> Files)> ListChildrenAsync(
        string rawFolderPath,
        CancellationToken ct = default)
    {
        var folderPath = NormalizePath(rawFolderPath);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_index.Folders.ContainsKey(folderPath))
            {
                throw new DirectoryNotFoundException($"Pasta não encontrada: {folderPath}");
            }

            var childFolders = _index.Folders.Values
                .Where(f => f.Path != "/" && string.Equals(GetParentPath(f.Path), folderPath, StringComparison.OrdinalIgnoreCase))
                .Select(f => f.Clone())
                .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var childFiles = _index.Files.Values
                .Where(f => string.Equals(GetParentPath(f.Path), folderPath, StringComparison.OrdinalIgnoreCase))
                .Select(f => f.Clone())
                .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return (childFolders, childFiles);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<RootFolderSummary>> GetRootFolderSummariesAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var rootFolders = _index.Folders.Values
                .Where(f => f.Path != "/" && string.Equals(GetParentPath(f.Path), "/", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var result = new List<RootFolderSummary>(rootFolders.Count + 1);
            foreach (var rf in rootFolders)
            {
                var prefix = rf.Path + "/";
                var count = _index.Files.Values.Count(file =>
                    file.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                result.Add(new RootFolderSummary(GetName(rf.Path), rf.Path, count));
            }

            var rootLooseCount = _index.Files.Values.Count(file =>
                string.Equals(GetParentPath(file.Path), "/", StringComparison.OrdinalIgnoreCase));
            if (rootLooseCount > 0)
            {
                result.Insert(0, new RootFolderSummary("Raiz (/)", "/", rootLooseCount));
            }

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<VirtualFolder> CreateFolderAsync(string rawPath, CancellationToken ct = default)
    {
        var path = NormalizePath(rawPath);
        if (path == "/")
        {
            throw new InvalidOperationException("A pasta raiz '/' já existe.");
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var parent = GetParentPath(path);
            if (!_index.Folders.ContainsKey(parent))
            {
                throw new DirectoryNotFoundException($"Pasta pai não encontrada: {parent}");
            }

            if (_index.Folders.ContainsKey(path) || _index.Files.ContainsKey(path))
            {
                throw new IOException($"Já existe um item em '{path}'.");
            }

            var now = DateTime.UtcNow;
            var folder = new VirtualFolder
            {
                Path = path,
                CreatedUtc = now,
                ModifiedUtc = now
            };

            _index.Folders[path] = folder;
            TouchParentLocked(parent, now);
            CommitMutationLocked();
            return folder.Clone();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<VirtualFile> UpsertPendingFileAsync(
        string rawPath,
        long size,
        string localStagingPath,
        string? contentType = null,
        CancellationToken ct = default)
    {
        var path = NormalizePath(rawPath);
        if (path == "/")
        {
            throw new InvalidOperationException("Não é possível gravar arquivo na raiz '/'.");
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var parent = GetParentPath(path);
            if (!_index.Folders.ContainsKey(parent))
            {
                throw new DirectoryNotFoundException($"Pasta pai não encontrada: {parent}");
            }

            if (_index.Folders.ContainsKey(path))
            {
                throw new IOException($"Já existe uma pasta em '{path}'.");
            }

            var now = DateTime.UtcNow;
            var hasExisting = _index.Files.TryGetValue(path, out var existing);
            string? obsoleteStagingToDelete = null;

            if (hasExisting &&
                existing is not null &&
                !string.IsNullOrWhiteSpace(existing.LocalStagingPath) &&
                !string.Equals(existing.LocalStagingPath, localStagingPath, StringComparison.OrdinalIgnoreCase) &&
                existing.SyncState != FileSyncState.Uploading)
            {
                var referencedElsewhere = _index.Files.Values.Any(f =>
                    !ReferenceEquals(f, existing) &&
                    string.Equals(f.LocalStagingPath, existing.LocalStagingPath, StringComparison.OrdinalIgnoreCase));
                if (!referencedElsewhere)
                {
                    obsoleteStagingToDelete = existing.LocalStagingPath;
                }
            }

            var file = new VirtualFile
            {
                Id = Guid.NewGuid().ToString("N"),
                Path = path,
                Size = size,
                ContentType = string.IsNullOrWhiteSpace(contentType) ? GuessContentType(path) : contentType,
                CreatedUtc = hasExisting && existing is not null ? existing.CreatedUtc : now,
                ModifiedUtc = now,
                ETag = Guid.NewGuid().ToString("N"),
                SyncState = FileSyncState.PendingUpload,
                LocalStagingPath = localStagingPath,
                Encryption = null,
                Chunks = new List<FileChunkRef>()
            };

            _index.Files[path] = file;
            TouchParentLocked(parent, now);
            CommitMutationLocked();

            if (!string.IsNullOrWhiteSpace(obsoleteStagingToDelete))
            {
                TryDeleteFileQuiet(obsoleteStagingToDelete);
            }

            return file.Clone();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task MarkFileUploadingAsync(string fileId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var file = _index.Files.Values.FirstOrDefault(f => string.Equals(f.Id, fileId, StringComparison.Ordinal));
            if (file is null)
            {
                return;
            }

            file.SyncState = FileSyncState.Uploading;
            PersistLocalAtomicLocked();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string?> MarkFileSyncedAsync(
        string fileId,
        List<FileChunkRef> chunks,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var file = _index.Files.Values.FirstOrDefault(f => string.Equals(f.Id, fileId, StringComparison.Ordinal));
            if (file is null)
            {
                return null;
            }

            var stagingPath = file.LocalStagingPath;
            file.Chunks = chunks.Select(c => c.Clone()).ToList();
            file.SyncState = FileSyncState.Synced;
            file.LocalStagingPath = null;
            file.ModifiedUtc = DateTime.UtcNow;
            file.ETag = Guid.NewGuid().ToString("N");

            CommitMutationLocked();
            return stagingPath;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task MarkFileErrorAsync(string fileId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var file = _index.Files.Values.FirstOrDefault(f => string.Equals(f.Id, fileId, StringComparison.Ordinal));
            if (file is null)
            {
                return;
            }

            file.SyncState = FileSyncState.Error;
            PersistLocalAtomicLocked();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpdateChunkRefAsync(string fileId, FileChunkRef refreshedChunk, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var file = _index.Files.Values.FirstOrDefault(f => string.Equals(f.Id, fileId, StringComparison.Ordinal));
            if (file is null)
            {
                return;
            }

            var idx = file.Chunks.FindIndex(c => c.Index == refreshedChunk.Index);
            if (idx >= 0)
            {
                file.Chunks[idx] = refreshedChunk.Clone();
                PersistLocalAtomicLocked();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<VirtualFile>> GetPendingUploadsAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return _index.Files.Values
                .Where(f => f.SyncState is FileSyncState.PendingUpload or FileSyncState.Uploading)
                .Select(f => f.Clone())
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> MoveAsync(string rawSourcePath, string rawDestPath, bool overwrite = true, CancellationToken ct = default)
    {
        var src = NormalizePath(rawSourcePath);
        var dst = NormalizePath(rawDestPath);

        if (src == "/" || dst == "/")
        {
            throw new InvalidOperationException("Não é possível mover a pasta raiz.");
        }

        if (string.Equals(src, dst, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (dst.StartsWith(src + "/", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Não é possível mover uma pasta para dentro de si mesma.");
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dstParent = GetParentPath(dst);
            if (!_index.Folders.ContainsKey(dstParent))
            {
                throw new DirectoryNotFoundException($"Pasta destino pai não existe: {dstParent}");
            }

            var existedAtDest = _index.Files.ContainsKey(dst) || _index.Folders.ContainsKey(dst);
            if (existedAtDest && !overwrite)
            {
                throw new IOException($"Destino '{dst}' já existe.");
            }

            var now = DateTime.UtcNow;

            if (_index.Files.TryGetValue(src, out var file))
            {
                if (existedAtDest)
                {
                    RemoveTargetQuietLocked(dst);
                }

                _index.Files.Remove(src);
                file.Path = dst;
                file.ModifiedUtc = now;
                _index.Files[dst] = file;

                TouchParentLocked(GetParentPath(src), now);
                TouchParentLocked(dstParent, now);
                CommitMutationLocked();
                return existedAtDest;
            }

            if (_index.Folders.TryGetValue(src, out var folder))
            {
                if (existedAtDest)
                {
                    RemoveTargetQuietLocked(dst);
                }

                var prefix = src + "/";
                var affectedFolders = _index.Folders
                    .Where(kv => string.Equals(kv.Key, src, StringComparison.OrdinalIgnoreCase) ||
                                 kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .Select(kv => kv.Value)
                    .ToList();

                var affectedFiles = _index.Files
                    .Where(kv => kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .Select(kv => kv.Value)
                    .ToList();

                foreach (var f in affectedFolders)
                {
                    _index.Folders.Remove(f.Path);
                }

                foreach (var f in affectedFiles)
                {
                    _index.Files.Remove(f.Path);
                }

                foreach (var f in affectedFolders)
                {
                    var newPath = string.Equals(f.Path, src, StringComparison.OrdinalIgnoreCase)
                        ? dst
                        : dst + f.Path[src.Length..];
                    f.Path = newPath;
                    f.ModifiedUtc = now;
                    _index.Folders[newPath] = f;
                }

                foreach (var f in affectedFiles)
                {
                    var newPath = dst + f.Path[src.Length..];
                    f.Path = newPath;
                    f.ModifiedUtc = now;
                    _index.Files[newPath] = f;
                }

                TouchParentLocked(GetParentPath(src), now);
                TouchParentLocked(dstParent, now);
                CommitMutationLocked();
                return existedAtDest;
            }

            throw new FileNotFoundException($"Origem não encontrada: {src}");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> CopyAsync(string rawSourcePath, string rawDestPath, bool overwrite = true, CancellationToken ct = default)
    {
        var result = await CopyDetailedAsync(rawSourcePath, rawDestPath, overwrite, stagingDirectory: null, ct).ConfigureAwait(false);
        return result.ExistedAtDestination;
    }

    public async Task<CopyResult> CopyDetailedAsync(
        string rawSourcePath,
        string rawDestPath,
        bool overwrite = true,
        string? stagingDirectory = null,
        CancellationToken ct = default)
    {
        var src = NormalizePath(rawSourcePath);
        var dst = NormalizePath(rawDestPath);

        if (src == "/" || dst == "/")
        {
            throw new InvalidOperationException("Não é possível copiar a pasta raiz.");
        }

        if (string.Equals(src, dst, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Origem e destino não podem ser iguais.");
        }

        if (dst.StartsWith(src + "/", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Não é possível copiar uma pasta para dentro de si mesma.");
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dstParent = GetParentPath(dst);
            if (!_index.Folders.ContainsKey(dstParent))
            {
                throw new DirectoryNotFoundException($"Pasta destino pai não existe: {dstParent}");
            }

            var existedAtDest = _index.Files.ContainsKey(dst) || _index.Folders.ContainsKey(dst);
            if (existedAtDest && !overwrite)
            {
                throw new IOException($"Destino '{dst}' já existe.");
            }

            var now = DateTime.UtcNow;
            var clonedPendingFiles = new List<VirtualFile>();

            if (_index.Files.TryGetValue(src, out var file))
            {
                if (existedAtDest)
                {
                    RemoveTargetQuietLocked(dst);
                }

                var clone = CloneFileForCopy(file, dst, now, stagingDirectory, out var needsUpload);
                _index.Files[dst] = clone;
                if (needsUpload)
                {
                    clonedPendingFiles.Add(clone.Clone());
                }

                TouchParentLocked(dstParent, now);
                CommitMutationLocked();
                return new CopyResult(existedAtDest, clonedPendingFiles);
            }

            if (_index.Folders.TryGetValue(src, out _))
            {
                if (existedAtDest)
                {
                    RemoveTargetQuietLocked(dst);
                }

                var prefix = src + "/";
                var sourceFolders = _index.Folders.Values
                    .Where(f => string.Equals(f.Path, src, StringComparison.OrdinalIgnoreCase) ||
                                f.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                var sourceFiles = _index.Files.Values
                    .Where(f => f.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                foreach (var sf in sourceFolders)
                {
                    var newPath = string.Equals(sf.Path, src, StringComparison.OrdinalIgnoreCase)
                        ? dst
                        : dst + sf.Path[src.Length..];
                    var clone = sf.Clone();
                    clone.Path = newPath;
                    clone.CreatedUtc = now;
                    clone.ModifiedUtc = now;
                    _index.Folders[newPath] = clone;
                }

                foreach (var sf in sourceFiles)
                {
                    var newPath = dst + sf.Path[src.Length..];
                    var clone = CloneFileForCopy(sf, newPath, now, stagingDirectory, out var needsUpload);
                    _index.Files[newPath] = clone;
                    if (needsUpload)
                    {
                        clonedPendingFiles.Add(clone.Clone());
                    }
                }

                TouchParentLocked(dstParent, now);
                CommitMutationLocked();
                return new CopyResult(existedAtDest, clonedPendingFiles);
            }

            throw new FileNotFoundException($"Origem não encontrada: {src}");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<TrashEntry> DeleteToTrashAsync(string rawPath, CancellationToken ct = default)
    {
        var path = NormalizePath(rawPath);
        if (path == "/")
        {
            throw new InvalidOperationException("Não é possível excluir a pasta raiz '/'.");
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = DateTime.UtcNow;

            if (_index.Files.TryGetValue(path, out var file))
            {
                _index.Files.Remove(path);
                var entry = new TrashEntry
                {
                    Id = Guid.NewGuid().ToString("N"),
                    OriginalPath = path,
                    DeletedAtUtc = now,
                    IsFolder = false,
                    File = file.Clone()
                };
                _index.Trash.Add(entry);
                TouchParentLocked(GetParentPath(path), now);
                CommitMutationLocked();
                return entry.Clone();
            }

            if (_index.Folders.TryGetValue(path, out var folder))
            {
                var prefix = path + "/";
                var childFolders = _index.Folders.Values
                    .Where(f => f.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .Select(f => f.Clone())
                    .ToList();
                var childFiles = _index.Files.Values
                    .Where(f => f.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .Select(f => f.Clone())
                    .ToList();

                _index.Folders.Remove(path);
                foreach (var cf in childFolders)
                {
                    _index.Folders.Remove(cf.Path);
                }

                foreach (var cf in childFiles)
                {
                    _index.Files.Remove(cf.Path);
                }

                var entry = new TrashEntry
                {
                    Id = Guid.NewGuid().ToString("N"),
                    OriginalPath = path,
                    DeletedAtUtc = now,
                    IsFolder = true,
                    Folder = folder.Clone(),
                    ChildFolders = childFolders,
                    ChildFiles = childFiles
                };

                _index.Trash.Add(entry);
                TouchParentLocked(GetParentPath(path), now);
                CommitMutationLocked();
                return entry.Clone();
            }

            throw new FileNotFoundException($"Item não encontrado para exclusão: {path}");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<TrashEntry>> ListTrashAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return _index.Trash
                .OrderByDescending(t => t.DeletedAtUtc)
                .Select(t => t.Clone())
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> RestoreFromTrashAsync(string trashId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var idx = _index.Trash.FindIndex(t => string.Equals(t.Id, trashId, StringComparison.Ordinal));
            if (idx < 0)
            {
                throw new KeyNotFoundException($"Item na lixeira não encontrado: {trashId}");
            }

            var entry = _index.Trash[idx];
            var now = DateTime.UtcNow;

            EnsureParentHierarchyLocked(GetParentPath(entry.OriginalPath), now);

            var targetPath = ResolveAvailableRestorePathLocked(entry.OriginalPath);

            if (!entry.IsFolder && entry.File is not null)
            {
                var restored = entry.File.Clone();
                restored.Path = targetPath;
                restored.ModifiedUtc = now;
                _index.Files[targetPath] = restored;
            }
            else if (entry.IsFolder && entry.Folder is not null)
            {
                var restoredFolder = entry.Folder.Clone();
                restoredFolder.Path = targetPath;
                restoredFolder.ModifiedUtc = now;
                _index.Folders[targetPath] = restoredFolder;

                foreach (var cf in entry.ChildFolders)
                {
                    var rel = cf.Path[entry.OriginalPath.Length..];
                    var newChildPath = targetPath + rel;
                    var clone = cf.Clone();
                    clone.Path = newChildPath;
                    _index.Folders[newChildPath] = clone;
                }

                foreach (var cf in entry.ChildFiles)
                {
                    var rel = cf.Path[entry.OriginalPath.Length..];
                    var newChildPath = targetPath + rel;
                    var clone = cf.Clone();
                    clone.Path = newChildPath;
                    _index.Files[newChildPath] = clone;
                }
            }

            _index.Trash.RemoveAt(idx);
            CommitMutationLocked();
            return targetPath;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task PurgeTrashEntryAsync(string trashId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var removed = _index.Trash.RemoveAll(t => string.Equals(t.Id, trashId, StringComparison.Ordinal));
            if (removed > 0)
            {
                CommitMutationLocked();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task EmptyTrashAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_index.Trash.Count > 0)
            {
                _index.Trash.Clear();
                CommitMutationLocked();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SyncNowAsync(CancellationToken ct = default)
    {
        if (_backend is null || _backend.State != AuthState.Authenticated)
        {
            return;
        }

        byte[] payload;
        long channelId;
        long revision;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            channelId = _index.PrimaryChannelId;
            revision = _index.Revision;
            if (channelId == 0 || revision == Interlocked.Read(ref _lastPublishedRevision))
            {
                return;
            }

            payload = CompressIndex(_index);
        }
        finally
        {
            _gate.Release();
        }

        await _backend.PublishIndexSnapshotAsync(channelId, payload, revision, ct).ConfigureAwait(false);
        Interlocked.Exchange(ref _lastPublishedRevision, revision);
        _logger.Info("IndexRepository", $"Snapshot do índice (rev={revision}, {payload.Length} bytes GZip) publicado no canal {channelId}.");
    }

    public async Task<bool> SyncFromRemoteAsync(long channelId, CancellationToken ct = default)
    {
        if (_backend is null)
        {
            return false;
        }

        var gzBytes = await _backend.DownloadLatestIndexSnapshotAsync(channelId, ct).ConfigureAwait(false);
        if (gzBytes is null || gzBytes.Length == 0)
        {
            await SetPrimaryChannelAsync(channelId, ct).ConfigureAwait(false);
            return false;
        }

        var remote = DecompressIndex(gzBytes);
        if (remote is null)
        {
            return false;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            remote = NormalizeIndexDictionaries(remote);
            remote.PrimaryChannelId = channelId;

            if (remote.Revision > _index.Revision || (_index.Files.Count == 0 && remote.Files.Count > 0))
            {
                _index = remote;
                Interlocked.Exchange(ref _lastPublishedRevision, _index.Revision);
                EnsureRootFolderLocked();
                PersistLocalAtomicLocked();
                NotifyChangedLocked();
                _logger.Info("IndexRepository", $"Índice remoto adotado (rev={_index.Revision}, arquivos={_index.Files.Count}).");
                return true;
            }

            if (_index.PrimaryChannelId == 0)
            {
                _index.PrimaryChannelId = channelId;
                PersistLocalAtomicLocked();
            }

            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> RebuildFromChannelAsync(long channelId, CancellationToken ct = default)
    {
        if (_backend is null)
        {
            throw new InvalidOperationException("Backend Telegram não configurado para reconstrução.");
        }

        var headers = await _backend.ScanChannelHistoryAsync(channelId, ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var rebuilt = VirtualIndex.CreateEmpty(channelId);
            rebuilt.Revision = _index.Revision + 1;
            var now = DateTime.UtcNow;

            var multiChunkGroups = new Dictionary<string, (string Path, int TotalChunks, List<(FileChunkRef Chunk, DateTime DateUtc)> Parts)>(StringComparer.Ordinal);
            var standaloneFiles = new List<(string Path, ChannelFileHeader Header)>();

            foreach (var h in headers.OrderBy(x => x.MessageId))
            {
                if (TryParseTeleDiscoCaption(h.Caption, out var meta))
                {
                    var safePath = TryNormalizeOrFallback(meta.VirtualPath, h.FileName, h.MessageId);
                    var key = $"{meta.FileId}|{safePath}";
                    if (!multiChunkGroups.TryGetValue(key, out var group))
                    {
                        group = (safePath, meta.TotalChunks, new List<(FileChunkRef, DateTime)>());
                        multiChunkGroups[key] = group;
                    }

                    group.Parts.Add((new FileChunkRef
                    {
                        Index = meta.ChunkIndex,
                        ChannelId = h.ChannelId,
                        MessageId = h.MessageId,
                        DocumentId = h.DocumentId,
                        AccessHash = h.AccessHash,
                        FileReferenceBytes = h.FileReference,
                        DcId = h.DcId,
                        Offset = meta.Offset,
                        Length = h.Size
                    }, h.DateUtc));
                }
                else
                {
                    var recoveredPath = TryNormalizeOrFallback($"/Recuperados/{h.FileName}", h.FileName, h.MessageId);
                    standaloneFiles.Add((recoveredPath, h));
                }
            }

            foreach (var (_, group) in multiChunkGroups)
            {
                // Deduplica chunks com mesmo índice mantendo a mensagem mais recente (maior MessageId)
                var dedupedParts = group.Parts
                    .GroupBy(p => p.Chunk.Index)
                    .Select(g => g.OrderByDescending(x => x.Chunk.MessageId).First())
                    .OrderBy(p => p.Chunk.Index)
                    .ToList();

                var orderedChunks = dedupedParts.Select(p => p.Chunk).ToList();

                var isComplete = group.TotalChunks > 0 &&
                                 orderedChunks.Count == group.TotalChunks &&
                                 Enumerable.Range(0, group.TotalChunks).All(i => orderedChunks[i].Index == i);

                // Recalcula offsets contíguos caso haja divergência
                long runningOffset = 0;
                foreach (var c in orderedChunks)
                {
                    c.Offset = runningOffset;
                    runningOffset += c.Length;
                }

                var finalPath = EnsureUniquePathIn(rebuilt, group.Path);
                EnsureParentHierarchyIn(rebuilt, GetParentPath(finalPath), now);

                if (!isComplete)
                {
                    _logger.Warn("IndexRepository",
                        $"Arquivo '{finalPath}' reconstruído com partes faltantes ({orderedChunks.Count}/{group.TotalChunks}). Marcado como Error.");
                }

                var dateUtc = dedupedParts.Max(p => p.DateUtc);
                rebuilt.Files[finalPath] = new VirtualFile
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Path = finalPath,
                    Size = runningOffset,
                    ContentType = GuessContentType(finalPath),
                    CreatedUtc = dateUtc,
                    ModifiedUtc = dateUtc,
                    ETag = Guid.NewGuid().ToString("N"),
                    SyncState = isComplete ? FileSyncState.Synced : FileSyncState.Error,
                    Chunks = orderedChunks
                };
            }

            foreach (var (rawRecoveredPath, h) in standaloneFiles)
            {
                var finalPath = EnsureUniquePathIn(rebuilt, rawRecoveredPath);
                EnsureParentHierarchyIn(rebuilt, GetParentPath(finalPath), now);

                rebuilt.Files[finalPath] = new VirtualFile
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Path = finalPath,
                    Size = h.Size,
                    ContentType = GuessContentType(finalPath),
                    CreatedUtc = h.DateUtc,
                    ModifiedUtc = h.DateUtc,
                    ETag = Guid.NewGuid().ToString("N"),
                    SyncState = FileSyncState.Synced,
                    Chunks =
                    [
                        new FileChunkRef
                        {
                            Index = 0,
                            ChannelId = h.ChannelId,
                            MessageId = h.MessageId,
                            DocumentId = h.DocumentId,
                            AccessHash = h.AccessHash,
                            FileReferenceBytes = h.FileReference,
                            DcId = h.DcId,
                            Offset = 0,
                            Length = h.Size
                        }
                    ]
                };
            }

            rebuilt.UpdatedAtUtc = DateTime.UtcNow;
            _index = rebuilt;
            EnsureRootFolderLocked();
            PersistLocalAtomicLocked();
            NotifyChangedLocked();
            ScheduleRemoteSync();

            _logger.Info("IndexRepository", $"Reconstrução concluída: {_index.Files.Count} arquivo(s) recuperado(s) do canal {channelId}.");
            return _index.Files.Count;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static byte[] CompressIndex(VirtualIndex index)
    {
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(index, CompactJsonOptions);
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(jsonBytes, 0, jsonBytes.Length);
        }

        return output.ToArray();
    }

    public static VirtualIndex? DecompressIndex(byte[] gzipBytes)
    {
        using var input = new MemoryStream(gzipBytes, writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        return JsonSerializer.Deserialize<VirtualIndex>(gzip, CompactJsonOptions);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_debounceLock)
        {
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = null;
        }

        _gate.Dispose();
        await Task.CompletedTask;
    }

    private void CommitMutationLocked()
    {
        _index.Revision++;
        _index.UpdatedAtUtc = DateTime.UtcNow;
        PersistLocalAtomicLocked();
        NotifyChangedLocked();
        ScheduleRemoteSync();
    }

    private void PersistLocalAtomicLocked()
    {
        var dir = Path.GetDirectoryName(_indexFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmpPath = _indexFilePath + ".tmp";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(_index, CompactJsonOptions);
        File.WriteAllBytes(tmpPath, bytes);
        File.Move(tmpPath, _indexFilePath, overwrite: true);
    }

    private void ScheduleRemoteSync()
    {
        if (_backend is null || _disposed)
        {
            return;
        }

        CancellationToken token;
        lock (_debounceLock)
        {
            if (_disposed)
            {
                return;
            }

            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            var cts = new CancellationTokenSource();
            _debounceCts = cts;
            token = cts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_syncDebounce, token).ConfigureAwait(false);
                if (_disposed || token.IsCancellationRequested)
                {
                    return;
                }

                await SyncNowAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Debounce substituído por mutação mais recente ou encerramento
            }
            catch (ObjectDisposedException)
            {
                // Repositório já descartado durante encerramento
            }
            catch (Exception ex)
            {
                _logger.Warn("IndexRepository", $"Falha no sync debounced do índice: {LogSanitizer.SanitizeException(ex)}");
            }
        });
    }

    private static VirtualFile CloneFileForCopy(
        VirtualFile source,
        string destPath,
        DateTime now,
        string? stagingDirectory,
        out bool needsUpload)
    {
        var clone = source.Clone();
        clone.Id = Guid.NewGuid().ToString("N");
        clone.Path = destPath;
        clone.CreatedUtc = now;
        clone.ModifiedUtc = now;
        clone.ETag = Guid.NewGuid().ToString("N");
        needsUpload = false;

        if (source.SyncState != FileSyncState.Synced)
        {
            clone.SyncState = FileSyncState.PendingUpload;
            clone.Chunks.Clear();

            if (!string.IsNullOrWhiteSpace(source.LocalStagingPath) && File.Exists(source.LocalStagingPath))
            {
                var targetDir = !string.IsNullOrWhiteSpace(stagingDirectory)
                    ? stagingDirectory
                    : Path.GetDirectoryName(source.LocalStagingPath)!;
                Directory.CreateDirectory(targetDir);

                var clonedStaging = Path.Combine(targetDir, $"{Guid.NewGuid():N}.staging");
                File.Copy(source.LocalStagingPath, clonedStaging, overwrite: true);
                clone.LocalStagingPath = clonedStaging;
                needsUpload = true;
            }
        }

        return clone;
    }

    private static void TryDeleteFileQuiet(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Arquivo pode estar temporariamente em uso; ignorado com segurança
        }
    }

    private void EnsureRootFolderLocked()
    {
        if (!_index.Folders.ContainsKey("/"))
        {
            var now = DateTime.UtcNow;
            _index.Folders["/"] = new VirtualFolder
            {
                Path = "/",
                CreatedUtc = now,
                ModifiedUtc = now
            };
        }
    }

    private void TouchParentLocked(string parentPath, DateTime now)
    {
        if (_index.Folders.TryGetValue(parentPath, out var parent))
        {
            parent.ModifiedUtc = now;
        }
    }

    private void RemoveTargetQuietLocked(string path)
    {
        _index.Files.Remove(path);
        if (_index.Folders.Remove(path))
        {
            var prefix = path + "/";
            var subFolders = _index.Folders.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
            var subFiles = _index.Files.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var k in subFolders) _index.Folders.Remove(k);
            foreach (var k in subFiles) _index.Files.Remove(k);
        }
    }

    private void EnsureParentHierarchyLocked(string folderPath, DateTime now)
    {
        EnsureParentHierarchyIn(_index, folderPath, now);
    }

    private static void EnsureParentHierarchyIn(VirtualIndex index, string folderPath, DateTime now)
    {
        if (folderPath == "/")
        {
            return;
        }

        var parts = folderPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = "";
        foreach (var part in parts)
        {
            current += "/" + part;
            if (!index.Folders.ContainsKey(current))
            {
                index.Folders[current] = new VirtualFolder
                {
                    Path = current,
                    CreatedUtc = now,
                    ModifiedUtc = now
                };
            }
        }
    }

    private string ResolveAvailableRestorePathLocked(string originalPath)
    {
        if (!_index.Files.ContainsKey(originalPath) && !_index.Folders.ContainsKey(originalPath))
        {
            return originalPath;
        }

        var parent = GetParentPath(originalPath);
        var name = GetName(originalPath);
        var ext = Path.GetExtension(name);
        var stem = string.IsNullOrEmpty(ext) ? name : name[..^ext.Length];

        for (var i = 1; i < 10_000; i++)
        {
            var candidateName = $"{stem} (restaurado {i}){ext}";
            var candidate = parent == "/" ? "/" + candidateName : $"{parent}/{candidateName}";
            if (!_index.Files.ContainsKey(candidate) && !_index.Folders.ContainsKey(candidate))
            {
                return candidate;
            }
        }

        return originalPath + "_" + Guid.NewGuid().ToString("N")[..6];
    }

    private static string EnsureUniquePathIn(VirtualIndex index, string desiredPath)
    {
        if (!index.Files.ContainsKey(desiredPath) && !index.Folders.ContainsKey(desiredPath))
        {
            return desiredPath;
        }

        var parent = GetParentPath(desiredPath);
        var name = GetName(desiredPath);
        var ext = Path.GetExtension(name);
        var stem = string.IsNullOrEmpty(ext) ? name : name[..^ext.Length];

        for (var i = 1; i < 10_000; i++)
        {
            var candidateName = $"{stem}_{i}{ext}";
            var candidate = parent == "/" ? "/" + candidateName : $"{parent}/{candidateName}";
            if (!index.Files.ContainsKey(candidate) && !index.Folders.ContainsKey(candidate))
            {
                return candidate;
            }
        }

        return desiredPath + "_" + Guid.NewGuid().ToString("N")[..6];
    }

    private static VirtualIndex NormalizeIndexDictionaries(VirtualIndex loaded)
    {
        var normalized = new VirtualIndex
        {
            SchemaVersion = loaded.SchemaVersion <= 0 ? 1 : loaded.SchemaVersion,
            Revision = loaded.Revision,
            UpdatedAtUtc = loaded.UpdatedAtUtc,
            PrimaryChannelId = loaded.PrimaryChannelId,
            Folders = new Dictionary<string, VirtualFolder>(StringComparer.OrdinalIgnoreCase),
            Files = new Dictionary<string, VirtualFile>(StringComparer.OrdinalIgnoreCase),
            Trash = loaded.Trash ?? new List<TrashEntry>()
        };

        if (loaded.Folders is not null)
        {
            foreach (var (key, folder) in loaded.Folders)
            {
                normalized.Folders[key] = folder;
            }
        }

        if (loaded.Files is not null)
        {
            foreach (var (key, file) in loaded.Files)
            {
                normalized.Files[key] = file;
            }
        }

        return normalized;
    }

    private IndexStats BuildStatsLocked()
    {
        var totalBytes = _index.Files.Values.Sum(f => f.Size);
        var folderCount = Math.Max(0, _index.Folders.Count - 1); // exclui raiz "/"
        return new IndexStats(
            FolderCount: folderCount,
            FileCount: _index.Files.Count,
            TrashCount: _index.Trash.Count,
            TotalBytes: totalBytes,
            Revision: _index.Revision,
            UpdatedAtUtc: _index.UpdatedAtUtc);
    }

    private void NotifyChangedLocked()
    {
        try
        {
            IndexChanged?.Invoke(BuildStatsLocked());
        }
        catch
        {
            // Ignora erro de assinante
        }
    }

    private static string TryNormalizeOrFallback(string candidatePath, string fileName, int msgId)
    {
        try
        {
            return NormalizePath(candidatePath);
        }
        catch
        {
            var safeName = new string(fileName.Where(c => c >= 0x20 && c != '\\' && c != '/').ToArray());
            if (string.IsNullOrWhiteSpace(safeName) || safeName is "." or "..")
            {
                safeName = $"arquivo_{msgId}.bin";
            }

            return $"/Recuperados/{safeName}";
        }
    }

    private sealed record ParsedChunkCaption(string FileId, int ChunkIndex, int TotalChunks, long Offset, string VirtualPath);

    private static bool TryParseTeleDiscoCaption(string? caption, out ParsedChunkCaption parsed)
    {
        parsed = default!;
        if (string.IsNullOrWhiteSpace(caption) || !caption.StartsWith("TD1|", StringComparison.Ordinal))
        {
            return false;
        }

        var parts = caption.Split('|');
        string? fileId = null;
        int? idx = null;
        int? tot = null;
        long offset = 0;
        string? path = null;

        foreach (var part in parts.Skip(1))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = part[..eq];
            var val = part[(eq + 1)..];
            switch (key)
            {
                case "id": fileId = val; break;
                case "idx": if (int.TryParse(val, out var i)) idx = i; break;
                case "tot": if (int.TryParse(val, out var t)) tot = t; break;
                case "off": if (long.TryParse(val, out var o)) offset = o; break;
                case "path": path = val; break;
            }
        }

        if (string.IsNullOrWhiteSpace(fileId) || idx is null || tot is null || string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        parsed = new ParsedChunkCaption(fileId, idx.Value, tot.Value, offset, path);
        return true;
    }

    public static string GuessContentType(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".txt" or ".log" or ".md" => "text/plain; charset=utf-8",
            ".json" => "application/json",
            ".xml" => "application/xml",
            ".html" or ".htm" => "text/html",
            ".pdf" => "application/pdf",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".mp4" => "video/mp4",
            ".mkv" => "video/x-matroska",
            ".mp3" => "audio/mpeg",
            ".zip" => "application/zip",
            _ => "application/octet-stream"
        };
    }
}
