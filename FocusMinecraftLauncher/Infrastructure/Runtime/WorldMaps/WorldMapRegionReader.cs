using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

namespace FocusMinecraftLauncher.Infrastructure.Runtime.WorldMaps;

internal sealed record WorldMapRaster(int[]? Pixels, bool Incomplete, bool CanReuseAcrossSessions);

internal static class WorldMapRegionReader
{
    private const int SectorSize = 4096;
    private const int ChunksPerRegion = 32;
    private const int ChunkSize = 16;
    private const int ChunksPerTile = WorldMapTileKey.Size / ChunkSize;
    private const int MinimumConnectedChunks = 8;
    private static readonly (int X, int Z)[] Adjacent = [(-1, 0), (1, 0), (0, -1), (0, 1)];
    private const int MaximumNbtSize = 32 * 1024 * 1024;

    internal static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    [Flags]
    private enum TileContents { None = 0, Terrain = 1, Incomplete = 2, External = 4 }

    internal static WorldMapRaster Render(string path, WorldMapTileKey tile, int workers,
        Func<int, int, CancellationToken, bool> isCompleteChunk, CancellationToken token)
    {
        using var file = OpenRead(path);
        var header = new byte[SectorSize];
        file.ReadExactly(header);

        const int tileSize = WorldMapTileKey.Size;
        var region = tile.Region;
        var firstX = (tile.BlockX - region.X * WorldMapRegion.Size) / ChunkSize;
        var firstZ = (tile.BlockZ - region.Z * WorldMapRegion.Size) / ChunkSize;
        var rows = new List<int>(ChunksPerTile);
        for (var row = 0; row < ChunksPerTile; row++)
        {
            var firstSlot = (firstZ + row) * ChunksPerRegion + firstX;
            if (header.AsSpan(firstSlot * 4, ChunksPerTile * 4).ContainsAnyExcept((byte)0))
                rows.Add(row);
        }
        if (rows.Count == 0) return new(null, false, false);

        var pixels = new int[tileSize * tileSize];
        var heights = new short[pixels.Length];
        var complete = new bool[ChunksPerTile * ChunksPerTile];
        var workerCount = Math.Clamp(workers, 1, rows.Count);
        TileContents PaintRows(FileStream input, int worker) =>
            RenderRows(input, path, region, firstX, firstZ, rows, header, pixels, heights, complete, worker, workerCount, token);

        TileContents contents;
        if (workerCount == 1) contents = PaintRows(file, 0);
        else
        {
            // 每个工作项有独立的文件游标和解压缓冲，只写自己负责的行。
            var results = new TileContents[workerCount];
            Parallel.For(0, workerCount, new ParallelOptions { MaxDegreeOfParallelism = workerCount, CancellationToken = token }, worker =>
            {
                try
                {
                    using var sibling = worker == 0 ? null : OpenRead(path);
                    results[worker] = PaintRows(sibling ?? file, worker);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    results[worker] = TileContents.Incomplete;
                }
            });
            contents = TileContents.None;
            foreach (var result in results) contents |= result;
        }

        var incomplete = contents.HasFlag(TileContents.Incomplete);
        if (!contents.HasFlag(TileContents.Terrain)) return new(null, incomplete, false);
        var consultedNeighbors = SuppressFragments(tile, complete, pixels, isCompleteChunk, token);
        if (!pixels.AsSpan().ContainsAnyExcept(0)) return new(null, incomplete, false);
        Shade(pixels, heights, token);
        return new(pixels, incomplete, !incomplete && !consultedNeighbors && !contents.HasFlag(TileContents.External));
    }

