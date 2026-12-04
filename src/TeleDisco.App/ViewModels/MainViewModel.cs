using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using Microsoft.Win32;
using TeleDisco.Core.Config;
using TeleDisco.Core.Models;
using TeleDisco.Core.Mount;
using TeleDisco.Core.Storage;
using TeleDisco.Core.WebDav;

namespace TeleDisco.App.ViewModels;

public enum NavSection
{
    Unidade,
    Sincronizar,
    Opcoes,
    Registro
}

public sealed record RootFolderDisplayItem(string Name, string Path, string SummaryText);

public sealed class MainViewModel : ObservableObject
{
    private const string WindowsRunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string WindowsRunValueName = "TeleDisco";
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    private readonly AppPaths _paths;
    private readonly AppSettings _settings;
    private readonly ITelegramBackend _backend;
    private readonly IndexRepository _indexRepository;
    private readonly TransferQueue _transferQueue;
    private readonly WebDavServer _webDavServer;
    private readonly DependencyManager _dependencyManager;
    private readonly RcloneMountManager _mountManager;
    private readonly ITeleDiscoLogger _logger;

    private IndexStats? _pendingStats;
    private int _statsRefreshScheduled;
    private readonly ConcurrentQueue<string> _pendingLogLines = new();
    private int _logFlushScheduled;

    private NavSection _activeSection = NavSection.Unidade;
    private string _selectedDriveLetter;
    private bool _autoMountOnStartup;
    private bool _startWithWindows;
    private string _cacheMaxSizeGbText;
    private string _customCacheDirectoryText;
    private bool _isMounted;
    private string _statusMessage = "Pronto.";
    private int _fileCount;
    private int _folderCount;
    private int _trashCount;
    private string _totalStorageText = "0 B";
    private long _indexRevision;
    private string _winFspStatus = "Verificando...";
    private string _rcloneStatus = "Verificando...";
    private bool _winFspInstalled;
    private bool _rcloneInstalled;
    private string _dependencyOutput = string.Empty;
    private bool _allDependenciesReady;

    public LoginViewModel Login { get; }
    public TransfersViewModel Transfers { get; }

    public IReadOnlyList<string> AvailableDriveLetters { get; } =
        Enumerable.Range('D', 'Z' - 'D' + 1).Select(c => ((char)c).ToString()).ToList();

    public ObservableCollection<RootFolderDisplayItem> RootFolders { get; } = new();
    public ObservableCollection<string> LogLines { get; } = new();

    public bool HasRootFolders => RootFolders.Count > 0;
    public bool HasNoRootFolders => RootFolders.Count == 0;

    public bool IsPortableMode => _paths.IsPortableMode;
    public string ModeDisplayText => _paths.IsPortableMode ? "Portátil" : "Completo";
    public string VirtualCapacityDisplay => "1 PB";

    public NavSection ActiveSection
    {
        get => _activeSection;
        set
        {
            if (SetProperty(ref _activeSection, value))
            {
                OnPropertyChanged(nameof(IsUnidadeSelected));
                OnPropertyChanged(nameof(IsSincronizarSelected));
                OnPropertyChanged(nameof(IsOpcoesSelected));
                OnPropertyChanged(nameof(IsRegistroSelected));
            }
        }
    }

    public bool IsUnidadeSelected => ActiveSection == NavSection.Unidade;
    public bool IsSincronizarSelected => ActiveSection == NavSection.Sincronizar;
    public bool IsOpcoesSelected => ActiveSection == NavSection.Opcoes;
    public bool IsRegistroSelected => ActiveSection == NavSection.Registro;

    public string SelectedDriveLetter
    {
        get => _selectedDriveLetter;
        set
        {
            if (SetProperty(ref _selectedDriveLetter, value))
            {
                _settings.DriveLetter = value;
                _settings.SaveAtomic(_paths.SettingsFilePath);
                OnPropertyChanged(nameof(DriveTitleDisplay));
                OnPropertyChanged(nameof(EffectiveCacheDirectoryDisplay));
            }
        }
    }

    public string DriveTitleDisplay => $"Armazenamento ({SelectedDriveLetter}:)";

