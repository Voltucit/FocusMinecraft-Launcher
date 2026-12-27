using System.IO;
using System.Text.Json;

namespace FocusMinecraftLauncher.Infrastructure.Authentication;

internal sealed partial class PlayerSkinStore
{
    internal sealed record Metadata(long Stamp, long Length, DateTime Added, string Category = "",
        int Uses = 0, DateTime LastUsed = default, int SourceId = 0, string Uploader = "");

    private readonly object _gate = new();
    private Dictionary<string, Metadata>? _index;
    private string IndexPath => Path.Combine(_root, "library.json");
    private string Key(string path) => Path.GetRelativePath(_root, path);

    private Dictionary<string, Metadata> Index
    {
        get
        {
            if (_index != null) return _index;
            var entries = new Dictionary<string, Metadata>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(IndexPath))
            {
                try
                {
                    using var input = File.OpenRead(IndexPath);
                    var saved = JsonSerializer.Deserialize<Dictionary<string, Metadata>>(input);
                    if (saved != null)
                        foreach (var (key, value) in saved)
                            if (value is { Category: not null, Uploader: not null }) entries[key] = value;
                }
                catch (JsonException)
                {
                    // 可继续读取原 PNG，留存损坏的索引以便恢复。
                    File.Copy(IndexPath, IndexPath + $".{Guid.NewGuid():N}.bak");
                }
            }
            return _index = entries;
        }
    }

    private Entry Describe(string path, bool slim, bool favorite, FileInfo? file = null)
    {
        file ??= new FileInfo(path);
        var stamp = file.LastWriteTimeUtc.Ticks;
        long length = file.Length;
        if (length is 0 or > 1024 * 1024) throw new InvalidDataException("皮肤文件大小无效。");
        if (!Index.TryGetValue(Key(path), out var info) || info.Stamp != stamp || info.Length != length)
            info = new Metadata(stamp, length, file.CreationTimeUtc);
        return new Entry(path, slim, favorite, info);
    }

    // 路径只用于匹配实际枚举出的文件，不使用索引提供的路径读写 PNG。
    internal Dictionary<int, Entry> OnlineEntries(CancellationToken token)
    {
        lock (_gate)
        {
            var results = new Dictionary<int, Entry>();
            if (Index.Count == 0) return results;
            foreach (var entry in Scan(token, onlineOnly: true).Items)
                if (entry.Info.SourceId > 0 && (entry.Favorite || !results.ContainsKey(entry.Info.SourceId)))
                    results[entry.Info.SourceId] = entry;
            return results;
        }
    }

    private void SaveIndex()
    {
        var temporary = Path.Combine(_root, Path.GetRandomFileName());
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, Index);
            File.Move(temporary, IndexPath, true);
        }
        catch
        {
            _index = null;
            throw;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void CheckUnchanged(Entry entry)
    {
        var file = new FileInfo(entry.FilePath);
        if (!file.Exists || file.Length != entry.Info.Length || file.LastWriteTimeUtc.Ticks != entry.Info.Stamp)
            throw new InvalidDataException("皮肤文件已更改，请重新打开皮肤库。");
    }

    private Entry Update(Entry entry, Metadata info)
    {
        lock (_gate)
        {
            CheckUnchanged(entry);
            if (info == entry.Info) return entry;
            Index[Key(entry.FilePath)] = info;
            SaveIndex();
            return new Entry(entry.FilePath, entry.Slim, entry.Favorite, info);
        }
    }

    private Entry Move(Entry entry, string destination, bool slim, bool favorite, string category)
    {
        lock (_gate)
        {
            CheckUnchanged(entry);
            var info = entry.Info with { Category = category.Trim() };
            var index = Index;
            File.Move(entry.FilePath, destination);
            if (index.Remove(Key(entry.FilePath)) || info.Category.Length > 0)
            {
                index[Key(destination)] = info;
                try { SaveIndex(); }
                catch
                {
                    File.Move(destination, entry.FilePath);
                    throw;
                }
            }
            return new Entry(destination, slim, favorite, info);
        }
    }

    internal Entry SetCategory(Entry entry, string category) =>
        Update(entry, entry.Info with { Category = category.Trim() });

    // 分类只改索引，在一次原子写入中保存所有有效项。失败的条目仍留在多选列表中。
    internal Dictionary<Entry, Entry?> SetCategories(Entry[] items, string category, CancellationToken token)
    {
        lock (_gate)
        {
            var changed = new Dictionary<Entry, Entry?>();
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                try { CheckUnchanged(item); }
                catch (Exception error) when (IsImageError(error)) { continue; }
                changed[item] = item.Category == category ? item :
                    new Entry(item.FilePath, item.Slim, item.Favorite, item.Info with { Category = category });
            }
            var index = Index;
            foreach (var (old, entry) in changed)
                if (entry != null && entry != old) index[Key(entry.FilePath)] = entry.Info;
            if (changed.Any(pair => pair.Key != pair.Value)) SaveIndex();
            return changed;
        }
    }

    internal Entry RecordUse(Entry entry) =>
        Update(entry, entry.Info with { Uses = entry.Info.Uses + 1, LastUsed = DateTime.UtcNow });

    internal void Delete(Entry entry)
    {
        lock (_gate)
        {
            CheckUnchanged(entry);
            var key = Key(entry.FilePath);
            var index = Index;
            if (index.Remove(key)) SaveIndex();
            try { File.Delete(entry.FilePath); }
            catch
            {
                index[key] = entry.Info;
                SaveIndex();
                throw;
            }
        }
    }

    internal void Export(Entry entry, string folder)
    {
        CheckUnchanged(entry);
        var png = ReadPng(entry.FilePath);
        using var input = new MemoryStream(png, false);
        _ = OfficialSkinService.ReadSkinPixels(input, System.Windows.Media.PixelFormats.Bgra32);
        // 批量导出永不覆盖目标目录已有文件。
        var output = Path.Combine(folder, entry.Name + ".png");
        for (int n = 2; File.Exists(output); n++)
            output = Path.Combine(folder, $"{entry.Name} ({n}).png");
        WritePng(output, png, false, CancellationToken.None);
    }
}
