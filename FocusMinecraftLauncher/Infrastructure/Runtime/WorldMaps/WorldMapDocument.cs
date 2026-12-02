using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FocusMinecraftLauncher.Infrastructure.Runtime.WorldMaps;

internal readonly record struct WorldMapPoint(int X, int Z)
{
    public override string ToString() => $"X {X}   Z {Z}";
}

internal readonly record struct WorldMapRegion(int X, int Z)
{
    public const int Size = 512;
    public const int CoordinateLimit = 30_001_024;
    public WorldMapPoint Center => new(X * Size + Size / 2, Z * Size + Size / 2);
    public static WorldMapRegion FromBlock(double x, double z) =>
        new((int)Math.Floor(x / Size), (int)Math.Floor(z / Size));

    public static bool TryParse(string file, out WorldMapRegion region)
    {
        var parts = Path.GetFileName(file).Split('.');
        if (parts is ["r", var xText, var zText, "mca"]
            && int.TryParse(xText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var x)
            && int.TryParse(zText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var z)
            && Math.Abs((long)x * Size) <= CoordinateLimit && Math.Abs((long)z * Size) <= CoordinateLimit)
        {
            region = new(x, z);
            return true;
        }
        region = default;
        return false;
    }
}

internal readonly record struct WorldMapPlayerLocation(WorldMapPoint Point, int Y, string Dimension)
{
    public bool IsOverworld => Dimension is "minecraft:overworld" or "overworld";
    public string DimensionName => Dimension switch
    {
        "minecraft:overworld" or "overworld" => "主世界",
        "minecraft:the_nether" or "the_nether" => "下界",
        "minecraft:the_end" or "the_end" => "末地",
        _ => Dimension
    };
    public string Coordinates => $"X {Point.X}  Y {Y}  Z {Point.Z}";
}

internal readonly record struct WorldMapTileKey(int X, int Z)
{
    public const int Size = 128;
    public int BlockX => X * Size;
    public int BlockZ => Z * Size;
    public WorldMapRegion Region => WorldMapRegion.FromBlock(BlockX, BlockZ);
    public string FileName => FormattableString.Invariant($"t.{X}.{Z}.tile");
    public static WorldMapTileKey FromBlock(double x, double z) =>
        new((int)Math.Floor(x / Size), (int)Math.Floor(z / Size));

    public static bool IsCacheFile(string file)
    {
        var parts = Path.GetFileName(file).Split('.');
        return parts is ["t", var x, var z, "tile"]
            && int.TryParse(x, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var tileX)
            && int.TryParse(z, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var tileZ)
            && Math.Abs((long)tileX * Size) <= WorldMapRegion.CoordinateLimit + WorldMapRegion.Size
            && Math.Abs((long)tileZ * Size) <= WorldMapRegion.CoordinateLimit + WorldMapRegion.Size;
    }
}

internal sealed record WorldMapMarker(Guid Id, string Name, int X, int Z)
{
    public WorldMapPoint Point => new(X, Z);
    public string Coordinates => Point.ToString();
}

internal sealed record WorldMapTile(BitmapSource? Image, bool Incomplete);

/// <summary>存档永远只读。地图图块与标记保存在启动器数据目录的不同位置。</summary>
internal sealed class WorldMapDocument
{
    internal const int MarkerLimit = 256;
    internal const int MarkerNameLimit = 40;
    private readonly Dictionary<WorldMapRegion, string> _regions;
    private readonly string _markerPath;
    private readonly string _cacheDirectory;
    private readonly Guid _cacheScope = Guid.NewGuid();
    private readonly bool _reusePreviousCache;
    private readonly ConcurrentDictionary<WorldMapTileKey, byte> _emptyTiles = new();
    private readonly ConcurrentDictionary<(int X, int Z), bool> _chunkCompletion = new();

    public WorldMapPlayerLocation? PlayerLocation { get; }
    public WorldMapPoint? PlayerPoint => PlayerLocation is { IsOverworld: true } player ? player.Point : null;
    public WorldMapPoint Start { get; }
    public int RegionCount => _regions.Count;
    public IReadOnlyList<WorldMapMarker> Markers { get; }
    public string MarkerNotice { get; }

