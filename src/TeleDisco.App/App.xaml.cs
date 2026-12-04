using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using TeleDisco.App.Services;
using TeleDisco.App.ViewModels;
using TeleDisco.Core.Config;
using TeleDisco.Core.Mount;
using TeleDisco.Core.Storage;
using TeleDisco.Core.WebDav;

namespace TeleDisco.App;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = @"Local\TeleDisco_SingleInstance_Mutex_v1";

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSize(nint hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize);

    private Mutex? _singleInstanceMutex;
    private System.Threading.Timer? _backgroundTrimTimer;
    private TrayService? _trayService;
    private MainWindow? _mainWindow;
    private MainViewModel? _mainViewModel;

    private WTelegramBackend? _backend;
    private IndexRepository? _indexRepository;
    private TransferQueue? _transferQueue;
    private WebDavServer? _webDavServer;
    private RcloneMountManager? _mountManager;
    private ITeleDiscoLogger? _logger;
    private bool _isShuttingDown;
    private bool _trayHintShown;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show(
                "O TeleDisco já está em execução na bandeja do sistema.",
                "TeleDisco",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        var paths = AppPaths.CreateDefault();
        paths.EnsureDirectoriesExist();

        var settings = AppSettings.Load(paths.SettingsFilePath);
        _logger = new FileTeleDiscoLogger(paths.LogsDir, maxMemoryEntries: 150);
        _logger.Info("App", paths.IsPortableMode
            ? $"Iniciando TeleDisco em Modo Portátil (dados em '{paths.BaseDir}')..."
            : "Iniciando TeleDisco...");

        var secretStore = new DpapiSecretStore(paths);
        _backend = new WTelegramBackend(secretStore, _logger);
        _indexRepository = new IndexRepository(paths.IndexFilePath, _backend, _logger);
        var chunkedStreamService = new ChunkedStreamService(_backend, _indexRepository, _logger, settings.ChunkSizeBytes);
        _transferQueue = new TransferQueue(chunkedStreamService, _indexRepository, _logger, settings.MaxConcurrentUploads);
        _webDavServer = new WebDavServer(_indexRepository, chunkedStreamService, _transferQueue, paths.StagingDir, _logger);
        var dependencyManager = new DependencyManager(paths, _logger);
        _mountManager = new RcloneMountManager(paths, dependencyManager, _logger);

        _mainViewModel = new MainViewModel(
            paths,
            settings,
            secretStore,
            _backend,
            _indexRepository,
            _transferQueue,
            _webDavServer,
            dependencyManager,
            _mountManager,
            _logger);

        _mainWindow = new MainWindow(_mainViewModel);
        _mainWindow.StateChanged += (_, _) =>
        {
            if (!_isShuttingDown && _mainWindow.WindowState == WindowState.Minimized)
            {
                HideToTray(showBalloon: !_trayHintShown);
            }
        };

        _mainWindow.Closing += (_, cancelArgs) =>
        {
            if (!_isShuttingDown)
            {
                cancelArgs.Cancel = true;
                HideToTray(showBalloon: !_trayHintShown);
            }
        };

        _trayService = new TrayService(
            onOpenWindow: ShowMainWindow,
            onOpenDrive: () => _mainViewModel.OpenInExplorer(),
            onUnmountAndExit: ShutdownCleanlyAsync);

        _mountManager.MountStateChanged += (mounted, letter) =>
        {
            Dispatcher.InvokeAsync(() => _trayService?.UpdateMountStatus(mounted, letter));
        };

        SessionEnding += (_, _) =>
        {
            // Executa desmontagem/sincronização com timeout curto sem bloquear o Dispatcher (sem deadlock)
            try
            {
                Task.Run(CleanupResourcesAsync).Wait(TimeSpan.FromSeconds(4));
            }
            catch
            {
                // Melhor esforço durante encerramento do Windows
            }

            ReleaseMutexSafely();
        };

        MainWindow = _mainWindow;
        var startMinimized = e.Args.Any(arg =>
            string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase));

        if (!startMinimized)
        {
            _mainWindow.ShowInTaskbar = true;
            _mainWindow.Show();
        }
        else
        {
            _mainWindow.ShowInTaskbar = false;
            _logger.Info("App", "Iniciado minimizado na bandeja (--minimized).");
        }

        try
        {
            await _mainViewModel.InitializeAsync();
        }
        catch (Exception ex)
        {
            _logger.Error("App", "Falha durante inicialização.", ex);
        }

        // Compacta LOH e libera páginas ociosas após carregamento inicial do índice
        ScheduleBackgroundMemoryTrim(delayMs: 2500);

        // Quando oculto na bandeja, mantém o Working Set enxuto periodicamente
        _backgroundTrimTimer = new System.Threading.Timer(_ =>
        {
            if (_isShuttingDown)
            {
                return;
            }

            var isHidden = false;
            try
            {
                Dispatcher.Invoke(() => isHidden = _mainWindow is null || !_mainWindow.IsVisible);
            }
            catch
            {
                return;
            }

            if (isHidden)
            {
                TrimProcessMemory();
            }
        }, null, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(3));
    }

    private void HideToTray(bool showBalloon)
    {
        if (_mainWindow is null)
        {
            return;
        }

        _mainWindow.ShowInTaskbar = false;
        _mainWindow.Hide();

        if (showBalloon)
        {
            _trayHintShown = true;
            _trayService?.ShowBalloon("TeleDisco", "Minimizado na bandeja. Clique no ícone para abrir novamente.");
        }

        ScheduleBackgroundMemoryTrim(delayMs: 400);
    }

    private void ScheduleBackgroundMemoryTrim(int delayMs)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs).ConfigureAwait(false);
                if (!_isShuttingDown)
                {
                    TrimProcessMemory();
                }
            }
            catch
            {
                // Ignora durante encerramento
            }
        });
    }

    private static void TrimProcessMemory()
    {
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

            using var current = Process.GetCurrentProcess();
            SetProcessWorkingSetSize(current.Handle, (nint)(-1), (nint)(-1));
        }
        catch
        {
            // Melhor esforço para reduzir Working Set
        }
    }

    private void ShowMainWindow()
    {
        Dispatcher.Invoke(() =>
        {
            if (_mainWindow is null)
            {
                return;
            }

            _mainWindow.ShowInTaskbar = true;
            _mainWindow.Show();
            if (_mainWindow.WindowState == WindowState.Minimized)
            {
                _mainWindow.WindowState = WindowState.Normal;
            }

            _mainWindow.Activate();
            _mainWindow.Topmost = true;
            _mainWindow.Topmost = false;
            _mainWindow.Focus();
        });
    }

    public async Task ShutdownCleanlyAsync()
    {
        await CleanupResourcesAsync();
        ReleaseMutexSafely();
        Dispatcher.Invoke(() => Shutdown(0));
    }

    private async Task CleanupResourcesAsync()
    {
        if (_isShuttingDown)
        {
            return;
        }

        _isShuttingDown = true;
        _backgroundTrimTimer?.Dispose();
        _backgroundTrimTimer = null;
        _logger?.Info("App", "Encerrando TeleDisco e desmontando unidade...");

        try
        {
            if (_mountManager is not null)
            {
                await _mountManager.DisposeAsync().ConfigureAwait(false);
            }

            if (_webDavServer is not null)
            {
                await _webDavServer.DisposeAsync().ConfigureAwait(false);
            }

            if (_transferQueue is not null)
            {
                await _transferQueue.DisposeAsync().ConfigureAwait(false);
            }

            if (_indexRepository is not null)
            {
                try
                {
                    using var syncCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await _indexRepository.SyncNowAsync(syncCts.Token).ConfigureAwait(false);
                }
                catch (Exception syncEx)
                {
                    _logger?.Warn("App", $"Sync final do índice ignorado no encerramento: {LogSanitizer.SanitizeException(syncEx)}");
                }

                await _indexRepository.DisposeAsync().ConfigureAwait(false);
            }

            if (_backend is not null)
            {
                await _backend.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger?.Error("App", "Erro durante desmontagem segura no encerramento.", ex);
        }
        finally
        {
            try
            {
                _trayService?.Dispose();
            }
            catch
            {
                // Ignora erro ao remover ícone da bandeja
            }
        }
    }

    private void ReleaseMutexSafely()
    {
        if (_singleInstanceMutex is null)
        {
            return;
        }

        void Release()
        {
            try
            {
                _singleInstanceMutex?.ReleaseMutex();
            }
            catch
            {
                // Ignora caso o mutex não pertença à thread atual ou já tenha sido liberado
            }

            try
            {
                _singleInstanceMutex?.Dispose();
            }
            catch
            {
                // Ignora
            }
            finally
            {
                _singleInstanceMutex = null;
            }
        }

        try
        {
            if (Dispatcher.CheckAccess())
            {
                Release();
            }
            else
            {
                Dispatcher.Invoke(Release);
            }
        }
        catch
        {
            Release();
        }
    }
}
