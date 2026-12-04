using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using TeleDisco.Core.Config;

namespace TeleDisco.Core.Mount;

public sealed record DependencyStatus(
    bool WinFspInstalled,
    string? WinFspPath,
    bool RcloneInstalled,
    string? RclonePath,
    bool WingetAvailable)
{
    public bool AllReady => WinFspInstalled && RcloneInstalled;
}

public sealed partial class DependencyManager
{
    private readonly AppPaths _paths;
    private readonly ITeleDiscoLogger _logger;
    private readonly HttpClient _httpClient;

    public DependencyManager(AppPaths paths, ITeleDiscoLogger? logger = null, HttpClient? httpClient = null)
    {
        _paths = paths;
        _logger = logger ?? new FileTeleDiscoLogger();
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
    }

    public DependencyStatus CheckStatus()
    {
        var winFspPath = DetectWinFspPath();
        var rclonePath = DetectRclonePath();
        var winget = DetectExecutableInPath("winget.exe") is not null;

        return new DependencyStatus(
            WinFspInstalled: winFspPath is not null,
            WinFspPath: winFspPath,
            RcloneInstalled: rclonePath is not null,
            RclonePath: rclonePath,
            WingetAvailable: winget);
    }

    public string? DetectWinFspPath()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        var candidates = new[]
        {
            Path.Combine(programFiles, "WinFsp", "bin", "winfsp-x64.dll"),
            Path.Combine(programFilesX86, "WinFsp", "bin", "winfsp-x64.dll"),
            Path.Combine(programFilesX86, "WinFsp", "bin", "winfsp-x86.dll"),
            Path.Combine(programFiles, "WinFsp", "bin", "launcher-x64.exe"),
            Path.Combine(programFilesX86, "WinFsp", "bin", "launcher-x64.exe")
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    public string? DetectRclonePath()
    {
        var bundledRclone = Path.Combine(_paths.BundledBinDir, "rclone.exe");
        if (File.Exists(bundledRclone))
        {
            return bundledRclone;
        }

        if (File.Exists(_paths.RcloneExePath))
        {
            return _paths.RcloneExePath;
        }

        return DetectExecutableInPath("rclone.exe");
    }

    public async Task<bool> InstallWinFspViaWingetAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var localMsi = FindBundledWinFspInstaller();
        if (localMsi is not null)
        {
            progress?.Report($"Instalando WinFsp via pacote local ({Path.GetFileName(localMsi)})...");
            var msiOk = await RunMsiInstallerAsync(localMsi, ct).ConfigureAwait(false);
            if (msiOk && DetectWinFspPath() is not null)
            {
                return true;
            }
        }

        progress?.Report("Instalando WinFsp via winget...");
        var ok = await RunWingetInstallAsync("WinFsp.WinFsp", progress, ct).ConfigureAwait(false);
        return ok && DetectWinFspPath() is not null;
    }

