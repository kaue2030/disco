using System.Text.Json;
using System.Text.RegularExpressions;

namespace TeleDisco.Core.Config;

public sealed partial class AppSettings
{
    public const long DefaultChunkSizeBytes = 1_992_294_400L; // 1900 MiB (< 2 GiB Telegram non-Premium limit)
    public const string DefaultDriveLetter = "T";
    public const string DefaultChannelTitle = "Armazenamento";
    public const string DefaultVirtualDiskTotalSize = "1P";
    public const long OnePebibyteBytes = 1_125_899_906_842_624L; // 1 PiB (1024^5)
    public const int DefaultCacheMaxSizeGb = 10;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string DriveLetter { get; set; } = DefaultDriveLetter;
    public int MaxConcurrentUploads { get; set; } = 1;
    public long ChunkSizeBytes { get; set; } = DefaultChunkSizeBytes;
    public bool EncryptionEnabled { get; set; } = false;
    public bool AutoMountOnStartup { get; set; } = true;
    public bool StartWithWindows { get; set; } = false;
    public int CacheMaxSizeGb { get; set; } = DefaultCacheMaxSizeGb;
    public string? CustomCacheDirectory { get; set; }
    public string VirtualDiskTotalSize { get; set; } = DefaultVirtualDiskTotalSize;
    public string StorageChannelTitle { get; set; } = DefaultChannelTitle;
    public long? PrimaryChannelId { get; set; }

    public void Normalize()
    {
        DriveLetter = string.IsNullOrWhiteSpace(DriveLetter)
            ? DefaultDriveLetter
            : DriveLetter.Trim().TrimEnd(':').ToUpperInvariant();

        if (!DriveLetterRegex().IsMatch(DriveLetter))
        {
            DriveLetter = DefaultDriveLetter;
        }

        MaxConcurrentUploads = Math.Clamp(MaxConcurrentUploads, 1, 2);

        if (ChunkSizeBytes <= 0 || ChunkSizeBytes > DefaultChunkSizeBytes)
        {
            ChunkSizeBytes = DefaultChunkSizeBytes;
        }

        if (string.IsNullOrWhiteSpace(StorageChannelTitle))
        {
            StorageChannelTitle = DefaultChannelTitle;
        }

        VirtualDiskTotalSize = string.IsNullOrWhiteSpace(VirtualDiskTotalSize)
            ? DefaultVirtualDiskTotalSize
            : VirtualDiskTotalSize.Trim();

        if (!VirtualDiskSizeRegex().IsMatch(VirtualDiskTotalSize))
        {
            VirtualDiskTotalSize = DefaultVirtualDiskTotalSize;
        }

        CacheMaxSizeGb = CacheMaxSizeGb <= 0
            ? DefaultCacheMaxSizeGb
            : Math.Clamp(CacheMaxSizeGb, 1, 500);

        CustomCacheDirectory = string.IsNullOrWhiteSpace(CustomCacheDirectory)
            ? null
            : CustomCacheDirectory.Trim();
    }

    public const string IsolatedCacheFolderName = "TeleDisco-Cache";

    /// <summary>
    /// Resolve a pasta efetiva de cache do rclone com isolamento seguro (subpasta dedicada TeleDisco-Cache)
    /// e bloqueio contra loop dentro da própria unidade virtual montada.
    /// </summary>
    public static string ResolveEffectiveCacheDirectory(
        string? customCacheDirectory,
        string defaultCacheDirectory,
        string driveLetter)
    {
        if (string.IsNullOrWhiteSpace(customCacheDirectory))
        {
            return defaultCacheDirectory;
        }

        var full = Path.GetFullPath(customCacheDirectory.Trim());
        var validLetter = (driveLetter ?? DefaultDriveLetter).Trim().TrimEnd(':').ToUpperInvariant();
        if (DriveLetterRegex().IsMatch(validLetter))
        {
            var mountedPrefix = $"{validLetter}:\\";
            if (full.StartsWith(mountedPrefix, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(full.TrimEnd('\\'), $"{validLetter}:", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    $"A pasta de cache não pode ficar dentro da própria unidade virtual ({validLetter}:\\). Escolha outra unidade física.",
                    nameof(customCacheDirectory));
            }
        }

        var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var leafName = Path.GetFileName(trimmed);
        if (string.Equals(leafName, IsolatedCacheFolderName, StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        return Path.Combine(full, IsolatedCacheFolderName);
    }

    public static AppSettings Load(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                var defaults = new AppSettings();
                defaults.Normalize();
                return defaults;
            }

            var json = File.ReadAllText(filePath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            settings.Normalize();
            return settings;
        }
        catch
        {
            var fallback = new AppSettings();
            fallback.Normalize();
            return fallback;
        }
    }

    public void SaveAtomic(string filePath)
    {
        Normalize();
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmpPath = filePath + ".tmp";
        var json = JsonSerializer.Serialize(this, JsonOptions);
        File.WriteAllText(tmpPath, json);
        File.Move(tmpPath, filePath, overwrite: true);
    }

    [GeneratedRegex("^[D-Z]$", RegexOptions.Compiled)]
    public static partial Regex DriveLetterRegex();

    [GeneratedRegex(@"^\d+[KMGTP]i?$", RegexOptions.Compiled)]
    public static partial Regex VirtualDiskSizeRegex();
}