    private static TileContents RenderRows(FileStream file, string path, WorldMapRegion region, int firstX, int firstZ,
        IReadOnlyList<int> rows, byte[] header, int[] pixels, short[] heights, bool[] complete, int worker, int workerCount,
        CancellationToken token)
    {
        const int tileSize = WorldMapTileKey.Size;
        var contents = TileContents.None;
        var directory = Path.GetDirectoryName(path)!;
        using var payload = new MemoryStream();
        var copyBuffer = new byte[32 * 1024];
        Span<int> topColors = stackalloc int[ChunkSize * ChunkSize];
        Span<short> topHeights = stackalloc short[ChunkSize * ChunkSize];
        for (var index = worker; index < rows.Count; index += workerCount)
        {
            var chunkZ = rows[index];
            for (var chunkX = 0; chunkX < ChunksPerTile; chunkX++)
            {
                token.ThrowIfCancellationRequested();
                var headerSlot = (firstZ + chunkZ) * ChunksPerRegion + firstX + chunkX;
                var location = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(headerSlot * 4, 4));
                if (location == 0) continue;
                try
                {
                    var worldX = region.X * ChunksPerRegion + firstX + chunkX;
                    var worldZ = region.Z * ChunksPerRegion + firstZ + chunkZ;
                    if (ReadChunk(file, directory, worldX, worldZ, location, payload, copyBuffer, token))
                        contents |= TileContents.External;

                    var terrain = WorldMapNbt.ReadTerrain(payload.GetBuffer().AsSpan(0, (int)payload.Length));
                    if (!terrain.Complete) continue;
                    complete[chunkZ * ChunksPerTile + chunkX] = true;
                    topColors.Clear();
                    topHeights.Clear();
                    if (!ReadSurface(terrain.Sections, topColors, topHeights)) continue;

                    contents |= TileContents.Terrain;
                    for (var z = 0; z < ChunkSize; z++)
                    {
                        var tileOffset = (chunkZ * ChunkSize + z) * tileSize + chunkX * ChunkSize;
                        topColors.Slice(z * ChunkSize, ChunkSize).CopyTo(pixels.AsSpan(tileOffset, ChunkSize));
                        topHeights.Slice(z * ChunkSize, ChunkSize).CopyTo(heights.AsSpan(tileOffset, ChunkSize));
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    // 游戏正在存盘时，单个区块不可读不会阻断同一图块的其余区块。
                    contents |= TileContents.Incomplete;
                }
            }
        }
        return contents;
    }

    internal static bool ReadChunkCompletion(string path, int x, int z, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var file = OpenRead(path);
        file.Position = 4 * ((z & 31) * ChunksPerRegion + (x & 31));
        Span<byte> entry = stackalloc byte[4];
        file.ReadExactly(entry);
        var location = BinaryPrimitives.ReadUInt32BigEndian(entry);
        if (location == 0) return false;
        using var payload = new MemoryStream();
        ReadChunk(file, Path.GetDirectoryName(path)!, x, z, location, payload, new byte[32 * 1024], token);
        return WorldMapNbt.IsCompleteChunk(payload.GetBuffer().AsSpan(0, (int)payload.Length));
    }

    private static bool ReadChunk(FileStream file, string directory, int x, int z, uint location, MemoryStream payload,
        byte[] copyBuffer, CancellationToken token)
    {
        var offset = (long)(location >> 8) * SectorSize;
        var sectors = (int)(location & 255);
        Span<byte> header = stackalloc byte[5];
        if (sectors == 0 || offset < 2 * SectorSize || offset + header.Length > file.Length)
            throw new InvalidDataException("区块文件偏移无效。");
        file.Position = offset;
        file.ReadExactly(header);
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length < 1 || length > sectors * SectorSize - 4 || offset + length + 4 > file.Length)
            throw new InvalidDataException("区块文件长度无效。");

