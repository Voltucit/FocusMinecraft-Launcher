using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FocusMinecraftLauncher.Presentation;
using FocusMinecraftLauncher.Preview;
using FocusMinecraftLauncher.Features.Home.Models;

namespace FocusMinecraftLauncher.Features.Home.Views;

internal static class TileResources
{
    private const int Limit = 16 * 1024 * 1024;
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, MaxConnectionsPerServer = 4,
        AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });
    private static readonly Dictionary<string, (byte[] Data, long Expiry)> Cache = new();
    private static readonly SemaphoreSlim Slots = new(6);
    private static readonly SemaphoreSlim ImageReadSlots = new(3);
    private static readonly SemaphoreSlim[] ImageGates = Enumerable.Range(0, 31).Select(_ => new SemaphoreSlim(1)).ToArray();

    private const int MB = 1024 * 1024;
    private static int _activeSurfaces;

    // 不可见时只留少量最近使用的图像，活动控件仍持有的图像不受缓存淘汰影响。
    private static IDisposable? _load;
    private static long _nextTrim;
    private static bool _economy;

    internal static void SetEconomy(bool economy)
    {
        lock (Cache)
        {
            if (_economy == economy) return;
            _economy = economy;
            if (economy) Cache.Clear();
        }
    }

    public static void BeginSurface(PreviewSession session)
    {
        if (++_activeSurfaces != 1) return;
        TilePulse.SetLimit(session.HomeAnimationFps);
        _load = SystemSampler.WatchLoad(() => Maintain(session));
    }

    private static void Maintain(PreviewSession session)
    {
        TilePulse.UpdateRate();
        long now = Environment.TickCount64;
        bool lowMemory = SystemSampler.MemoryLoad >= 85;
        bool economy = session.LowPowerMode || session.GameRunning;
        if (now < _nextTrim && !lowMemory) return;
        if (now >= _nextTrim)
        {
            _nextTrim = now + 60000;
            if (session.HomeLayoutReadError == null) HomeMovieCache.Maintain(session.SavedHomePlan);
        }
        TrimImages((lowMemory ? 12 : economy ? 16 : 64) * MB);
        lock (Cache)
        {
            if (lowMemory || economy) Cache.Clear();
            else foreach (var key in Cache.Where(p => p.Value.Expiry <= now).Select(p => p.Key).ToArray())
                Cache.Remove(key);
        }
    }

    public static void EndSurface()
    {
        if (--_activeSurfaces != 0) return;
        _load?.Dispose();
        _load = null;
        TrimImages(12 * MB);
        lock (Cache) Cache.Clear();
    }

    internal static (long Images, long Resources) CacheSize()
    {
        long images, bytes;
        images = DecodedImages.Size(ImageArea.Home);
        lock (Cache) bytes = Cache.Values.Sum(value => (long)value.Data.Length);
        return (images, bytes);
    }

    internal static string CacheSummary()
    {
        var (images, bytes) = CacheSize();
        return $"图片缓存 {images / (double)MB:0.#} MB，资源缓存 {bytes / (double)MB:0.#} MB";
    }

    private static void TrimImages(long maximum) => DecodedImages.Trim(ImageArea.Home, maximum);

    internal static int EdgeFor(System.Windows.FrameworkElement element)
    {
        var dpi = VisualTreeHelper.GetDpi(element);
        double pixels = Math.Max(element.ActualWidth * dpi.DpiScaleX, element.ActualHeight * dpi.DpiScaleY);
        return pixels switch { <= 0 => 1536, <= 384 => 768, <= 900 => 1536, _ => 2560 };
    }

    public static Color Color(string text, Color fallback)
    {
        if (text is not { Length: 7 or 9 } || text[0] != '#' ||
            !uint.TryParse(text.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)) return fallback;
        return System.Windows.Media.Color.FromArgb(text.Length == 9 ? (byte)(v >> 24) : (byte)255,
            (byte)(v >> 16), (byte)(v >> 8), (byte)v);
    }

    public static bool Local(string path) => Path.IsPathFullyQualified(path) && path.Length > 2 &&
        char.IsAsciiLetter(path[0]) && path[1] == ':' && !path.AsSpan(2).Contains(':');
    public static bool Web(Uri uri) => uri.IsAbsoluteUri && uri.Scheme is "https" or "http" &&
        uri.UserInfo.Length == 0 && !string.IsNullOrEmpty(uri.Host);

    public static async Task<byte[]> ReadAsync(string source, CancellationToken token, bool cache = true)
    {
        token.ThrowIfCancellationRequested();
        if (Local(source))
            return await Task.Run(async () =>
            {
                await using var stream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, true);
                return await ReadLimited(stream, stream.Length, token).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || !Web(uri)) throw new InvalidDataException("请设置文件或网页地址。");
        if (cache)
            lock (Cache)
                if (Cache.TryGetValue(source, out var hit) && hit.Expiry > Environment.TickCount64) return hit.Data;

        await Slots.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    var data = await Fetch(uri, timeout.Token, ReadLimited).ConfigureAwait(false);
                    if (cache)
                    {
                        lock (Cache)
                        {
                            // 窗口可能在请求期间进入后台，避免已清空的原始资源缓存被迟到的响应重新填满。
                            if (_economy || _activeSurfaces == 0) return data;
                            Cache.Remove(source);
                            while (Cache.Count >= 40 || Cache.Values.Sum(v => v.Data.Length) + data.Length > 32 * 1024 * 1024)
                                Cache.Remove(Cache.MinBy(p => p.Value.Expiry).Key);
                            Cache[source] = (data, Environment.TickCount64 + 300000);
                        }
                    }
                    return data;
                }
                catch (HttpRequestException ex) when (attempt == 0 && (ex.StatusCode == null || (int)ex.StatusCode >= 500))
                { await Task.Delay(500, timeout.Token).ConfigureAwait(false); }
            }
        }
        finally { Slots.Release(); }
    }

    // 视频直链以小缓冲区复制到播放器专用的临时文件，不把整个视频放进图片缓存。
    internal static async Task CopyMovieAsync(string source, Stream output, CancellationToken token)
    {
        if (!Uri.TryCreate(source,UriKind.Absolute,out var uri) || !Web(uri)) throw new InvalidDataException();
        await Slots.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    await Fetch(uri,timeout.Token,Copy).ConfigureAwait(false);
                    return;
                }
                catch (HttpRequestException ex) when (attempt == 0 && (ex.StatusCode == null || (int)ex.StatusCode >= 500))
                {
                    output.SetLength(0);
                    output.Position = 0;
                    await Task.Delay(500,timeout.Token).ConfigureAwait(false);
                }
            }
        }
        finally { Slots.Release(); }

        async Task<bool> Copy(Stream input,long? size,CancellationToken ct)
        {
            const int maximum = 256 * 1024 * 1024;
            if (size is < 12 or > maximum) throw new InvalidDataException();
            byte[] buffer = new byte[81920];
            await input.ReadExactlyAsync(buffer.AsMemory(0,12),ct).ConfigureAwait(false);
            if (!buffer.AsSpan(4,4).SequenceEqual("ftyp"u8)) throw new InvalidDataException();
            await output.WriteAsync(buffer.AsMemory(0,12),ct).ConfigureAwait(false);
            int count;
            while ((count = await input.ReadAsync(buffer,ct).ConfigureAwait(false)) > 0)
            {
                if (output.Position + count > maximum) throw new InvalidDataException();
                await output.WriteAsync(buffer.AsMemory(0,count),ct).ConfigureAwait(false);
            }
            return true;
        }
    }

    private static async Task<T> Fetch<T>(Uri uri, CancellationToken token, Func<Stream,long?,CancellationToken,Task<T>> read)
    {
        for (int hop = 0; hop <= 4; hop++)
        {
            using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } redirect)
            {
                var next = new Uri(uri, redirect);
                if (!Web(next) || uri.Scheme == "https" && next.Scheme != "https") throw new InvalidDataException("无效的重定向。");
                uri = next;
                continue;
            }
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            return await read(stream, response.Content.Headers.ContentLength, token).ConfigureAwait(false);
        }
        throw new InvalidDataException("重定向次数过多。");
    }

    private static async Task<byte[]> ReadLimited(Stream stream, long? size, CancellationToken token)
    {
        if (size > Limit) throw new InvalidDataException("资源超过 16 MB。");
        using var result = new MemoryStream();
        byte[] buffer = new byte[81920];
        while (await stream.ReadAsync(buffer, token).ConfigureAwait(false) is int n && n > 0)
        {
            if (result.Length + n > Limit) throw new InvalidDataException("资源超过 16 MB。");
            result.Write(buffer, 0, n);
        }
        return result.ToArray();
    }

    public static async Task<string> TextAsync(string url, CancellationToken token, bool cache = true)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !Web(uri)) throw new InvalidDataException();
        var data = await ReadAsync(url, token, cache).ConfigureAwait(false);
        if (data.Length > 1024 * 1024) throw new InvalidDataException("响应过大。");
        return Encoding.UTF8.GetString(data);
    }

    // 尺寸档位作为缓存键，避免给缩略图保留原尺寸像素。磁盘标识和解码都放到后台。
    public static Task<BitmapSource> ImageAsync(string source, CancellationToken token, bool cache = true, int edge = 1536) =>
        Task.Run(async () =>
        {
            var key = (source, edge);
            var gate = ImageGates[(key.GetHashCode() & int.MaxValue) % ImageGates.Length];
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                long changed = 0, length = 0;
                bool local = Local(source);
                if (cache && local)
                {
                    var file = new FileInfo(source);
                    changed = file.LastWriteTimeUtc.Ticks;
                    length = file.Length;
                }
                var identity = (source, edge, changed, length);
                if (cache && DecodedImages.Get<BitmapSource>(ImageArea.Home, identity) is { } hit) return hit;
                await ImageReadSlots.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var data = await ReadAsync(source, token, false).ConfigureAwait(false);
                    var result = await DecodedImages.DecodeAsync(() =>
                    {
                        using var stream = new MemoryStream(data, false);
                        return BackgroundImageStore.Decode(stream, edge);
                    }, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (cache) DecodedImages.Put(ImageArea.Home, identity, result, extraBytes: data.Length, minutes: 5);
                    return result;
                }
                finally { ImageReadSlots.Release(); }
            }
            finally { gate.Release(); }
        }, token);
}
