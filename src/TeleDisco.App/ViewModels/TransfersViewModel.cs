using System.Collections.ObjectModel;
using TeleDisco.Core.Config;
using TeleDisco.Core.Models;
using TeleDisco.Core.Storage;

namespace TeleDisco.App.ViewModels;

public sealed record TransferJobDisplayItem(
    string Id,
    string ActionLabel,
    string FileName,
    string VirtualPath,
    string ProgressSummary,
    double ProgressPercent,
    string? ErrorMessage);

public sealed class TransfersViewModel : ObservableObject
{
    private readonly TransferQueue _transferQueue;
    private readonly IndexRepository _indexRepository;
    private readonly ITeleDiscoLogger _logger;

    private QueueSnapshot? _pendingSnapshot;
    private int _uiUpdateScheduled;
    private int _trashRefreshScheduled;

    private const int MaxVisibleTrashItems = 50;

    private bool _isPaused;
    private bool _hasFloodWait;
    private int _totalTrashCount;
    private string _floodWaitBanner = string.Empty;
    private string _queueSummary = "Nenhuma transferência ativa";
    private string _trashStatusMessage = "Arquivos excluídos no Explorador ficam guardados aqui — nada é apagado do Telegram.";

    public ObservableCollection<TransferJobDisplayItem> Jobs { get; } = new();
    public ObservableCollection<TrashEntry> TrashEntries { get; } = new();

    public bool HasJobs => Jobs.Count > 0;
    public bool HasNoJobs => Jobs.Count == 0;
    public bool HasTrashItems => _totalTrashCount > 0;
    public bool HasNoTrashItems => _totalTrashCount == 0;

    public bool IsPaused
    {
        get => _isPaused;
        set
        {
            if (SetProperty(ref _isPaused, value))
            {
                PauseCommand.RaiseCanExecuteChanged();
                ResumeCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasFloodWait
    {
        get => _hasFloodWait;
        set => SetProperty(ref _hasFloodWait, value);
    }

    public string FloodWaitBanner
    {
        get => _floodWaitBanner;
        set => SetProperty(ref _floodWaitBanner, value);
    }

    public string QueueSummary
    {
        get => _queueSummary;
        set => SetProperty(ref _queueSummary, value);
    }

    public string TrashStatusMessage
    {
        get => _trashStatusMessage;
        set => SetProperty(ref _trashStatusMessage, value);
    }

    public RelayCommand PauseCommand { get; }
    public RelayCommand ResumeCommand { get; }
    public AsyncRelayCommand RefreshTrashCommand { get; }
    public AsyncRelayCommand RestoreTrashItemCommand { get; }
    public AsyncRelayCommand EmptyTrashCommand { get; }

    public TransfersViewModel(
        TransferQueue transferQueue,
        IndexRepository indexRepository,
        ITeleDiscoLogger logger)
    {
        _transferQueue = transferQueue;
        _indexRepository = indexRepository;
        _logger = logger;

        PauseCommand = new RelayCommand(() => _transferQueue.Pause(), () => !IsPaused);
        ResumeCommand = new RelayCommand(() => _transferQueue.Resume(), () => IsPaused);
        RefreshTrashCommand = new AsyncRelayCommand(RefreshTrashAsync, onError: HandleError);
        RestoreTrashItemCommand = new AsyncRelayCommand(RestoreTrashItemByIdAsync, param => param is string s && !string.IsNullOrEmpty(s), HandleError);
        EmptyTrashCommand = new AsyncRelayCommand(EmptyTrashAsync, () => _totalTrashCount > 0, HandleError);

        _transferQueue.QueueUpdated += OnQueueUpdated;
        _indexRepository.IndexChanged += OnIndexChanged;
    }

    private void OnIndexChanged(IndexStats stats)
    {
        if (Interlocked.CompareExchange(ref _trashRefreshScheduled, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(500).ConfigureAwait(false);
                Interlocked.Exchange(ref _trashRefreshScheduled, 0);
                await RefreshTrashAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _trashRefreshScheduled, 0);
                _logger.Error("TransfersViewModel", "Erro ao atualizar itens fora da unidade após alteração no índice.", ex);
            }
        });
    }

    public void RefreshSnapshot()
    {
        ApplySnapshot(_transferQueue.GetSnapshot());
    }

    public async Task RefreshTrashAsync()
    {
        var items = await _indexRepository.ListTrashAsync().ConfigureAwait(false);
        var total = items.Count;
        var visible = total > MaxVisibleTrashItems
            ? items.Take(MaxVisibleTrashItems).ToList()
            : items;

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return;
        }

        await dispatcher.InvokeAsync(() =>
        {
            _totalTrashCount = total;
            TrashEntries.Clear();
            foreach (var item in visible)
            {
                TrashEntries.Add(item);
            }

            if (total > MaxVisibleTrashItems)
            {
                TrashStatusMessage = $"Mostrando os {MaxVisibleTrashItems} itens mais recentes de {total:N0} fora da unidade. Use 'Esvaziar lixeira' para limpar tudo.";
            }
            else if (total == 0)
            {
                TrashStatusMessage = "Arquivos excluídos no Explorador ficam guardados aqui — nada é apagado do Telegram.";
            }
            else
            {
                TrashStatusMessage = $"{total:N0} arquivo(s) fora da unidade (as mensagens originais continuam no Telegram).";
            }

            OnPropertyChanged(nameof(HasTrashItems));
            OnPropertyChanged(nameof(HasNoTrashItems));
            EmptyTrashCommand.RaiseCanExecuteChanged();
        });
    }

