using System.IO;

namespace FocusMinecraftLauncher.Infrastructure.Runtime;

/// <summary>监听当前游戏目录的 versions；用户从资源管理器拖入版本后自动刷新实例列表。</summary>
public sealed class InstanceDirectoryWatcher : IDisposable
{
    private readonly FileSystemWatcher _watcher;
    private readonly Timer _timer;
    private readonly Action _changed;
    private readonly string _versionsDirectory;
    private readonly string _versionsPrefix;
    private int _pending;

    public InstanceDirectoryWatcher(string root, Action changed)
    {
        root = Path.GetFullPath(root);
        _versionsDirectory = Path.Combine(root, "versions");
        _versionsPrefix = _versionsDirectory + Path.DirectorySeparatorChar;
        _changed = changed;
        _timer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
        _watcher = new FileSystemWatcher(root)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 64 * 1024
        };
        _watcher.Created += OnChanged;
        _watcher.Changed += OnChanged;
        _watcher.Deleted += OnChanged;
        _watcher.Renamed += OnRenamed;
        _watcher.Error += (_, _) => Schedule();
        _watcher.EnableRaisingEvents = true;
    }

    private void OnChanged(object sender, FileSystemEventArgs e)
    {
        if (AffectsInstanceList(e.FullPath, e.ChangeType != WatcherChangeTypes.Changed)) Schedule();
    }

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        if (AffectsInstanceList(e.FullPath, true) || AffectsInstanceList(e.OldFullPath, true)) Schedule();
    }

    private bool AffectsInstanceList(string path, bool entryChanged)
    {
        if (!path.StartsWith(_versionsPrefix, StringComparison.OrdinalIgnoreCase))
            return entryChanged && path.Equals(_versionsDirectory, StringComparison.OrdinalIgnoreCase);

        var relative = path.AsSpan(_versionsPrefix.Length);
        var separator = Path.DirectorySeparatorChar;
        var index = relative.IndexOf(separator);
        if (index < 0) return entryChanged;
        var id = relative[..index];
        var file = relative[(index + 1)..];
        if (file.Contains(separator)) return false;

        // 存档和日志更新无需重新读取版本元数据。
        return file.Equals(InstanceStore.FileName, StringComparison.OrdinalIgnoreCase)
            || file.Equals(InstanceStore.DependencyMarker, StringComparison.OrdinalIgnoreCase)
            || file.Equals("icon.png", StringComparison.OrdinalIgnoreCase)
            || file.Equals("fmlauncher.pack-icon.png", StringComparison.OrdinalIgnoreCase)
            || file.StartsWith("fmlauncher.icon.", StringComparison.OrdinalIgnoreCase)
            || (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                && file[..^5].Equals(id, StringComparison.OrdinalIgnoreCase));
    }

    private void Schedule()
    {
        Interlocked.Exchange(ref _pending, 1);
        // 复制一个版本会连续产生大量事件；等目录安静 800ms 后再扫描，避免读到半截 JSON。
        try { _timer.Change(800, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
    }

    private void Flush()
    {
        if (Interlocked.Exchange(ref _pending, 0) == 0) return;
        try { _changed(); }
        catch (Exception) { }
    }

    public void Dispose()
    {
        _watcher.EnableRaisingEvents = false;
        _watcher.Dispose();
        _timer.Dispose();
    }
}