    public async Task<bool> InstallRcloneViaWingetAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        progress?.Report("Instalando rclone via winget...");
        var ok = await RunWingetInstallAsync("Rclone.Rclone", progress, ct).ConfigureAwait(false);
        return ok && DetectRclonePath() is not null;
    }

    /// <summary>
    /// Fallback portátil: baixa o rclone oficial de downloads.rclone.org validando obrigatoriamente o SHA256SUMS.
    /// </summary>
    public async Task<string> InstallRclonePortableAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        _paths.EnsureDirectoriesExist();

        progress?.Report("Consultando última versão oficial do rclone...");
        var versionText = (await _httpClient.GetStringAsync("https://downloads.rclone.org/version.txt", ct).ConfigureAwait(false)).Trim();
        // Exemplo: "rclone v1.68.2" -> "v1.68.2"
        var version = versionText.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()
            ?? throw new InvalidOperationException("Não foi possível determinar a versão oficial do rclone.");

        if (!version.StartsWith('v'))
        {
            version = "v" + version;
        }

        if (!RcloneVersionRegex().IsMatch(version))
        {
            throw new InvalidDataException($"Formato de versão do rclone inválido: '{LogSanitizer.Sanitize(version)}'.");
        }

        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "amd64";
        var zipFileName = $"rclone-{version}-windows-{arch}.zip";
        var baseUrl = $"https://downloads.rclone.org/{version}";

        progress?.Report($"Baixando SHA256SUMS oficial ({version})...");
        var shaSumsContent = await _httpClient.GetStringAsync($"{baseUrl}/SHA256SUMS", ct).ConfigureAwait(false);
        var expectedSha256 = ParseExpectedSha256(shaSumsContent, zipFileName)
            ?? throw new CryptographicException($"Hash SHA-256 para '{zipFileName}' não encontrado em SHA256SUMS oficial.");

        var tempZipPath = Path.Combine(_paths.BinDir, $"{zipFileName}.download");
        var tempExePath = _paths.RcloneExePath + ".tmp";
        try
        {
            progress?.Report($"Baixando {zipFileName}...");
            using (var resp = await _httpClient.GetAsync($"{baseUrl}/{zipFileName}", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                await using var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fileStream = new FileStream(tempZipPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
                await netStream.CopyToAsync(fileStream, ct).ConfigureAwait(false);
            }

            progress?.Report("Validando integridade SHA-256 do pacote...");
            var actualSha256 = await ComputeFileSha256Async(tempZipPath, ct).ConfigureAwait(false);
            if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new CryptographicException(
                    $"Falha na verificação SHA-256 do rclone! Esperado={expectedSha256}, Obtido={actualSha256}.");
            }

            progress?.Report("Extraindo rclone.exe...");
            using (var archive = ZipFile.OpenRead(tempZipPath))
            {
                var rcloneEntry = archive.Entries.FirstOrDefault(e =>
                    !e.FullName.Contains("..", StringComparison.Ordinal) &&
                    string.Equals(Path.GetFileName(e.FullName), "rclone.exe", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException("Arquivo rclone.exe seguro não encontrado dentro do ZIP baixado.");

                await using var entryStream = rcloneEntry.Open();
                await using var outStream = new FileStream(tempExePath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
                await entryStream.CopyToAsync(outStream, ct).ConfigureAwait(false);
            }

            File.Move(tempExePath, _paths.RcloneExePath, overwrite: true);
            _logger.Info("DependencyManager", $"rclone portátil ({version}) instalado e verificado via SHA-256 em '{_paths.RcloneExePath}'.");
            progress?.Report($"rclone {version} instalado com sucesso!");
            return _paths.RcloneExePath;
        }
        finally
        {
            if (File.Exists(tempZipPath))
            {
                try { File.Delete(tempZipPath); } catch { }
            }

            if (File.Exists(tempExePath))
            {
                try { File.Delete(tempExePath); } catch { }
            }
        }
    }

    public static string? ParseExpectedSha256(string sha256SumsText, string targetFileName)
    {
        foreach (var rawLine in sha256SumsText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                continue;
            }

            var filePart = parts[1].TrimStart('*');
            if (string.Equals(filePart, targetFileName, StringComparison.OrdinalIgnoreCase))
            {
                return parts[0].Trim();
            }
        }

        return null;
    }

    private string? FindBundledWinFspInstaller()
    {
        try
        {
            if (!Directory.Exists(_paths.BundledBinDir))
            {
                return null;
            }

            return Directory.EnumerateFiles(_paths.BundledBinDir, "winfsp*.msi", SearchOption.TopDirectoryOnly)
                .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private async Task<bool> RunMsiInstallerAsync(string msiPath, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "msiexec.exe",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("/i");
        psi.ArgumentList.Add(msiPath);
        psi.ArgumentList.Add("/qb");

        using var process = Process.Start(psi);
        if (process is null)
        {
            return false;
        }

        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        _logger.Info("DependencyManager", $"msiexec WinFsp finalizou com código {process.ExitCode}.");
        return process.ExitCode == 0;
    }

    private async Task<bool> RunWingetInstallAsync(string packageId, IProgress<string>? progress, CancellationToken ct)
    {
        var wingetPath = DetectExecutableInPath("winget.exe");
        if (wingetPath is null)
        {
            progress?.Report("winget não está disponível neste Windows.");
            return false;
        }

        var psi = new ProcessStartInfo
        {
            FileName = wingetPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        psi.ArgumentList.Add("install");
        psi.ArgumentList.Add("--id");
        psi.ArgumentList.Add(packageId);
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add("--accept-package-agreements");
        psi.ArgumentList.Add("--accept-source-agreements");

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Não foi possível iniciar o winget.");

        process.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                progress?.Report(LogSanitizer.Sanitize(e.Data));
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                _logger.Warn("DependencyManager", $"winget stderr: {e.Data}");
            }
        };

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        _logger.Info("DependencyManager", $"winget install {packageId} finalizou com código {process.ExitCode}.");
        return process.ExitCode == 0;
    }

    private static string? DetectExecutableInPath(string exeName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), exeName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // Ignora entrada malformada no PATH
            }
        }

        return null;
    }

    private static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken ct)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        var hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    [GeneratedRegex(@"^v\d+\.\d+(\.\d+)?(-[A-Za-z0-9.]+)?$", RegexOptions.Compiled)]
    public static partial Regex RcloneVersionRegex();
}
