using System.Diagnostics;
using TeleDisco.Core.Config;

namespace TeleDisco.Core.Mount;

public sealed class RcloneMountManager : IAsyncDisposable
{
    private readonly AppPaths _paths;
    private readonly DependencyManager _dependencyManager;
    private readonly ITeleDiscoLogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private Process? _rcloneProcess;
    private string? _mountedDriveLetter;

    public bool IsMounted => _rcloneProcess is { HasExited: false } && !string.IsNullOrEmpty(_mountedDriveLetter);
    public string? MountedDriveLetter => IsMounted ? _mountedDriveLetter : null;

    public event Action<bool, string?>? MountStateChanged;

    public RcloneMountManager(AppPaths paths, DependencyManager dependencyManager, ITeleDiscoLogger? logger = null)
    {
        _paths = paths;
        _dependencyManager = dependencyManager;
        _logger = logger ?? new FileTeleDiscoLogger();
    }

    public static string ValidateDriveLetter(string driveLetter)
    {
        var normalized = (driveLetter ?? string.Empty).Trim().TrimEnd(':').ToUpperInvariant();
        if (!AppSettings.DriveLetterRegex().IsMatch(normalized))
        {
            throw new ArgumentException("Letra de unidade inválida. Escolha uma letra entre D e Z.", nameof(driveLetter));
        }

        return normalized;
    }

    public static string ValidateVirtualDiskTotalSize(string? size)
    {
        var normalized = (size ?? string.Empty).Trim();
        if (!AppSettings.VirtualDiskSizeRegex().IsMatch(normalized))
        {
            throw new ArgumentException("Capacidade virtual inválida. Use o formato como '1P', '100T' ou '1024G'.", nameof(size));
        }

        return normalized;
    }