        var compression = header[4];
        if ((compression & 0x80) == 0)
        {
            ReadInlineChunk(file, length - 1, compression, payload, copyBuffer, token);
            return false;
        }
        var name = FormattableString.Invariant($"c.{x}.{z}.mcc");
        using var external = OpenRead(Path.Combine(directory, name));
        ReadNbt(external, compression & 0x7f, payload, copyBuffer, token);
        return true;
    }

    // 小连通组碰到图块边缘时，检查相邻图块，避免沿渲染图块的接缝剪掉地形。
    private static bool SuppressFragments(WorldMapTileKey tile, bool[] complete, int[] pixels,
        Func<int, int, CancellationToken, bool> isCompleteChunk, CancellationToken token)
    {
        if (!complete.AsSpan().Contains(false)) return false;

        var consultedNeighbors = false;
        bool CheckNeighbor(int nextX, int nextZ) =>
            isCompleteChunk(tile.BlockX / ChunkSize + nextX, tile.BlockZ / ChunkSize + nextZ, token);
        for (var z = 0; z < ChunksPerTile; z++)
        {
            token.ThrowIfCancellationRequested();
            for (var x = 0; x < ChunksPerTile; x++)
            {
                if (!complete[z * ChunksPerTile + x]) continue;
                if (HasConnectedTerrain(x, z, complete, null, out var reachesEdge)) continue;
                if (reachesEdge)
                {
                    consultedNeighbors = true;
                    if (HasConnectedTerrain(x, z, complete, CheckNeighbor, out _)) continue;
                }
                for (var line = 0; line < ChunkSize; line++)
                {
                    var offset = (z * ChunkSize + line) * WorldMapTileKey.Size + x * ChunkSize;
                    pixels.AsSpan(offset, ChunkSize).Clear();
                }
            }
        }
        return consultedNeighbors;
    }

    private static bool HasConnectedTerrain(int x, int z, bool[] complete, Func<int, int, bool>? checkOutside,
        out bool reachesEdge)
    {
        Span<(int X, int Z)> visited = stackalloc (int, int)[MinimumConnectedChunks];
        visited[0] = (x, z);
        var count = 1;
        reachesEdge = false;
        for (var index = 0; index < count; index++)
        {
            var current = visited[index];
            foreach (var (dx, dz) in Adjacent)
            {
                var next = (X: current.X + dx, Z: current.Z + dz);
                if (visited[..count].Contains(next)) continue;
                if ((uint)next.X < ChunksPerTile && (uint)next.Z < ChunksPerTile)
                {
                    if (!complete[next.Z * ChunksPerTile + next.X]) continue;
                }
                else
                {
                    reachesEdge = true;
                    if (checkOutside?.Invoke(next.X, next.Z) != true) continue;
                }
                visited[count++] = next;
                if (count == MinimumConnectedChunks) return true;
            }
        }
        return false;
    }

    private static void ReadInlineChunk(Stream file, int length, int compression, MemoryStream payload,
        byte[] buffer, CancellationToken token)
    {
        var rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            file.ReadExactly(rented.AsSpan(0, length));
            using var chunk = new MemoryStream(rented, 0, length, writable: false);
            ReadNbt(chunk, compression, payload, buffer, token);
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }

    internal static void ReadNbt(Stream source, int compression, MemoryStream payload, byte[] buffer, CancellationToken token)
    {
        using var decoded = compression switch
        {
            1 => new GZipStream(source, CompressionMode.Decompress, leaveOpen: true),
            2 => (Stream)new ZLibStream(source, CompressionMode.Decompress, leaveOpen: true),
            3 => null,
            _ => throw new InvalidDataException("暂不支持这种区块压缩格式。")
        };
        var input = decoded ?? source;
        payload.SetLength(0);
        payload.Position = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var count = input.Read(buffer);
            if (count == 0) break;
            if (payload.Length + count > MaximumNbtSize) throw new InvalidDataException("区块数据过大。");
            payload.Write(buffer, 0, count);
        }
    }

    private static bool ReadSurface(List<WorldMapSection> sections, Span<int> colors, Span<short> heights)
    {
        var remaining = colors.Length;
        foreach (var section in sections)
        {
            if (!section.HasBlocks) continue;
            for (var column = 0; column < colors.Length; column++)
            {
                if (colors[column] != 0) continue;
                for (var y = ChunkSize - 1; y >= 0; y--)
                {
                    var color = section.ColorAt(y * ChunkSize * ChunkSize + column);
                    if (color == 0) continue;
                    colors[column] = color;
                    heights[column] = (short)(section.Y * ChunkSize + y);
                    remaining--;
                    break;
                }
            }
            if (remaining == 0) break;
        }
        return remaining < colors.Length;
    }

    private static void Shade(int[] pixels, short[] heights, CancellationToken token)
    {
        var size = WorldMapTileKey.Size;
        for (var z = 0; z < size; z++)
        {
            token.ThrowIfCancellationRequested();
            for (var x = 0; x < size; x++)
            {
                var index = z * size + x;
                var color = pixels[index];
                if (color == 0) continue;
                var height = heights[index];
                var west = x > 0 && pixels[index - 1] != 0 ? height - heights[index - 1] : 0;
                var north = z > 0 && pixels[index - size] != 0 ? height - heights[index - size] : 0;
                var light = 100 + 4 * Math.Clamp(west + north, -4, 4);
                var red = Math.Min(255, (color >> 16 & 255) * light / 100);
                var green = Math.Min(255, (color >> 8 & 255) * light / 100);
                var blue = Math.Min(255, (color & 255) * light / 100);
                pixels[index] = unchecked((int)0xff000000) | red << 16 | green << 8 | blue;
            }
        }
    }
}
