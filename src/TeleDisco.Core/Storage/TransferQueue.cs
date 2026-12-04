using System.Collections.Concurrent;
using System.Threading.Channels;
using TeleDisco.Core.Config;
using TeleDisco.Core.Models;

namespace TeleDisco.Core.Storage;

public sealed class TransferQueue : IAsyncDisposable
{
    public const int DefaultMaxVisibleJobs = 40;
    private const int MaxRetainedJobsBeforePrune = 250;
    private const int RetainedCompletedJobsOnPrune = 20;
    private const long NotifyThrottleMs = 250;

    private readonly ChunkedStreamService _chunkedStreamService;
    private readonly IndexRepository _indexRepository;
    private readonly ITeleDiscoLogger _logger;
    private readonly int _maxConcurrency;
    private readonly TimeSpan _floodWaitExtraBuffer;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;

    private readonly Channel<string> _jobChannel = Channel.CreateUnbounded<string>();
    private readonly ConcurrentDictionary<string, TransferJob> _jobs = new();
    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _pauseSignal = new(1, 1);

    private CancellationTokenSource? _cts;
    private Task[] _workers = Array.Empty<Task>();
    private DateTime? _floodWaitUntilUtc;
    private bool _isPaused;
    private int _activeCount;
    private long _prunedCompletedCount;
    private long _prunedFailedCount;
    private long _lastNotifyTicks;
    private int _delayedNotifyScheduled;
    private int _pruningInProgress;
    private bool _started;
    private bool _disposed;

    public event Action<QueueSnapshot>? QueueUpdated;

    public TransferQueue(
        ChunkedStreamService chunkedStreamService,
        IndexRepository indexRepository,
        ITeleDiscoLogger? logger = null,
        int maxConcurrency = 1,
        TimeSpan? floodWaitExtraBuffer = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _chunkedStreamService = chunkedStreamService;
        _indexRepository = indexRepository;
        _logger = logger ?? new FileTeleDiscoLogger();
        _maxConcurrency = Math.Clamp(maxConcurrency, 1, 2);
        _floodWaitExtraBuffer = floodWaitExtraBuffer ?? TimeSpan.FromSeconds(2);
        _delayAsync = delayAsync ?? ((span, ct) => Task.Delay(span, ct));
    }

    public void Start()
    {
        lock (_stateLock)
        {
            if (_started)
            {
                return;
            }

            _started = true;
            _cts = new CancellationTokenSource();
            _workers = Enumerable.Range(0, _maxConcurrency)
                .Select(i => Task.Run(() => WorkerLoopAsync(i, _cts.Token)))
                .ToArray();
        }
    }

    public async Task ResumePendingUploadsAsync(CancellationToken ct = default)
    {
        var pending = await _indexRepository.GetPendingUploadsAsync(ct).ConfigureAwait(false);
        var enqueued = 0;

        foreach (var file in pending)
        {
            ct.ThrowIfCancellationRequested();

            if (!string.IsNullOrWhiteSpace(file.LocalStagingPath) && File.Exists(file.LocalStagingPath))
            {
                EnqueueUploadInternal(file, notify: false);
                enqueued++;
            }
            else
            {
                _logger.Warn("TransferQueue", $"Arquivo pendente '{file.Path}' sem staging local disponível; marcando como erro.");
                await _indexRepository.MarkFileErrorAsync(file.Id, ct).ConfigureAwait(false);
            }
        }

        if (enqueued > 0)
        {
            _logger.Info("TransferQueue", $"Retomando {enqueued} arquivo(s) pendente(s) na fila de upload.");
            NotifyUpdated(force: true);
        }
    }

    public TransferJob EnqueueUpload(VirtualFile file)
    {
        return EnqueueUploadInternal(file, notify: true);
    }