    private async Task RestoreTrashItemByIdAsync(object? parameter)
    {
        if (parameter is not string trashId || string.IsNullOrWhiteSpace(trashId))
        {
            return;
        }

        var restoredPath = await _indexRepository.RestoreFromTrashAsync(trashId);
        TrashStatusMessage = $"Restaurado com sucesso para '{restoredPath}'.";
        _logger.Info("TransfersViewModel", $"Item restaurado da lixeira para '{restoredPath}'.");
        await RefreshTrashAsync();
    }

    private async Task EmptyTrashAsync()
    {
        await _indexRepository.EmptyTrashAsync();
        TrashStatusMessage = "Lixeira esvaziada (as mensagens no Telegram permanecem intactas).";
        await RefreshTrashAsync();
    }

    private void OnQueueUpdated(QueueSnapshot snapshot)
    {
        Interlocked.Exchange(ref _pendingSnapshot, snapshot);
        if (Interlocked.CompareExchange(ref _uiUpdateScheduled, 1, 0) != 0)
        {
            return;
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            Interlocked.Exchange(ref _uiUpdateScheduled, 0);
            return;
        }

        _ = dispatcher.InvokeAsync(DrainPendingSnapshotOnUi);
    }

    private void DrainPendingSnapshotOnUi()
    {
        try
        {
            while (true)
            {
                var latest = Interlocked.Exchange(ref _pendingSnapshot, null);
                if (latest is not null)
                {
                    ApplySnapshot(latest);
                }

                Interlocked.Exchange(ref _uiUpdateScheduled, 0);

                // Fecha janela de corrida caso outro snapshot tenha chegado antes de zerar a flag
                if (Volatile.Read(ref _pendingSnapshot) is not null &&
                    Interlocked.CompareExchange(ref _uiUpdateScheduled, 1, 0) == 0)
                {
                    continue;
                }

                break;
            }
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _uiUpdateScheduled, 0);
            _logger.Error("TransfersViewModel", "Erro ao atualizar fila na interface.", ex);
        }
    }

    private void ApplySnapshot(QueueSnapshot snapshot)
    {
        IsPaused = snapshot.IsPaused;

        if (snapshot.FloodWaitUntilUtc is not null && snapshot.FloodWaitUntilUtc > DateTime.UtcNow)
        {
            var secs = Math.Ceiling((snapshot.FloodWaitUntilUtc.Value - DateTime.UtcNow).TotalSeconds);
            HasFloodWait = true;
            FloodWaitBanner = $"Limite temporário do Telegram (FLOOD_WAIT): retomando automaticamente em ~{secs}s...";
        }
        else
        {
            HasFloodWait = false;
            FloodWaitBanner = string.Empty;
        }

        QueueSummary = snapshot.ActiveCount == 0 && snapshot.QueuedCount == 0
            ? "Tudo sincronizado"
            : $"Ativos: {snapshot.ActiveCount} · Na fila: {snapshot.QueuedCount} · Concluídos: {snapshot.CompletedCount}";

        Jobs.Clear();
        foreach (var job in snapshot.Jobs.Take(20))
        {
            var action = job.Status switch
            {
                TransferStatus.InProgress => job.Direction == TransferDirection.Upload ? "enviando" : "baixando",
                TransferStatus.Queued => "na fila",
                TransferStatus.PausedFloodWait => "aguardando",
                TransferStatus.Completed => "concluído",
                TransferStatus.Failed => "erro",
                TransferStatus.Cancelled => "cancelado",
                _ => "processando"
            };

            var fileName = IndexRepository.GetName(job.VirtualPath);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                fileName = job.VirtualPath;
            }

            var progressText = $"{MainViewModel.FormatBytes(job.TransferredBytes)} / {MainViewModel.FormatBytes(job.TotalBytes)}";

            Jobs.Add(new TransferJobDisplayItem(
                Id: job.Id,
                ActionLabel: action,
                FileName: fileName,
                VirtualPath: job.VirtualPath,
                ProgressSummary: progressText,
                ProgressPercent: job.ProgressPercent,
                ErrorMessage: job.ErrorMessage));
        }

        OnPropertyChanged(nameof(HasJobs));
        OnPropertyChanged(nameof(HasNoJobs));
    }

    private void HandleError(Exception ex)
    {
        TrashStatusMessage = $"Erro: {LogSanitizer.SanitizeException(ex)}";
        _logger.Error("TransfersViewModel", "Erro na aba Transferências/Sincronizar.", ex);
    }
}
