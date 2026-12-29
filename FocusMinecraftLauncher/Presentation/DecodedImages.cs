using System.Windows.Media.Imaging;

namespace FocusMinecraftLauncher.Presentation;

internal enum ImageArea { Home, Community, LocalSkin, OnlineSkin, Wallpaper, PackIcon }

/// <summary>只持有可再生成的静态图像。预算按解码像素估算，不包括界面仍在显示的图像和 GPU 纹理。</summary>
internal static class DecodedImages
{
    private const long MiB = 1024 * 1024;
    private sealed record Entry(object Value, long Bytes, long Expires, long Used);
    private static readonly Dictionary<(ImageArea Area, object Key), Entry> Items = [];
    private static readonly SemaphoreSlim Slots = new(3);
    private static readonly SemaphoreSlim EconomySlot = new(1);
    private static volatile bool _economy;
    private static long _budget = 80 * MiB;
    private static long _bytes;

    internal static void SetPolicy(bool lowPower, bool playing, bool hidden)
    {
        _economy = lowPower || playing || hidden;
        lock (Items)
        {
            _budget = (hidden ? 8 : playing ? 16 : lowPower ? 32 : 80) * MiB;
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
            if (!Items.TryGetValue((area, key), out var item)) return null;
            var now = Environment.TickCount64;
            if (item.Expires <= now)
            {
                Remove((area, key));
                return null;
            }
            Items[(area, key)] = item with { Used = now };
            return item.Value as T;
        }
    }

    internal static void Put(ImageArea area, object key, BitmapSource image, object? value = null,
        long extraBytes = 0, int minutes = 15)
    {
        if (!image.IsFrozen) return;
        var size = (long)image.PixelWidth * image.PixelHeight * Math.Max(4, (image.Format.BitsPerPixel + 7) / 8) + extraBytes;
        lock (Items)
        {
            Remove((area, key));
            if (size > _budget) return;
            var now = Environment.TickCount64;
            Items.Add((area, key), new(value ?? image, size, now + minutes * 60000L, now));
            _bytes += size;
            TrimLocked();
        }
    }

    private static void Remove((ImageArea Area, object Key) key)
    {
        if (Items.Remove(key, out var entry)) _bytes -= entry.Bytes;
    }

    private static long EffectiveBudget()
    {
        var memory = GC.GetGCMemoryInfo();
        var pressure = memory.HighMemoryLoadThresholdBytes > 0 &&
            memory.MemoryLoadBytes >= memory.HighMemoryLoadThresholdBytes * .85;
        return pressure ? Math.Min(12 * MiB, _budget) : _budget;
    }

    internal static (long Used, long Limit) Usage()
    {
        lock (Items) return (_bytes, EffectiveBudget());
    }

    private static void TrimLocked()
    {
        long limit = EffectiveBudget();
        while (_bytes > limit || Items.Count > 512)
            Remove(Items.MinBy(pair => pair.Value.Used).Key);
    }

    internal static void Maintain()
    {
        lock (Items)
        {
            if (Items.Count == 0) return;
            long now = Environment.TickCount64;
            foreach (var key in Items.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToArray())
                Remove(key);
            TrimLocked();
        }
    }

    internal static void Trim(ImageArea? area = null, long maximum = 0)
    {
        lock (Items)
        {
            var now = Environment.TickCount64;
            long kept = 0;
            foreach (var pair in Items.Where(p => area == null || p.Key.Area == area)
                         .OrderByDescending(p => p.Value.Used).ToArray())
            {
                if (pair.Value.Expires <= now || kept + pair.Value.Bytes > maximum) Remove(pair.Key);
                else kept += pair.Value.Bytes;
            }
        }
    }

    internal static long Size(ImageArea area)
    {
        lock (Items) return Items.Where(pair => pair.Key.Area == area).Sum(pair => pair.Value.Bytes);
    }
}