    public bool AutoMountOnStartup
    {
        get => _autoMountOnStartup;
        set => SetProperty(ref _autoMountOnStartup, value);
    }

    public bool StartWithWindows
    {
        get => _startWithWindows;
        set => SetProperty(ref _startWithWindows, value);
    }

    public string CacheMaxSizeGbText
    {
        get => _cacheMaxSizeGbText;
        set => SetProperty(ref _cacheMaxSizeGbText, value);
    }

    public string CustomCacheDirectoryText
    {
        get => _customCacheDirectoryText;
        set
        {
            if (SetProperty(ref _customCacheDirectoryText, value))
            {
                OnPropertyChanged(nameof(EffectiveCacheDirectoryDisplay));
            }
        }
    }

    public string DefaultCacheDirectoryPlaceholder => $"Padrão ({_paths.CacheDir})";

    public string EffectiveCacheDirectoryDisplay
    {
        get
        {
            try
            {
                var effective = AppSettings.ResolveEffectiveCacheDirectory(
                    CustomCacheDirectoryText,
                    _paths.CacheDir,
                    SelectedDriveLetter);
                return $"Pasta usada pelo cache: {effective}";
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }
    }

    public bool IsMounted
    {
        get => _isMounted;
        set
        {
            if (SetProperty(ref _isMounted, value))
            {
                OnPropertyChanged(nameof(IsNotMounted));
                OnPropertyChanged(nameof(HeroSubtitle));
                MountCommand.RaiseCanExecuteChanged();
                UnmountCommand.RaiseCanExecuteChanged();
                OpenExplorerCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsNotMounted => !IsMounted;

    public string HeroSubtitle => IsMounted
        ? "Montado — abra pelo Explorador de Arquivos como um HD comum"
        : "Desmontada — clique em Montar para acessar no Explorador";

    public string HeroUsageSummary => $"{TotalStorageText} usados · 1 PB disponível";

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    public int FileCount
    {
        get => _fileCount;
        set
        {
            if (SetProperty(ref _fileCount, value))
            {
                OnPropertyChanged(nameof(FileCountFormatted));
            }
        }
    }

    public string FileCountFormatted => FileCount.ToString("N0", PtBr);

    public int FolderCount
    {
        get => _folderCount;
        set
        {
            if (SetProperty(ref _folderCount, value))
            {
                OnPropertyChanged(nameof(FolderCountFormatted));
            }
        }
    }

    public string FolderCountFormatted => FolderCount.ToString("N0", PtBr);

    public int TrashCount
    {
        get => _trashCount;
        set => SetProperty(ref _trashCount, value);
    }

    public string TotalStorageText
    {
        get => _totalStorageText;
        set
        {
            if (SetProperty(ref _totalStorageText, value))
            {
                OnPropertyChanged(nameof(HeroUsageSummary));
            }
        }
    }

    public long IndexRevision
    {
        get => _indexRevision;
        set => SetProperty(ref _indexRevision, value);
    }

    public string WinFspStatus
    {
        get => _winFspStatus;
        set => SetProperty(ref _winFspStatus, value);
    }

    public string RcloneStatus
    {
        get => _rcloneStatus;
        set => SetProperty(ref _rcloneStatus, value);
    }

    public bool WinFspInstalled
    {
        get => _winFspInstalled;
        set
        {
            if (SetProperty(ref _winFspInstalled, value))
            {
                OnPropertyChanged(nameof(WinFspMissing));
            }
        }
    }

    public bool WinFspMissing => !WinFspInstalled;

    public bool RcloneInstalled
    {
        get => _rcloneInstalled;
        set
        {
            if (SetProperty(ref _rcloneInstalled, value))
            {
                OnPropertyChanged(nameof(RcloneMissing));
            }
        }
    }

    public bool RcloneMissing => !RcloneInstalled;

    public string DependencyOutput
    {
        get => _dependencyOutput;
        set
        {
            if (SetProperty(ref _dependencyOutput, value))
            {
                OnPropertyChanged(nameof(HasDependencyOutput));
            }
        }
    }

    public bool HasDependencyOutput => !string.IsNullOrWhiteSpace(DependencyOutput);

    public bool AllDependenciesReady
    {
        get => _allDependenciesReady;
        set => SetProperty(ref _allDependenciesReady, value);
    }

    public RelayCommand SelectSectionCommand { get; }
    public AsyncRelayCommand MountCommand { get; }
    public AsyncRelayCommand UnmountCommand { get; }
    public RelayCommand OpenExplorerCommand { get; }
    public AsyncRelayCommand SyncNowAndPullCommand { get; }
    public AsyncRelayCommand RebuildIndexCommand { get; }
    public RelayCommand SaveOptionsCommand { get; }
    public RelayCommand BrowseCacheDirectoryCommand { get; }
    public RelayCommand ResetCacheDirectoryCommand { get; }
    public RelayCommand ClearLocalCacheCommand { get; }
    public RelayCommand RefreshDependenciesCommand { get; }
    public AsyncRelayCommand InstallWinFspCommand { get; }
    public AsyncRelayCommand InstallRcloneWingetCommand { get; }
    public AsyncRelayCommand InstallRclonePortableCommand { get; }
    public RelayCommand CopyLogsCommand { get; }
    public RelayCommand ClearLogsCommand { get; }

    public MainViewModel(
        AppPaths paths,
        AppSettings settings,
        DpapiSecretStore secretStore,
        ITelegramBackend backend,
        IndexRepository indexRepository,
        TransferQueue transferQueue,
        WebDavServer webDavServer,
        DependencyManager dependencyManager,
        RcloneMountManager mountManager,
        ITeleDiscoLogger logger)
    {
        _paths = paths;
        _settings = settings;
        _backend = backend;
        _indexRepository = indexRepository;
        _transferQueue = transferQueue;
        _webDavServer = webDavServer;
        _dependencyManager = dependencyManager;
        _mountManager = mountManager;
        _logger = logger;

        _selectedDriveLetter = _settings.DriveLetter;
        _autoMountOnStartup = _settings.AutoMountOnStartup;
        _startWithWindows = _settings.StartWithWindows;
        _cacheMaxSizeGbText = _settings.CacheMaxSizeGb.ToString(CultureInfo.InvariantCulture);
        _customCacheDirectoryText = _settings.CustomCacheDirectory ?? string.Empty;

        Login = new LoginViewModel(
            backend,
            secretStore,
            logger,
            onAuthenticated: OnTelegramAuthenticatedAsync,
            onBeforeLogout: UnmountAsync);

        Transfers = new TransfersViewModel(transferQueue, indexRepository, logger);

        SelectSectionCommand = new RelayCommand(param =>
        {
            if (param is string name && Enum.TryParse<NavSection>(name, out var section))
            {
                ActiveSection = section;
            }
        });

        MountCommand = new AsyncRelayCommand(MountAsync, () => !IsMounted && _backend.State == AuthState.Authenticated, HandleError);
        UnmountCommand = new AsyncRelayCommand(UnmountAsync, () => IsMounted, HandleError);
        OpenExplorerCommand = new RelayCommand(OpenInExplorer, () => IsMounted);
        SyncNowAndPullCommand = new AsyncRelayCommand(SyncNowAndPullAsync, () => _backend.State == AuthState.Authenticated, HandleError);
        RebuildIndexCommand = new AsyncRelayCommand(RebuildIndexAsync, () => _backend.State == AuthState.Authenticated, HandleError);

        SaveOptionsCommand = new RelayCommand(SaveOptions);
        BrowseCacheDirectoryCommand = new RelayCommand(BrowseCacheDirectory);
        ResetCacheDirectoryCommand = new RelayCommand(ResetCacheDirectory);
        ClearLocalCacheCommand = new RelayCommand(ClearLocalCache);

        RefreshDependenciesCommand = new RelayCommand(RefreshDependencies);
        InstallWinFspCommand = new AsyncRelayCommand(InstallWinFspAsync, onError: HandleError);
        InstallRcloneWingetCommand = new AsyncRelayCommand(InstallRcloneWingetAsync, onError: HandleError);
        InstallRclonePortableCommand = new AsyncRelayCommand(InstallRclonePortableAsync, onError: HandleError);

        CopyLogsCommand = new RelayCommand(CopyLogs);
        ClearLogsCommand = new RelayCommand(ClearLogs);

        _backend.AuthStateChanged += OnAuthStateChanged;
        _indexRepository.IndexChanged += OnIndexChanged;
        _mountManager.MountStateChanged += (mounted, _) =>
            System.Windows.Application.Current?.Dispatcher.InvokeAsync(() => IsMounted = mounted);

        _logger.EntryLogged += OnLogEntry;
        foreach (var entry in _logger.GetRecentEntries())
        {
            LogLines.Add(FormatLogEntry(entry));
        }
    }

    public async Task InitializeAsync()
    {
        RefreshDependencies();
        await _indexRepository.LoadLocalAsync();
        ApplyStats(await _indexRepository.GetStatsAsync());
        await RefreshRootFoldersAsync();
        await Transfers.RefreshTrashAsync();
        Login.LoadSavedCredentials();
        await Login.TryAutoRestoreAsync();
    }

    private async Task OnTelegramAuthenticatedAsync()
    {
        ActiveSection = NavSection.Unidade;
        StatusMessage = $"Localizando canal privado '{_settings.StorageChannelTitle}' e sincronizando índice...";

        var channelId = await _backend.EnsureStorageChannelAsync(_settings.StorageChannelTitle);
        _settings.PrimaryChannelId = channelId;
        _settings.SaveAtomic(_paths.SettingsFilePath);

        await _indexRepository.SyncFromRemoteAsync(channelId);
        await _indexRepository.SetPrimaryChannelAsync(channelId);
        ApplyStats(await _indexRepository.GetStatsAsync());
        await RefreshRootFoldersAsync();
        await Transfers.RefreshTrashAsync();

        _transferQueue.Start();
        await _transferQueue.ResumePendingUploadsAsync();

        RefreshDependencies();
        RefreshActionStates();

        if (AutoMountOnStartup && AllDependenciesReady && !IsMounted)
        {
            try
            {
                await MountAsync();
                return;
            }
            catch (Exception ex)
            {
                HandleError(ex);
                return;
            }
        }

        StatusMessage = AllDependenciesReady
            ? $"Canal '{_settings.StorageChannelTitle}' pronto. Clique em Montar ({SelectedDriveLetter}:)."
            : "Conectado! Instale WinFsp/rclone em Opções para montar a unidade de 1 PB.";
    }

    public async Task MountAsync()
    {
        if (_backend.State != AuthState.Authenticated)
        {
            StatusMessage = "Conecte sua conta Telegram antes de montar a unidade.";
            return;
        }

        RefreshDependencies();
        if (!AllDependenciesReady)
        {
            StatusMessage = "WinFsp e/ou rclone não estão instalados. Abra Opções para instalar automaticamente.";
            ActiveSection = NavSection.Opcoes;
            return;
        }

        StatusMessage = $"Iniciando servidor WebDAV local e montando {SelectedDriveLetter}:\\ (1 PB)...";

        var channelId = await _indexRepository.GetPrimaryChannelIdAsync();
        if (channelId == 0)
        {
            channelId = await _backend.EnsureStorageChannelAsync(_settings.StorageChannelTitle);
            await _indexRepository.SyncFromRemoteAsync(channelId);
            await _indexRepository.SetPrimaryChannelAsync(channelId);
        }

        _transferQueue.Start();
        await _transferQueue.ResumePendingUploadsAsync();

        if (!_webDavServer.IsRunning)
        {
            await _webDavServer.StartAsync();
        }

        await _mountManager.MountAsync(
            SelectedDriveLetter,
            _webDavServer.BaseUrl,
            _webDavServer.Username,
            _webDavServer.Password,
            _settings.VirtualDiskTotalSize,
            _settings.CacheMaxSizeGb,
            _settings.CustomCacheDirectory);

        IsMounted = true;
        StatusMessage = $"Unidade virtual ({VirtualCapacityDisplay}) montada em {SelectedDriveLetter}:\\.";
    }

    public async Task UnmountAsync()
    {
        StatusMessage = "Desmontando unidade virtual...";
        await _mountManager.UnmountAsync();
        await _webDavServer.StopAsync();
        IsMounted = false;
        StatusMessage = "Unidade desmontada com segurança.";
    }

    public void OpenInExplorer()
    {
        var letter = _mountManager.MountedDriveLetter ?? SelectedDriveLetter;
        var root = $"{letter}:\\";
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", root) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            HandleError(ex);
        }
    }

    private async Task SyncNowAndPullAsync()
    {
        StatusMessage = "Sincronizando alterações com o canal TeleDisco...";
        var channelId = await _indexRepository.GetPrimaryChannelIdAsync();
        if (channelId == 0)
        {
            channelId = await _backend.EnsureStorageChannelAsync(_settings.StorageChannelTitle);
            await _indexRepository.SetPrimaryChannelAsync(channelId);
        }

        await _indexRepository.SyncFromRemoteAsync(channelId);
        await _indexRepository.SyncNowAsync();
        ApplyStats(await _indexRepository.GetStatsAsync());
        await RefreshRootFoldersAsync();
        await Transfers.RefreshTrashAsync();
        StatusMessage = "Sincronização concluída.";
    }

    private async Task RebuildIndexAsync()
    {
        var channelId = await _indexRepository.GetPrimaryChannelIdAsync();
        if (channelId == 0)
        {
            channelId = await _backend.EnsureStorageChannelAsync(_settings.StorageChannelTitle);
        }

        StatusMessage = "Varrendo histórico do canal para reconstruir o índice...";
        var recovered = await _indexRepository.RebuildFromChannelAsync(channelId);
        ApplyStats(await _indexRepository.GetStatsAsync());
        await RefreshRootFoldersAsync();
        StatusMessage = $"Reconstrução concluída: {recovered} arquivo(s) indexado(s).";
    }

    private void BrowseCacheDirectory()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Escolha a pasta para o cache local do TeleDisco (ex.: outra unidade D:\\)",
            Multiselect = false
        };

        if (!string.IsNullOrWhiteSpace(CustomCacheDirectoryText) && Directory.Exists(CustomCacheDirectoryText))
        {
            dialog.InitialDirectory = CustomCacheDirectoryText;
        }

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            CustomCacheDirectoryText = dialog.FolderName;
        }
    }