    private TransferJob EnqueueUploadInternal(VirtualFile file, bool notify)
    {
        Start();

        var job = new TransferJob
        {
            Id = Guid.NewGuid().ToString("N"),
            FileId = file.Id,
            VirtualPath = file.Path,
            LocalStagingPath = file.LocalStagingPath ?? string.Empty,
            Direction = TransferDirection.Upload,
            TotalBytes = file.Size,
            TransferredBytes = 0,
            Status = TransferStatus.Queued,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };

        _jobs[job.Id] = job;
        _jobChannel.Writer.TryWrite(job.Id);

        if (notify)
        {
            NotifyUpdated(force: false);
        }

        return job.Clone();
    }

    public void Pause()
    {
        lock (_stateLock)
        {
            if (_isPaused)
            {
                return;
            }

            _isPaused = true;
            if (_pauseSignal.CurrentCount > 0)
            {
                _pauseSignal.Wait(0);
            }
        }

        _logger.Info("TransferQueue", "Fila de transferências pausada pelo usuário.");
        NotifyUpdated(force: true);
    }

    public void Resume()
    {
        lock (_stateLock)
        {
            if (!_isPaused)
            {
                return;
            }

            _isPaused = false;
            if (_pauseSignal.CurrentCount == 0)
            {
                _pauseSignal.Release();
            }
        }

        _logger.Info("TransferQueue", "Fila de transferências retomada.");
        NotifyUpdated(force: true);
    }

    public QueueSnapshot GetSnapshot(int maxVisibleJobs = DefaultMaxVisibleJobs)
    {
        DateTime? floodUntil;
        bool isPaused;
        lock (_stateLock)
        {
            floodUntil = _floodWaitUntilUtc;
            isPaused = _isPaused;
        }

        var visibleLimit = Math.Max(1, maxVisibleJobs);
        var queuedCount = 0;
        var completedCount = (int)Interlocked.Read(ref _prunedCompletedCount);
        var failedCount = (int)Interlocked.Read(ref _prunedFailedCount);

        var inProgress = new List<TransferJob>(Math.Min(visibleLimit, 4));
        // Max-heap por ticks (negativos? não: maior CreatedAtUtc no topo para descartar os mais tardios e manter os K mais antigos!)
        var earliestQueued = new PriorityQueue<TransferJob, long>(visibleLimit + 1, Comparer<long>.Create((a, b) => b.CompareTo(a)));
        // Min-heap por UpdatedAtUtc para manter os K mais recentes Failed/Completed
        var recentFinished = new PriorityQueue<TransferJob, long>(visibleLimit + 1);

        foreach (var job in _jobs.Values)
        {
            switch (job.Status)
            {
                case TransferStatus.InProgress:
                    if (inProgress.Count < visibleLimit)
                    {
                        inProgress.Add(job);
                    }
                    break;

                case TransferStatus.Queued:
                case TransferStatus.PausedFloodWait:
                    queuedCount++;
                    var createdTicks = job.CreatedAtUtc.Ticks;
                    if (earliestQueued.Count < visibleLimit)
                    {
                        earliestQueued.Enqueue(job, createdTicks);
                    }
                    else if (earliestQueued.TryPeek(out _, out var maxTicks) && createdTicks < maxTicks)
                    {
                        earliestQueued.DequeueEnqueue(job, createdTicks);
                    }
                    break;

                case TransferStatus.Completed:
                    completedCount++;
                    AddToRecentFinished(recentFinished, job, visibleLimit);
                    break;

                case TransferStatus.Failed:
                    failedCount++;
                    AddToRecentFinished(recentFinished, job, visibleLimit);
                    break;
            }
        }

        var visible = new List<TransferJob>(visibleLimit);

        // 1. Todos os InProgress
        foreach (var j in inProgress)
        {
            if (visible.Count >= visibleLimit) break;
            visible.Add(j.Clone());
        }

        // 2. Próximos Queued / PausedFloodWait (CreatedAtUtc ascendente)
        if (visible.Count < visibleLimit && earliestQueued.Count > 0)
        {
            var queuedList = new List<TransferJob>(earliestQueued.Count);
            while (earliestQueued.TryDequeue(out var qj, out _))
            {
                queuedList.Add(qj);
            }

            queuedList.Sort((a, b) => a.CreatedAtUtc.CompareTo(b.CreatedAtUtc));
            foreach (var qj in queuedList)
            {
                if (visible.Count >= visibleLimit) break;
                visible.Add(qj.Clone());
            }
        }

        // 3. Mais recentes Failed / Completed (UpdatedAtUtc descendente)
        if (visible.Count < visibleLimit && recentFinished.Count > 0)
        {
            var finishedList = new List<TransferJob>(recentFinished.Count);
            while (recentFinished.TryDequeue(out var fj, out _))
            {
                finishedList.Add(fj);
            }

            finishedList.Sort((a, b) => b.UpdatedAtUtc.CompareTo(a.UpdatedAtUtc));
            foreach (var fj in finishedList)
            {
                if (visible.Count >= visibleLimit) break;
                visible.Add(fj.Clone());
            }
        }

        return new QueueSnapshot(
            IsPaused: isPaused,
            FloodWaitUntilUtc: floodUntil is not null && floodUntil > DateTime.UtcNow ? floodUntil : null,
            ActiveCount: Volatile.Read(ref _activeCount),
            QueuedCount: queuedCount,
            CompletedCount: completedCount,
            FailedCount: failedCount,
            Jobs: visible);
    }