    public static ProcessStartInfo BuildMountProcessStartInfo(
        string rclonePath,
        string driveLetter,
        string webDavUrl,
        string username,
        string plainPassword,
        string cacheDir,
        string virtualDiskTotalSize = AppSettings.DefaultVirtualDiskTotalSize,
        int cacheMaxSizeGb = AppSettings.DefaultCacheMaxSizeGb)
    {
        var validLetter = ValidateDriveLetter(driveLetter);
        var validDiskSize = ValidateVirtualDiskTotalSize(virtualDiskTotalSize);
        var safeCacheGb = Math.Clamp(cacheMaxSizeGb <= 0 ? AppSettings.DefaultCacheMaxSizeGb : cacheMaxSizeGb, 1, 500);
        var obscuredPass = RcloneObscure.Obscure(plainPassword);

        var psi = new ProcessStartInfo
        {
            FileName = rclonePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        // ArgumentList seguro (zero concatenação de shell, NUNCA passa senha ou URL em argv)
        psi.ArgumentList.Add("mount");
        psi.ArgumentList.Add(":webdav:");
        psi.ArgumentList.Add($"{validLetter}:");
        psi.ArgumentList.Add("--vfs-cache-mode");
        psi.ArgumentList.Add("writes");
        psi.ArgumentList.Add("--vfs-cache-max-size");
        psi.ArgumentList.Add($"{safeCacheGb}G");
        psi.ArgumentList.Add("--vfs-disk-space-total-size");
        psi.ArgumentList.Add(validDiskSize);
        psi.ArgumentList.Add("--cache-dir");
        psi.ArgumentList.Add(cacheDir);
        psi.ArgumentList.Add("--volname");
        psi.ArgumentList.Add("Armazenamento");
        psi.ArgumentList.Add("--dir-cache-time");
        psi.ArgumentList.Add("5s");
        psi.ArgumentList.Add("--poll-interval");
        psi.ArgumentList.Add("0");
        psi.ArgumentList.Add("--vfs-read-chunk-size");
        psi.ArgumentList.Add("2M");
        psi.ArgumentList.Add("--vfs-read-chunk-size-limit");
        psi.ArgumentList.Add("16M");
        psi.ArgumentList.Add("--buffer-size");
        psi.ArgumentList.Add("4M");
        psi.ArgumentList.Add("--use-mmap");

        // Credenciais e endpoint WebDAV APENAS via variáveis de ambiente do processo filho
        psi.Environment["RCLONE_WEBDAV_URL"] = webDavUrl;
        psi.Environment["RCLONE_WEBDAV_VENDOR"] = "other";
        psi.Environment["RCLONE_WEBDAV_USER"] = username;
        psi.Environment["RCLONE_WEBDAV_PASS"] = obscuredPass;

        return psi;
    }

    public async Task MountAsync(
        string driveLetter,
        string webDavUrl,
        string username,
        string plainPassword,
        string virtualDiskTotalSize = AppSettings.DefaultVirtualDiskTotalSize,
        int cacheMaxSizeGb = AppSettings.DefaultCacheMaxSizeGb,
        string? cacheDirectoryOverride = null,
        CancellationToken ct = default)
    {
        var validLetter = ValidateDriveLetter(driveLetter);
        var validDiskSize = ValidateVirtualDiskTotalSize(virtualDiskTotalSize);
        var safeCacheGb = Math.Clamp(cacheMaxSizeGb <= 0 ? AppSettings.DefaultCacheMaxSizeGb : cacheMaxSizeGb, 1, 500);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsMounted)
            {
                if (string.Equals(_mountedDriveLetter, validLetter, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                await UnmountLockedAsync().ConfigureAwait(false);
            }

            var status = _dependencyManager.CheckStatus();
            if (!status.WinFspInstalled)
            {
                throw new InvalidOperationException("WinFsp não está instalado. Instale-o na aba Dependências antes de montar.");
            }

            if (!status.RcloneInstalled || string.IsNullOrWhiteSpace(status.RclonePath))
            {
                throw new InvalidOperationException("rclone não está instalado. Instale-o na aba Dependências antes de montar.");
            }

            var rootPath = $"{validLetter}:\\";
            if (Directory.Exists(rootPath))
            {
                throw new IOException($"A unidade {validLetter}: já está em uso no sistema. Escolha outra letra.");
            }

            _paths.EnsureDirectoriesExist();

            var effectiveCacheDir = AppSettings.ResolveEffectiveCacheDirectory(
                cacheDirectoryOverride,
                _paths.CacheDir,
                validLetter);
            Directory.CreateDirectory(effectiveCacheDir);

            var psi = BuildMountProcessStartInfo(
                status.RclonePath,
                validLetter,
                webDavUrl,
                username,
                plainPassword,
                effectiveCacheDir,
                validDiskSize,
                safeCacheGb);

            var process = new Process
            {
                StartInfo = psi,
                EnableRaisingEvents = true
            };

            var stderrBuffer = new List<string>();

            process.OutputDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    _logger.Info("rclone", e.Data);
                }
            };

            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    lock (stderrBuffer)
                    {
                        if (stderrBuffer.Count < 20)
                        {
                            stderrBuffer.Add(e.Data);
                        }
                    }

                    _logger.Warn("rclone", e.Data);
                }
            };

            process.Exited += (_, _) =>
            {
                // Ignora saída prematura (antes de concluir MountAsync) ou desmontagem controlada (evita evento duplicado)
                if (!ReferenceEquals(_rcloneProcess, process))
                {
                    return;
                }

                var prevLetter = _mountedDriveLetter;
                _rcloneProcess = null;
                _mountedDriveLetter = null;
                _logger.Info("RcloneMountManager", $"Processo rclone encerrado inesperadamente (unidade {prevLetter}:).");
                MountStateChanged?.Invoke(false, null);
            };

            if (!process.Start())
            {
                process.Dispose();
                throw new InvalidOperationException("Falha ao iniciar processo rclone mount.");
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            // Aguarda a unidade ficar disponível no Windows Explorer (até 12 segundos)
            var deadline = DateTime.UtcNow.AddSeconds(12);
            var ready = false;

            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();

                if (process.HasExited)
                {
                    var exitCode = process.ExitCode;
                    string details;
                    lock (stderrBuffer)
                    {
                        details = string.Join(" | ", stderrBuffer);
                    }

                    process.Dispose();
                    throw new InvalidOperationException($"rclone encerrou prematuramente (código {exitCode}): {LogSanitizer.Sanitize(details)}");
                }

                if (Directory.Exists(rootPath))
                {
                    ready = true;
                    break;
                }

                await Task.Delay(250, ct).ConfigureAwait(false);
            }

            if (!ready)
            {
                TryKillProcess(process);
                process.Dispose();
                throw new TimeoutException($"A unidade {validLetter}: não respondeu dentro de 12 segundos.");
            }

            _rcloneProcess = process;
            _mountedDriveLetter = validLetter;
            _logger.Info("RcloneMountManager", $"Unidade virtual TeleDisco montada em {validLetter}:\\.");
            MountStateChanged?.Invoke(true, validLetter);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UnmountAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await UnmountLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task UnmountLockedAsync()
    {
        var process = _rcloneProcess;
        var letter = _mountedDriveLetter;
        _rcloneProcess = null;
        _mountedDriveLetter = null;

        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    TryKillProcess(process);
                    using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    try
                    {
                        await process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Timeout aguardando término
                    }
                }
            }
            finally
            {
                process.Dispose();
            }
        }

        if (!string.IsNullOrEmpty(letter))
        {
            _logger.Info("RcloneMountManager", $"Unidade {letter}:\\ desmontada.");
            MountStateChanged?.Invoke(false, null);
        }
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Processo já encerrado
        }
    }

    public async ValueTask DisposeAsync()
    {
        await UnmountAsync().ConfigureAwait(false);
        _gate.Dispose();
    }
}