    private void ResetCacheDirectory()
    {
        CustomCacheDirectoryText = string.Empty;
    }

    private void SaveOptions()
    {
        if (!int.TryParse(CacheMaxSizeGbText.Trim(), out var cacheGb) || cacheGb < 1 || cacheGb > 500)
        {
            StatusMessage = "Informe um limite de cache entre 1 e 500 GB.";
            return;
        }

        string? normalizedCustomCache = string.IsNullOrWhiteSpace(CustomCacheDirectoryText)
            ? null
            : CustomCacheDirectoryText.Trim();

        try
        {
            var effectiveCacheDir = AppSettings.ResolveEffectiveCacheDirectory(
                normalizedCustomCache,
                _paths.CacheDir,
                SelectedDriveLetter);
            Directory.CreateDirectory(effectiveCacheDir);
            var probe = Path.Combine(effectiveCacheDir, $".write-test-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Pasta de cache inválida ou sem permissão: {ex.Message}";
            return;
        }

        var cacheDirChanged = !string.Equals(_settings.CustomCacheDirectory, normalizedCustomCache, StringComparison.OrdinalIgnoreCase);

        _settings.AutoMountOnStartup = AutoMountOnStartup;
        _settings.StartWithWindows = StartWithWindows;
        _settings.CacheMaxSizeGb = cacheGb;
        _settings.CustomCacheDirectory = normalizedCustomCache;
        _settings.SaveAtomic(_paths.SettingsFilePath);
        CacheMaxSizeGbText = _settings.CacheMaxSizeGb.ToString(CultureInfo.InvariantCulture);
        OnPropertyChanged(nameof(EffectiveCacheDirectoryDisplay));

        try
        {
            ApplyWindowsStartupRegistration(StartWithWindows);
            StatusMessage = cacheDirChanged && IsMounted
                ? "Opções salvas! Desmonte e monte a unidade novamente para usar a nova pasta de cache."
                : "Opções salvas com sucesso.";
            _logger.Info("MainViewModel", $"Opções salvas (AutoMount={AutoMountOnStartup}, StartWithWindows={StartWithWindows}, CacheMax={cacheGb}G, CustomCache={(normalizedCustomCache ?? "padrão")}).");
        }
        catch (Exception ex)
        {
            HandleError(ex);
        }
    }

    private void ClearLocalCache()
    {
        if (IsMounted)
        {
            StatusMessage = "Desmonte a unidade antes de limpar o cache local.";
            return;
        }

        try
        {
            var effectiveCacheDir = AppSettings.ResolveEffectiveCacheDirectory(
                _settings.CustomCacheDirectory,
                _paths.CacheDir,
                SelectedDriveLetter);

            long freedBytes = 0;
            if (Directory.Exists(effectiveCacheDir))
            {
                foreach (var file in Directory.EnumerateFiles(effectiveCacheDir, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        var info = new FileInfo(file);
                        freedBytes += info.Length;
                        info.Delete();
                    }
                    catch
                    {
                        // Ignora arquivo bloqueado
                    }
                }

                foreach (var dir in Directory.EnumerateDirectories(effectiveCacheDir))
                {
                    try { Directory.Delete(dir, recursive: true); } catch { }
                }
            }

            StatusMessage = $"Cache local limpo ({FormatBytes(freedBytes)} liberados).";
            _logger.Info("MainViewModel", $"Cache local limpo em '{effectiveCacheDir}': {FormatBytes(freedBytes)} liberados.");
        }
        catch (Exception ex)
        {
            HandleError(ex);
        }
    }

    private static void ApplyWindowsStartupRegistration(bool enabled)
    {
        using var runKey = Registry.CurrentUser.OpenSubKey(WindowsRunRegistryKey, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(WindowsRunRegistryKey, writable: true);

        if (enabled)
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
            {
                throw new InvalidOperationException("Não foi possível identificar o caminho do executável atual.");
            }

            runKey.SetValue(WindowsRunValueName, $"\"{exePath}\" --minimized");
        }
        else
        {
            if (runKey.GetValue(WindowsRunValueName) is not null)
            {
                runKey.DeleteValue(WindowsRunValueName, throwOnMissingValue: false);
            }
        }
    }

    public void RefreshDependencies()
    {
        var status = _dependencyManager.CheckStatus();
        WinFspInstalled = status.WinFspInstalled;
        RcloneInstalled = status.RcloneInstalled;
        WinFspStatus = status.WinFspInstalled ? "Instalado e pronto" : "Não instalado (necessário para montar o disco)";
        RcloneStatus = status.RcloneInstalled ? $"Pronto ({status.RclonePath})" : "Não encontrado";
        AllDependenciesReady = status.AllReady;
    }

    private async Task InstallWinFspAsync()
    {
        var progress = new Progress<string>(msg => DependencyOutput = msg);
        var ok = await _dependencyManager.InstallWinFspViaWingetAsync(progress);
        RefreshDependencies();
        DependencyOutput = ok
            ? "WinFsp instalado com sucesso!"
            : "Instalação do WinFsp não concluída automaticamente. Verifique permissões de administrador ou instale via https://winfsp.dev.";
    }

    private async Task InstallRcloneWingetAsync()
    {
        var progress = new Progress<string>(msg => DependencyOutput = msg);
        var ok = await _dependencyManager.InstallRcloneViaWingetAsync(progress);
        RefreshDependencies();
        DependencyOutput = ok
            ? "rclone instalado via winget com sucesso!"
            : "winget não conseguiu instalar o rclone. Use o botão 'Baixar rclone portátil'.";
    }

    private async Task InstallRclonePortableAsync()
    {
        var progress = new Progress<string>(msg => DependencyOutput = msg);
        var exePath = await _dependencyManager.InstallRclonePortableAsync(progress);
        RefreshDependencies();
        DependencyOutput = $"rclone portátil instalado e verificado via SHA-256 em: {exePath}";
    }

    private void CopyLogs()
    {
        try
        {
            var text = string.Join(Environment.NewLine, LogLines);
            System.Windows.Clipboard.SetText(text);
            StatusMessage = "Registro copiado para a área de transferência.";
        }
        catch (Exception ex)
        {
            HandleError(ex);
        }
    }

    private void ClearLogs()
    {
        LogLines.Clear();
        StatusMessage = "Visualização do registro limpa.";
    }

    private void OnIndexChanged(IndexStats stats)
    {
        Interlocked.Exchange(ref _pendingStats, stats);
        if (Interlocked.CompareExchange(ref _statsRefreshScheduled, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(500).ConfigureAwait(false);
                Interlocked.Exchange(ref _statsRefreshScheduled, 0);

                var latestStats = Interlocked.Exchange(ref _pendingStats, null);
                var dispatcher = System.Windows.Application.Current?.Dispatcher;
                if (latestStats is not null && dispatcher is not null)
                {
                    await dispatcher.InvokeAsync(() => ApplyStats(latestStats));
                }

                await RefreshRootFoldersAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _statsRefreshScheduled, 0);
                _logger.Error("MainViewModel", "Erro ao atualizar estatísticas do índice.", ex);
            }
        });
    }

    private async Task RefreshRootFoldersAsync()
    {
        var summaries = await _indexRepository.GetRootFolderSummariesAsync();
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return;
        }

        await dispatcher.InvokeAsync(() =>
        {
            RootFolders.Clear();
            foreach (var s in summaries)
            {
                var label = s.FileCount == 1 ? "1 arquivo · sincronizada" : $"{s.FileCount} arquivos · sincronizada";
                RootFolders.Add(new RootFolderDisplayItem(s.Name, s.Path, label));
            }

            OnPropertyChanged(nameof(HasRootFolders));
            OnPropertyChanged(nameof(HasNoRootFolders));
        });
    }

    private void OnAuthStateChanged(AuthState state)
    {
        System.Windows.Application.Current?.Dispatcher.InvokeAsync(RefreshActionStates);
    }

    private void RefreshActionStates()
    {
        MountCommand.RaiseCanExecuteChanged();
        UnmountCommand.RaiseCanExecuteChanged();
        SyncNowAndPullCommand.RaiseCanExecuteChanged();
        RebuildIndexCommand.RaiseCanExecuteChanged();
    }

    private void ApplyStats(IndexStats stats)
    {
        FileCount = stats.FileCount;
        FolderCount = stats.FolderCount;
        TrashCount = stats.TrashCount;
        IndexRevision = stats.Revision;
        TotalStorageText = FormatBytes(stats.TotalBytes);
    }

    private void OnLogEntry(TeleDiscoLogEntry entry)
    {
        _pendingLogLines.Enqueue(FormatLogEntry(entry));
        while (_pendingLogLines.Count > 400 && _pendingLogLines.TryDequeue(out _))
        {
        }

        if (Interlocked.CompareExchange(ref _logFlushScheduled, 1, 0) != 0)
        {
            return;
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            Interlocked.Exchange(ref _logFlushScheduled, 0);
            return;
        }

        _ = dispatcher.InvokeAsync(DrainPendingLogsOnUi);
    }

    private void DrainPendingLogsOnUi()
    {
        try
        {
            while (true)
            {
                while (_pendingLogLines.TryDequeue(out var line))
                {
                    LogLines.Add(line);
                }

                while (LogLines.Count > 300)
                {
                    LogLines.RemoveAt(0);
                }

                Interlocked.Exchange(ref _logFlushScheduled, 0);

                if (!_pendingLogLines.IsEmpty &&
                    Interlocked.CompareExchange(ref _logFlushScheduled, 1, 0) == 0)
                {
                    continue;
                }

                break;
            }
        }
        catch
        {
            Interlocked.Exchange(ref _logFlushScheduled, 0);
        }
    }

    private void HandleError(Exception ex)
    {
        var safe = LogSanitizer.SanitizeException(ex);
        StatusMessage = $"Erro: {safe}";
        _logger.Error("MainViewModel", "Falha em comando da interface.", ex);
    }

    private static string FormatLogEntry(TeleDiscoLogEntry e)
        => $"[{e.TimestampUtc.ToLocalTime():HH:mm:ss}] [{e.Source}] {e.Message}";

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double value = Math.Max(0, bytes);
        var idx = 0;
        while (value >= 1024 && idx < units.Length - 1)
        {
            value /= 1024;
            idx++;
        }

        return $"{value.ToString("0.#", PtBr)} {units[idx]}";
    }
}
