namespace TeleDisco.Core.Config;

public sealed class AppPaths
{
    public string BaseDir { get; }
    public string ConfigDir { get; }
    public string StagingDir { get; }
    public string CacheDir { get; }
    public string LogsDir { get; }
    public string BinDir { get; }
    public string BundledBinDir { get; }
    public bool IsPortableMode { get; }

    public string SettingsFilePath { get; }
    public string CredentialsFilePath { get; }
    public string SessionFilePath { get; }
    public string IndexFilePath { get; }
    public string RcloneExePath { get; }

    public AppPaths(string? baseDir = null, bool isPortableMode = false, string? bundledBinDir = null)
    {
        IsPortableMode = isPortableMode;

        BaseDir = string.IsNullOrWhiteSpace(baseDir)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TeleDisco")
            : Path.GetFullPath(baseDir);

        BundledBinDir = string.IsNullOrWhiteSpace(bundledBinDir)
            ? Path.Combine(AppContext.BaseDirectory, "bin")
            : Path.GetFullPath(bundledBinDir);

        ConfigDir = Path.Combine(BaseDir, "config");
        StagingDir = Path.Combine(BaseDir, "staging");
        CacheDir = Path.Combine(BaseDir, "cache");
        LogsDir = Path.Combine(BaseDir, "logs");
        BinDir = Path.Combine(BaseDir, "bin");

        SettingsFilePath = Path.Combine(ConfigDir, "settings.json");
        CredentialsFilePath = Path.Combine(ConfigDir, "credentials.dpapi");
        SessionFilePath = Path.Combine(ConfigDir, "telegram.session.dpapi");
        IndexFilePath = Path.Combine(ConfigDir, "index.json");
        RcloneExePath = Path.Combine(BinDir, "rclone.exe");
    }

    /// <summary>
    /// Detecta automaticamente o Modo Portátil se existir 'portable.mode' ou pasta 'dados'
    /// ao lado do executável com permissão de escrita; caso contrário usa %LocalAppData%\TeleDisco.
    /// </summary>
    public static AppPaths CreateDefault(string? appBaseDir = null)
    {
        var rootDir = string.IsNullOrWhiteSpace(appBaseDir)
            ? AppContext.BaseDirectory
            : Path.GetFullPath(appBaseDir);

        var bundledBinDir = Path.Combine(rootDir, "bin");
        var markerFile = Path.Combine(rootDir, "portable.mode");
        var portableDataDir = Path.Combine(rootDir, "dados");

        var hasPortableIndicator = File.Exists(markerFile) || Directory.Exists(portableDataDir);
        if (hasPortableIndicator && CanWriteToDirectory(rootDir))
        {
            return new AppPaths(
                baseDir: portableDataDir,
                isPortableMode: true,
                bundledBinDir: bundledBinDir);
        }

        return new AppPaths(
            baseDir: null,
            isPortableMode: false,
            bundledBinDir: bundledBinDir);
    }

    public void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(BaseDir);
        Directory.CreateDirectory(ConfigDir);
        Directory.CreateDirectory(StagingDir);
        Directory.CreateDirectory(CacheDir);
        Directory.CreateDirectory(LogsDir);
        Directory.CreateDirectory(BinDir);
    }

    private static bool CanWriteToDirectory(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, $".teledisco_write_probe_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
