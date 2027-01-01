using System.IO;
using System.Text.Json;
using FMCore.Versions;
using FocusMinecraftLauncher.Preview;

namespace FocusMinecraftLauncher.Infrastructure.Runtime;

public static partial class InstanceStore
{
    /// <summary>会话只持有当前目录的索引。由串行刷新队列在后台线程读取和更新。</summary>
    internal sealed class VersionIndex(string root)
    {
        private readonly record struct Stamp(long Written, long Created, long Length)
        {
            public static Stamp Of(string path)
            {
                if (string.IsNullOrEmpty(path)) return default;
                var file = new FileInfo(path);
                return file.Exists ? new(file.LastWriteTimeUtc.Ticks, file.CreationTimeUtc.Ticks, file.Length) : default;
            }
        }

        private sealed record Card(string Name, string Version, string Loader, string LoaderVersion, bool Favorite);
        private sealed record Entry(Stamp Stamp, VersionData Data, Card? Display);

        // 以下内容只在本次运行中复用，不将账号、资源来源、图片路径等写入磁盘索引。
        private readonly record struct Icons(Stamp Custom, Stamp Pack, Stamp Icon, Stamp PackIcon)
        {
            public static Icons Read(string directory, string custom, string pack) => new(
                Stamp.Of(custom), Stamp.Of(pack), Stamp.Of(Path.Combine(directory, "icon.png")),
                Stamp.Of(Path.Combine(directory, "fmlauncher.pack-icon.png")));
        }

        private sealed record Loaded(VersionData[] Chain, string Issue, Stamp Settings, string Custom, string Pack,
            Icons Icons, PreviewInstance Instance, Card Card);

        public string Root { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        private string CacheKey => "instance-list-v1|" + Root.ToUpperInvariant();
        private Dictionary<string, Entry> _entries = [];
        private Dictionary<string, Loaded> _loaded = [];

        // 返回的卡片仅用于展示。真正的实例路径始终由本次 FMCore 目录枚举提供。
        public PreviewInstance[] Restore()
        {
            try
            {
                var text = CommunityCache.ReadText(CacheKey, TimeSpan.FromDays(30));
                if (text == null || JsonSerializer.Deserialize<Dictionary<string, Entry>>(text) is not { } entries) return [];
                var preview = new List<PreviewInstance>();
                foreach (var (folder, entry) in entries)
                {
                    if (string.IsNullOrWhiteSpace(folder) || folder is "." or ".."
                        || folder.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                        || entry?.Data is not { Libraries: not null } data || string.IsNullOrWhiteSpace(data.Id)
                        || data.Id is "." or ".." || data.Id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                        || data.Libraries.Any(string.IsNullOrEmpty)) return [];
                    if (entry.Display is not { } card) continue;
                    if (card.Name == null || card.Version == null || card.Loader == null || card.LoaderVersion == null) return [];
                    preview.Add(new(data.Id, card.Name, card.Version, card.Loader, data.Type ?? "release")
                    {
                        Root = Root, DirectoryPath = Path.Combine(Root, "versions", folder),
                        LoaderVersion = card.LoaderVersion, IsFavorite = card.Favorite
                    });
                }
                _entries = entries;
                return preview.ToArray();
            }
            catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning("版本索引不可用：{0}", error.Message);
                return [];
            }
        }

        public async Task<IReadOnlyList<PreviewInstance>> ScanAsync(CancellationToken token,
            string preferredId, IProgress<PreviewInstance>? preview)
        {
            token.ThrowIfCancellationRequested();
            var directories = new MinecraftVersionReader().GetVersionDirectories(Root);
            var versions = new List<MinecraftVersion>(directories.Length);
            var entries = new Dictionary<string, Entry>(directories.Length);
            var versionsChanged = directories.Length != _entries.Count;
            foreach (var directory in directories)
            {
                token.ThrowIfCancellationRequested();
                var folder = Path.GetFileName(directory);
                var path = VersionFile(directory);
                var stamp = Stamp.Of(path);
                VersionData data;
                if (stamp != default && _entries.TryGetValue(folder, out var old) && old.Stamp == stamp)
                    data = old.Data;
                else
                {
                    versionsChanged = true;
                    data = await ReadDataAsync(path, token).ConfigureAwait(false);
                }
                entries.Add(folder, new(stamp, data, null));
                versions.Add(new(data.Id, data.Type, directory, data.Parent, data.MainClass));
            }

            // 版本集合未变时复用已核对的继承链。增删或改动时由核心重新解析父子关系。
            var loaded = new Dictionary<string, Loaded>(versions.Count);
            var loaderGames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // 继承关系依赖完整版本表。先读目标实例的设置和图标，列表仍按原目录顺序生成。
            var preferred = preview == null ? -1 : versions.FindIndex(version => version.Id == preferredId);
            if (preferred >= 0)
            {
                var first = Load(versions[preferred]);
                if (first.Settings != default || !File.Exists(Path.Combine(first.Instance.DirectoryPath, DependencyMarker)))
                    preview!.Report(first.Instance);
            }
            for (int i = 0; i < versions.Count; i++)
                if (i != preferred) Load(versions[i]);

            Loaded Load(MinecraftVersion version)
            {
                token.ThrowIfCancellationRequested();
                var directory = version.Directory;
                var folder = Path.GetFileName(directory);
                _loaded.TryGetValue(folder, out var row);
                var parts = row?.Chain;
                var issue = row?.Issue ?? "";
                if (versionsChanged || parts == null)
                {
                    var resolved = ResolveChain(version, versions);
                    issue = resolved.Issue;
                    parts = resolved.Chain.Select(part => entries[Path.GetFileName(part.Directory)].Data).ToArray();
                }
                var settings = Stamp.Of(Path.Combine(directory, FileName));
                if (row == null || row.Settings != settings || row.Issue != issue
                    || !parts.SequenceEqual(row.Chain) || row.Icons != Icons.Read(directory, row.Custom, row.Pack))
                {
                    var item = CreateInstance(version, parts, Root, issue);
                    var custom = item.Options.IconPath;
                    var pack = item.Options.PackIconPath;
                    row = new(parts, issue, settings, custom, pack, Icons.Read(directory, custom, pack), item,
                        new(item.Name, item.Version, item.Loader, item.LoaderVersion, item.IsFavorite));
                }
                loaded.Add(folder, row);
                if (row.Card.Loader != "原版") loaderGames.Add(row.Card.Version);
                return row;
            }

            var result = new List<PreviewInstance>(versions.Count);
            foreach (var version in versions)
            {
                var folder = Path.GetFileName(version.Directory);
                var row = loaded[folder];
                var entry = entries[folder];
                // 自动补装的父版本隐藏，用户有独立配置的原版仍可选择。
                if (row.Settings == default && (File.Exists(Path.Combine(row.Instance.DirectoryPath, DependencyMarker))
                    || row.Card.Loader == "原版" && loaderGames.Contains(entry.Data.Id))) continue;
                entries[folder] = entry with { Display = row.Card };
                result.Add(row.Instance);
            }

            token.ThrowIfCancellationRequested();
            if (versionsChanged || entries.Any(pair => _entries[pair.Key].Display != pair.Value.Display))
                CommunityCache.WriteText(CacheKey, JsonSerializer.Serialize(entries));
            _entries = entries;
            _loaded = loaded;
            return result;
        }
    }
}