    private static void AddToRecentFinished(PriorityQueue<TransferJob, long> heap, TransferJob job, int limit)
    {
        var updatedTicks = job.UpdatedAtUtc.Ticks;
        if (heap.Count < limit)
        {
            heap.Enqueue(job, updatedTicks);
        }
        else if (heap.TryPeek(out _, out var minTicks) && updatedTicks > minTicks)
        {
            heap.DequeueEnqueue(job, updatedTicks);
        }
    }

    public async Task WaitUntilIdleAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var snap = GetSnapshot();
            if (snap.ActiveCount == 0 && snap.QueuedCount == 0)
            {
                return;
            }

            await Task.Delay(25, ct).ConfigureAwait(false);
        }

        throw new TimeoutException("TransferQueue não ficou ociosa dentro do tempo limite.");
    }

    private async Task WorkerLoopAsync(int workerId, CancellationToken ct)
    {
        try
        {
            await foreach (var jobId in _jobChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (!_jobs.TryGetValue(jobId, out var job))
                {
                    continue;
                }

                await WaitIfPausedOrFloodWaitAsync(ct).ConfigureAwait(false);

                Interlocked.Increment(ref _activeCount);
                try
                {
                    await ProcessJobAsync(job, workerId, ct).ConfigureAwait(false);
                }
                finally
                {
                    var remainingActive = Interlocked.Decrement(ref _activeCount);
                    PruneOldCompletedJobsIfNeeded();
                    var isIdle = remainingActive == 0 && _jobChannel.Reader.Count == 0;
                    NotifyUpdated(force: isIdle);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Encerramento normal
        }
    }

    private async Task ProcessJobAsync(TransferJob job, int workerId, CancellationToken ct)
    {
        job.Status = TransferStatus.InProgress;
        job.ErrorMessage = null;
        job.UpdatedAtUtc = DateTime.UtcNow;
        NotifyUpdated(force: false);

        try
        {
            // Verifica se o FileId ainda está ativo no índice (pode ter sido substituído por PUT mais recente ou removido)
            var activeMeta = await _indexRepository.GetFileByIdAsync(job.FileId, ct).ConfigureAwait(false);
            if (activeMeta is null)
            {
                TryDeleteObsoleteStaging(job.LocalStagingPath);
                job.Status = TransferStatus.Cancelled;
                job.ErrorMessage = "Arquivo substituído ou removido antes do upload.";
                job.UpdatedAtUtc = DateTime.UtcNow;
                return;
            }

            var channelId = await _indexRepository.GetPrimaryChannelIdAsync(ct).ConfigureAwait(false);
            if (channelId == 0)
            {
                throw new InvalidOperationException("Canal de armazenamento TeleDisco não configurado.");
            }

            await _indexRepository.MarkFileUploadingAsync(job.FileId, ct).ConfigureAwait(false);

            var progress = new Progress<UploadChunkProgress>(p =>
            {
                job.CurrentChunkIndex = p.CurrentChunkIndex;
                job.TotalChunks = Math.Max(1, p.TotalChunks);
                job.TransferredBytes = p.UploadedBytesTotal;
                job.UpdatedAtUtc = DateTime.UtcNow;
                NotifyUpdated(force: false);
            });

            var chunks = await _chunkedStreamService.UploadFileInChunksAsync(
                channelId,
                job.VirtualPath,
                job.FileId,
                job.LocalStagingPath,
                progress: progress,
                ct: ct).ConfigureAwait(false);

            // INVARIANTE CRÍTICA: Primeiro marca Synced e persiste index.json atomicamente;
            // SÓ DEPOIS remove o arquivo de staging local!
            var stagingToDelete = await _indexRepository.MarkFileSyncedAsync(job.FileId, chunks, ct).ConfigureAwait(false);

            // Se stagingToDelete for null, o arquivo foi substituído/removido durante o upload; limpa o staging obsoleto deste job.
            var pathToRemove = !string.IsNullOrWhiteSpace(stagingToDelete)
                ? stagingToDelete
                : job.LocalStagingPath;

            TryDeleteObsoleteStaging(pathToRemove);

            job.TransferredBytes = job.TotalBytes;
            job.Status = TransferStatus.Completed;
            job.UpdatedAtUtc = DateTime.UtcNow;
            _logger.Info("TransferQueue", $"[Worker {workerId}] Upload concluído: '{job.VirtualPath}' ({chunks.Count} chunk(s)).");
        }
        catch (TelegramFloodWaitException floodEx)
        {
            var waitSpan = TimeSpan.FromSeconds(floodEx.Seconds) + _floodWaitExtraBuffer;
            var until = DateTime.UtcNow + waitSpan;

            lock (_stateLock)
            {
                if (_floodWaitUntilUtc is null || until > _floodWaitUntilUtc)
                {
                    _floodWaitUntilUtc = until;
                }
            }

            job.Status = TransferStatus.PausedFloodWait;
            job.ErrorMessage = $"FLOOD_WAIT: aguardando {Math.Ceiling(waitSpan.TotalSeconds)}s";
            job.UpdatedAtUtc = DateTime.UtcNow;
            _logger.Warn("TransferQueue", $"FLOOD_WAIT de {floodEx.Seconds}s detectado. Pausando fila globalmente por {waitSpan.TotalSeconds:F1}s e reenfileirando '{job.VirtualPath}'.");
            NotifyUpdated(force: true);

            // Reenfileira o job sem perdê-lo!
            _jobChannel.Writer.TryWrite(job.Id);
        }
        catch (OperationCanceledException)
        {
            job.Status = TransferStatus.Cancelled;
            job.UpdatedAtUtc = DateTime.UtcNow;
            throw;
        }
        catch (Exception ex)
        {
            job.Status = TransferStatus.Failed;
            job.ErrorMessage = LogSanitizer.SanitizeException(ex);
            job.UpdatedAtUtc = DateTime.UtcNow;
            await _indexRepository.MarkFileErrorAsync(job.FileId, CancellationToken.None).ConfigureAwait(false);
            _logger.Error("TransferQueue", $"Falha no upload de '{job.VirtualPath}' (staging mantido seguro).", ex);
        }
    }

    private void PruneOldCompletedJobsIfNeeded()
    {
        if (_jobs.Count <= MaxRetainedJobsBeforePrune)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _pruningInProgress, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var completed = new List<TransferJob>();
            var failed = new List<TransferJob>();

            foreach (var job in _jobs.Values)
            {
                if (job.Status == TransferStatus.Completed || job.Status == TransferStatus.Cancelled)
                {
                    completed.Add(job);
                }
                else if (job.Status == TransferStatus.Failed)
                {
                    failed.Add(job);
                }
            }

            if (completed.Count > RetainedCompletedJobsOnPrune)
            {
                completed.Sort((a, b) => a.UpdatedAtUtc.CompareTo(b.UpdatedAtUtc));
                var toRemoveCount = completed.Count - RetainedCompletedJobsOnPrune;
                for (var i = 0; i < toRemoveCount; i++)
                {
                    var item = completed[i];
                    if (_jobs.TryRemove(item.Id, out var removed) && removed.Status == TransferStatus.Completed)
                    {
                        Interlocked.Increment(ref _prunedCompletedCount);
                    }
                }
            }

            if (failed.Count > RetainedCompletedJobsOnPrune)
            {
                failed.Sort((a, b) => a.UpdatedAtUtc.CompareTo(b.UpdatedAtUtc));
                var toRemoveCount = failed.Count - RetainedCompletedJobsOnPrune;
                for (var i = 0; i < toRemoveCount; i++)
                {
                    var item = failed[i];
                    if (_jobs.TryRemove(item.Id, out var removed) && removed.Status == TransferStatus.Failed)
                    {
                        Interlocked.Increment(ref _prunedFailedCount);
                    }
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _pruningInProgress, 0);
        }
    }

    private async Task WaitIfPausedOrFloodWaitAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            bool isPaused;
            DateTime? floodUntil;
            lock (_stateLock)
            {
                isPaused = _isPaused;
                floodUntil = _floodWaitUntilUtc;
            }

            if (isPaused)
            {
                await _pauseSignal.WaitAsync(ct).ConfigureAwait(false);
                _pauseSignal.Release();
                continue;
            }

            if (floodUntil is not null)
            {
                var remaining = floodUntil.Value - DateTime.UtcNow;
                if (remaining > TimeSpan.Zero)
                {
                    await _delayAsync(remaining, ct).ConfigureAwait(false);
                }

                lock (_stateLock)
                {
                    if (_floodWaitUntilUtc == floodUntil)
                    {
                        _floodWaitUntilUtc = null;
                    }
                }

                NotifyUpdated(force: true);
                continue;
            }

            return;
        }
    }

    private void TryDeleteObsoleteStaging(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception delEx)
        {
            _logger.Warn("TransferQueue", $"Não foi possível remover staging '{path}': {LogSanitizer.SanitizeException(delEx)}");
        }
    }

    private void NotifyUpdated(bool force = false)
    {
        var handler = QueueUpdated;
        if (handler is null || _disposed)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (!force)
        {
            var elapsed = now - Interlocked.Read(ref _lastNotifyTicks);
            if (elapsed < NotifyThrottleMs)
            {
                if (Interlocked.CompareExchange(ref _delayedNotifyScheduled, 1, 0) == 0)
                {
                    var remainingMs = (int)Math.Clamp(NotifyThrottleMs - elapsed, 25, NotifyThrottleMs);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(remainingMs).ConfigureAwait(false);
                        }
                        finally
                        {
                            Interlocked.Exchange(ref _delayedNotifyScheduled, 0);
                        }

                        if (!_disposed)
                        {
                            NotifyUpdated(force: true);
                        }
                    });
                }

                return;
            }
        }

        Interlocked.Exchange(ref _lastNotifyTicks, now);

        try
        {
            handler.Invoke(GetSnapshot());
        }
        catch
        {
            // Ignora erro de assinante da UI
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _jobChannel.Writer.TryComplete();

        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            try
            {
                await Task.WhenAll(_workers).ConfigureAwait(false);
            }
            catch
            {
                // Ignora cancelamentos
            }

            _cts.Dispose();
        }

        _pauseSignal.Dispose();
    }
}
