using System.Windows.Media.Imaging;

namespace FocusMinecraftLauncher.Presentation;

internal enum ImageArea { Home, Community, LocalSkin, OnlineSkin, Wallpaper, PackIcon }

/// <summary>只持有可再生成的静态图像。预算按解码像素估算，不包括界面仍在显示的图像和 GPU 纹理。</summary>
internal static class DecodedImages
{
    private const long MiB = 1024 * 1024;
    private readonly record struct Entry((ImageArea Area, object Key) Key, object Image, long Bytes, long Expires);
    private static readonly Dictionary<(ImageArea Area, object Key), LinkedListNode<Entry>> Items = [];
    // 队首最久未使用，命中只移动原有节点。大幅缩减预算时无需反复扫描整个缓存。
    private static readonly LinkedList<Entry> Recent = new();
    private static readonly SemaphoreSlim Slots = new(3);
    private static readonly SemaphoreSlim EconomySlot = new(1);
    private static volatile bool _economy;
    private static long _budget = 80 * MiB;
    private static long _bytes;

    internal static void SetPolicy(bool lowPower, bool playing, bool hidden, long availableBytes, bool pressure)
    {
        _economy = lowPower || playing || hidden || pressure;
        // 每 256 MiB 可用物理内存分配 4 MiB，按窗口状态再限制上限，避免微小波动反复淘汰。
        var cap = hidden ? 4 : playing ? 12 : lowPower ? 32 : 80;
        if (pressure) cap = Math.Min(cap, 12);
        var budget = Math.Clamp(availableBytes / (256 * MiB) * 4, 4, cap) * MiB;
        lock (Items)
        {
            _budget = budget;
            TrimLocked();
        }
    }

    // 只限解码，不在等待网络时占用工作名额。
    internal static async Task<T> DecodeAsync<T>(Func<T> decode, CancellationToken token = default)
    {
        await Slots.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var limited = _economy;
            if (limited) await EconomySlot.WaitAsync(token).ConfigureAwait(false);
            try { return await Task.Run(decode, token).ConfigureAwait(false); }
            finally { if (limited) EconomySlot.Release(); }
        }
        finally { Slots.Release(); }
    }

    internal static T? Get<T>(ImageArea area, object key) where T : class
    {
        lock (Items)
        {
            if (!Items.TryGetValue((area, key), out var node)) return null;
            if (node.Value.Expires <= Environment.TickCount64)
            {
                Remove(node);
                return null;
            }
            if (node != Recent.Last)
            {
                Recent.Remove(node);
                Recent.AddLast(node);
            }
            return node.Value.Image as T;
        }
    }

    internal static void Put(ImageArea area, object key, BitmapSource image, object? value = null,
        long extraBytes = 0, int minutes = 15)
    {
        if (!image.IsFrozen) return;
        var size = (long)image.PixelWidth * image.PixelHeight * Math.Max(4, (image.Format.BitsPerPixel + 7) / 8) + extraBytes;
        lock (Items)
        {
            if (Items.TryGetValue((area, key), out var previous)) Remove(previous);
            if (size > _budget) return;
            var entry = new Entry((area, key), value ?? image, size, Environment.TickCount64 + minutes * 60000L);
            Items.Add(entry.Key, Recent.AddLast(entry));
            _bytes += size;
            TrimLocked();
        }
    }

    private static void Remove(LinkedListNode<Entry> node)
    {
        Items.Remove(node.Value.Key);
        Recent.Remove(node);
        _bytes -= node.Value.Bytes;
    }

    internal static (long Used, long Limit) Usage()
    {
        lock (Items) return (_bytes, _budget);
    }

    private static void TrimLocked()
    {
        while ((_bytes > _budget || Items.Count > 512) && Recent.First is { } oldest)
            Remove(oldest);
    }

    internal static void Maintain() => Trim(maximum: long.MaxValue);

    internal static void Trim(ImageArea? area = null, long maximum = 0)
    {
        lock (Items)
        {
            var now = Environment.TickCount64;
            for (var node = Recent.Last; node != null;)
            {
                var previous = node.Previous;
                var entry = node.Value;
                if (area == null || entry.Key.Area == area)
                {
                    if (entry.Expires <= now || entry.Bytes > maximum) Remove(node);
                    else maximum -= entry.Bytes;
                }
                node = previous;
            }
        }
    }

    internal static long Size(ImageArea area)
    {
        lock (Items)
        {
            long bytes = 0;
            foreach (var entry in Recent)
                if (entry.Key.Area == area) bytes += entry.Bytes;
            return bytes;
        }
    }
}
