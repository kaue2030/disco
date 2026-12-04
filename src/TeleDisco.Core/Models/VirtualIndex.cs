namespace TeleDisco.Core.Models;

public sealed class VirtualIndex
{
    public int SchemaVersion { get; set; } = 1;
    public long Revision { get; set; } = 0;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public long PrimaryChannelId { get; set; }

    public Dictionary<string, VirtualFolder> Folders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, VirtualFile> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<TrashEntry> Trash { get; set; } = new();

    public static VirtualIndex CreateEmpty(long primaryChannelId = 0)
    {
        var now = DateTime.UtcNow;
        var index = new VirtualIndex
        {
            SchemaVersion = 1,
            Revision = 0,
            UpdatedAtUtc = now,
            PrimaryChannelId = primaryChannelId
        };
        index.Folders["/"] = new VirtualFolder
        {
            Path = "/",
            CreatedUtc = now,
            ModifiedUtc = now
        };
        return index;
    }

    public VirtualIndex Clone()
    {
        var copy = new VirtualIndex
        {
            SchemaVersion = SchemaVersion,
            Revision = Revision,
            UpdatedAtUtc = UpdatedAtUtc,
            PrimaryChannelId = PrimaryChannelId,
            Folders = new Dictionary<string, VirtualFolder>(StringComparer.OrdinalIgnoreCase),
            Files = new Dictionary<string, VirtualFile>(StringComparer.OrdinalIgnoreCase),
            Trash = Trash.Select(t => t.Clone()).ToList()
        };

        foreach (var (key, folder) in Folders)
        {
            copy.Folders[key] = folder.Clone();
        }

        foreach (var (key, file) in Files)
        {
            copy.Files[key] = file.Clone();
        }

        return copy;
    }
}