    private WorldMapDocument(Dictionary<WorldMapRegion, string> regions, WorldMapPlayerLocation? player,
        string markerPath, string cacheDirectory, bool reusePreviousCache)
    {
        _regions = regions;
        _markerPath = markerPath;
        _cacheDirectory = cacheDirectory;
        _reusePreviousCache = reusePreviousCache;
        PlayerLocation = player;
        Start = PlayerPoint ?? ChooseStart(regions);
        try
        {
            Markers = ReadMarkers(markerPath);
            MarkerNotice = "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            Markers = [];
            MarkerNotice = "无法读取这个世界的地图标记。";
        }
    }

    public static WorldMapDocument Open(string saveDirectory, string launcherDirectory, Guid? profileId,
        bool reusePreviousCache, CancellationToken token)
    {
        var save = Path.TrimEndingDirectorySeparator(Path.GetFullPath(saveDirectory));
        if (!Directory.Exists(save)) throw new DirectoryNotFoundException("找不到这个存档的文件夹。");
        var regions = ReadRegions(Path.Combine(save, "dimensions", "minecraft", "overworld", "region"), token);
        if (regions.Count == 0) regions = ReadRegions(Path.Combine(save, "region"), token);
        var player = ReadLastPlayerLocation(save, profileId, token);

        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(save.ToUpperInvariant())));
        return new(regions, player, Path.Combine(launcherDirectory, "WorldMaps", key + ".json"),
            Path.Combine(CacheRoot(launcherDirectory), key), reusePreviousCache);
    }

    public static string CacheRoot(string launcherDirectory) => Path.Combine(launcherDirectory, "WorldMapCache");

    public bool Contains(WorldMapTileKey tile) => _regions.ContainsKey(tile.Region);

    public WorldMapTile ReadTile(WorldMapTileKey tile, int workers, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_emptyTiles.ContainsKey(tile) || !_regions.TryGetValue(tile.Region, out var path)) return new(null, false);

        var cachePath = Path.Combine(_cacheDirectory, tile.FileName);
        var stamp = new FileInfo(path);
        if (TryReadCache(cachePath, stamp) is { } pixels)
            return new(CreateImage(pixels), false);

        var length = stamp.Length;
        var timestamp = stamp.LastWriteTimeUtc.Ticks;
        var rendered = WorldMapRegionReader.Render(path, tile, workers, IsCompleteChunk, token);
        token.ThrowIfCancellationRequested();
        if (rendered.Pixels is null)
        {
            if (!rendered.Incomplete) _emptyTiles.TryAdd(tile, 0);
            return new(null, rendered.Incomplete);
        }

        if (!rendered.Incomplete)
        {
            stamp.Refresh();
            var reusable = rendered.CanReuseAcrossSessions && stamp.Exists && stamp.Length == length && stamp.LastWriteTimeUtc.Ticks == timestamp;
            WriteCache(cachePath, length, timestamp, rendered.Pixels, reusable);
        }
        return new(CreateImage(rendered.Pixels), rendered.Incomplete);
    }

    private bool IsCompleteChunk(int x, int z, CancellationToken token)
    {
        var key = (x, z);
        if (_chunkCompletion.TryGetValue(key, out var cached)) return cached;
        if (!_regions.TryGetValue(new WorldMapRegion(x >> 5, z >> 5), out var path)) return false;

        try
        {
            var complete = WorldMapRegionReader.ReadChunkCompletion(path, x, z, token);
            _chunkCompletion.TryAdd(key, complete);
            return complete;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }

    public void SaveMarkers(IReadOnlyList<WorldMapMarker> markers)
    {
        if (MarkerNotice.Length > 0) throw new InvalidDataException(MarkerNotice);
        WriteAtomically(_markerPath, stream => JsonSerializer.Serialize(stream, markers));
    }

    private static Dictionary<WorldMapRegion, string> ReadRegions(string directory, CancellationToken token)
    {
        var result = new Dictionary<WorldMapRegion, string>();
        if (!Directory.Exists(directory)) return result;
        foreach (var path in Directory.EnumerateFiles(directory, "r.*.mca"))
        {
            token.ThrowIfCancellationRequested();
            if (WorldMapRegion.TryParse(path, out var region)) result.TryAdd(region, path);
        }
        return result;
    }

    private static WorldMapPoint ChooseStart(Dictionary<WorldMapRegion, string> regions)
    {
        if (regions.Count == 0 || regions.ContainsKey(default)) return default;
        return regions.Keys.Select(region => region.Center)
            .MinBy(point => (long)point.X * point.X + (long)point.Z * point.Z);
    }

    private static WorldMapPlayerLocation? ReadLastPlayerLocation(string save, Guid? profileId, CancellationToken token)
    {
        var level = ReadPlayerFile(Path.Combine(save, "level.dat"), levelFile: true, token)
            ?? ReadPlayerFile(Path.Combine(save, "level.dat_old"), levelFile: true, token);
        if (level?.Location is { } embedded) return embedded;

        var playerId = level?.SinglePlayer ?? profileId;
        if (playerId is null || playerId == Guid.Empty) return null;
        var name = playerId.Value.ToString("D") + ".dat";
        var modern = Path.Combine(save, "players", "data", name);
        var legacy = Path.Combine(save, "playerdata", name);
        return ReadPlayerFile(modern, levelFile: false, token)?.Location
            ?? ReadPlayerFile(modern + "_old", levelFile: false, token)?.Location
            ?? ReadPlayerFile(legacy, levelFile: false, token)?.Location
            ?? ReadPlayerFile(legacy + "_old", levelFile: false, token)?.Location;
    }

    private static (Guid? SinglePlayer, WorldMapPlayerLocation? Location)? ReadPlayerFile(
        string path, bool levelFile, CancellationToken token)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var file = WorldMapRegionReader.OpenRead(path);
            using var payload = new MemoryStream();
            WorldMapRegionReader.ReadNbt(file, 1, payload, new byte[16 * 1024], token);
            var data = payload.GetBuffer().AsSpan(0, (int)payload.Length);
            return levelFile ? WorldMapNbt.ReadLevelPlayer(data) : (null, WorldMapNbt.ReadPlayer(data));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    private static WorldMapMarker[] ReadMarkers(string path)
    {
        if (!File.Exists(path)) return [];
        using var stream = WorldMapRegionReader.OpenRead(path);
        if (stream.Length > 1024 * 1024) throw new InvalidDataException("地图标记文件过大。");
        var markers = JsonSerializer.Deserialize<WorldMapMarker[]>(stream) ?? [];
        if (markers.Length > MarkerLimit || markers.Any(item => item is null || item.Id == Guid.Empty
            || string.IsNullOrWhiteSpace(item.Name) || item.Name.Length > MarkerNameLimit
            || Math.Abs((long)item.X) > WorldMapRegion.CoordinateLimit || Math.Abs((long)item.Z) > WorldMapRegion.CoordinateLimit))
            throw new InvalidDataException("地图标记格式无效。");
        return markers;
    }

    private const int CacheVersion = 3;
    private const int PreviousCacheVersion = 2;

    private int[]? TryReadCache(string path, FileInfo stamp)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = WorldMapRegionReader.OpenRead(path);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            var version = reader.ReadInt32();
            if (version is not (CacheVersion or PreviousCacheVersion)) return null;
            var length = reader.ReadInt64();
            var timestamp = reader.ReadInt64();
            var scope = Guid.Empty;
            var reusable = true;
            if (version == CacheVersion)
            {
                Span<byte> scopeBytes = stackalloc byte[16];
                stream.ReadExactly(scopeBytes);
                scope = new Guid(scopeBytes);
                reusable = reader.ReadBoolean();
            }

            // 跨图块判断和外部区块的结果只在本次打开地图期间复用。
            if (scope != _cacheScope &&
                (!_reusePreviousCache || !reusable || !stamp.Exists || stamp.Length != length || stamp.LastWriteTimeUtc.Ticks != timestamp))
                return null;
            using var compressed = new GZipStream(stream, CompressionMode.Decompress);
            var pixels = new int[WorldMapTileKey.Size * WorldMapTileKey.Size];
            compressed.ReadExactly(MemoryMarshal.AsBytes(pixels.AsSpan()));
            return compressed.ReadByte() == -1 ? pixels : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    private void WriteCache(string path, long length, long timestamp, int[] pixels, bool reusable)
    {
        try
        {
            WriteAtomically(path, stream =>
            {
                using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
                writer.Write(CacheVersion);
                writer.Write(length);
                writer.Write(timestamp);
                writer.Write(_cacheScope.ToByteArray());
                writer.Write(reusable);
                using var compressed = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true);
                compressed.Write(MemoryMarshal.AsBytes(pixels.AsSpan()));
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("地图缓存写入失败：{0}", error.GetType().Name);
        }
    }

    private static void WriteAtomically(string path, Action<Stream> write)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                write(stream);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static BitmapSource CreateImage(int[] pixels)
    {
        var size = WorldMapTileKey.Size;
        var image = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, pixels, size * 4);
        image.Freeze();
        return image;
    }
}
