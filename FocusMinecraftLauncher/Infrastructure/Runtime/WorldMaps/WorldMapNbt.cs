using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Text;

namespace FocusMinecraftLauncher.Infrastructure.Runtime.WorldMaps;

internal enum NbtTag : byte
{
    End, Byte, Short, Int, Long, Float, Double, ByteArray, String, List, Compound, IntArray, LongArray
}

/// <summary>读取 Java 存档中地图需要的 NBT 字段，跳过实体、光照等无关数据。</summary>
internal static class WorldMapNbt
{
    internal static (bool Complete, List<WorldMapSection> Sections) ReadTerrain(ReadOnlySpan<byte> data)
    {
        var reader = new Reader(data);
        reader.StartRoot();
        var (complete, sections) = ReadChunkFields(ref reader, allowLegacyWrapper: true, loadSections: true);
        return (complete, sections ?? []);
    }

    internal static bool IsCompleteChunk(ReadOnlySpan<byte> data)
    {
        var reader = new Reader(data);
        reader.StartRoot();
        return ReadChunkFields(ref reader, allowLegacyWrapper: true, loadSections: false).Complete;
    }

    private static (bool Complete, List<WorldMapSection>? Sections) ReadChunkFields(
        ref Reader reader, bool allowLegacyWrapper, bool loadSections)
    {
        bool? complete = null;
        bool? legacyPopulation = null;
        List<WorldMapSection>? sections = null;
        while (reader.ReadTag(out var name) is var tag && tag != NbtTag.End)
        {
            if (allowLegacyWrapper && name == "Level" && tag == NbtTag.Compound)
                return ReadChunkFields(ref reader, allowLegacyWrapper: false, loadSections);
            if ((name is "Status" or "status") && tag == NbtTag.String)
            {
                var status = reader.ReadString();
                if (status.StartsWith("minecraft:", StringComparison.Ordinal)) status = status[10..];
                complete = status is "full" or "fullchunk" or "postprocessed" or "mobs_spawned";
                if (complete == false || !loadSections || sections is not null)
                    return (complete.Value, sections);
            }
            else if (name == "TerrainPopulated" && tag == NbtTag.Byte)
                legacyPopulation = reader.ReadByte() != 0;
            else if (loadSections && (name is "sections" or "Sections") && tag == NbtTag.List)
            {
                sections = ReadSections(ref reader);
                if (complete == true) return (true, sections);
            }
            else reader.Skip(tag);
        }
        return (complete ?? legacyPopulation ?? true, sections);
    }

    private static List<WorldMapSection> ReadSections(ref Reader reader)
    {
        var (tag, count) = reader.ReadList(256);
        if (count > 0 && tag != NbtTag.Compound) throw new InvalidDataException("区块分段格式无效。");
        var sections = new List<WorldMapSection>(count);
        for (var index = 0; index < count; index++)
            if (ReadSection(ref reader) is { } section) sections.Add(section);
        sections.Sort((left, right) => right.Y.CompareTo(left.Y));
        return sections;
    }

    private static WorldMapSection? ReadSection(ref Reader reader)
    {
        int? height = null;
        int[]? palette = null;
        ulong[]? states = null;
        byte[]? blocks = null;
        byte[]? additionalIds = null;
        while (reader.ReadTag(out var name) is var tag && tag != NbtTag.End)
        {
            switch (name, tag)
            {
                case ("Y", NbtTag.Byte):
                    height = unchecked((sbyte)reader.ReadByte());
                    break;
                case ("Y", NbtTag.Int):
                    height = reader.ReadInt();
                    break;
                case ("block_states", NbtTag.Compound):
                    while (reader.ReadTag(out var member) is var memberTag && memberTag != NbtTag.End)
                    {
                        if (member == "palette" && memberTag == NbtTag.List) palette = ReadPalette(ref reader);
                        else if (member == "data" && memberTag == NbtTag.LongArray) states = reader.ReadLongArray(4096);
                        else reader.Skip(memberTag);
                    }
                    break;
                case ("Palette", NbtTag.List):
                    palette = ReadPalette(ref reader);
                    break;
                case ("BlockStates", NbtTag.LongArray):
                    states = reader.ReadLongArray(4096);
                    break;
                case ("Blocks", NbtTag.ByteArray):
                    blocks = reader.ReadByteArray(4096);
                    break;
                case ("Add", NbtTag.ByteArray):
                    additionalIds = reader.ReadByteArray(2048);
                    break;
                default:
                    reader.Skip(tag);
                    break;
            }
        }

        if (height is not (>= -128 and <= 127)) return null;
        if (palette is { Length: > 0 }) return WorldMapSection.FromPalette(height.Value, palette, states);
        if (blocks is { Length: 4096 } && (additionalIds is null || additionalIds.Length == 2048))
            return WorldMapSection.FromLegacy(height.Value, blocks, additionalIds);
        if (states is { Length: > 0 } || blocks is { Length: > 0 })
            throw new InvalidDataException("区块的方块调色板无法读取。");
        return null;
    }

    private static int[] ReadPalette(ref Reader reader)
    {
        var (tag, count) = reader.ReadList(4096);
        if (count > 0 && tag is not (NbtTag.Compound or NbtTag.String))
            throw new InvalidDataException("方块调色板格式无效。");
        var colors = new int[count];
        for (var index = 0; index < count; index++)
        {
            string? id = null;
            if (tag == NbtTag.String) id = reader.ReadString();
            else
            {
                while (reader.ReadTag(out var name) is var member && member != NbtTag.End)
                {
                    // 26.3 兼容带 id 的状态和异构列表包装后的方块 ID 字符串。
                    if (member == NbtTag.String && name is "id" or "Name" or "") id = reader.ReadString();
                    else reader.Skip(member);
                }
            }
            colors[index] = WorldMapPalette.ForBlock(id);
        }
        return colors;
    }

    internal static (Guid? SinglePlayer, WorldMapPlayerLocation? Location) ReadLevelPlayer(ReadOnlySpan<byte> data)
    {
        var reader = new Reader(data);
        reader.StartRoot();
        while (reader.ReadTag(out var name) is var tag && tag != NbtTag.End)
        {
            if (name == "Data" && tag == NbtTag.Compound) return ReadLevelPlayerData(ref reader);
            reader.Skip(tag);
        }
        return default;
    }

    private static (Guid? SinglePlayer, WorldMapPlayerLocation? Location) ReadLevelPlayerData(ref Reader reader)
    {
        Guid? singlePlayer = null;
        WorldMapPlayerLocation? location = null;
        Span<byte> uuid = stackalloc byte[16];
        while (reader.ReadTag(out var name) is var tag && tag != NbtTag.End)
        {
            if (name == "Player" && tag == NbtTag.Compound) location = ReadPlayerFields(ref reader);
            else if (name == "singleplayer_uuid" && tag == NbtTag.IntArray)
            {
                var parts = reader.ReadIntArray(4);
                if (parts.Length == 4)
                {
                    for (var i = 0; i < parts.Length; i++)
                        BinaryPrimitives.WriteInt32BigEndian(uuid[(i * 4)..], parts[i]);
                    singlePlayer = new Guid(uuid, bigEndian: true);
                }
            }
            else reader.Skip(tag);
        }
        return (singlePlayer, location);
    }

    internal static WorldMapPlayerLocation? ReadPlayer(ReadOnlySpan<byte> data)
    {
        var reader = new Reader(data);
        reader.StartRoot();
        return ReadPlayerFields(ref reader);
    }

    private static WorldMapPlayerLocation? ReadPlayerFields(ref Reader reader)
    {
        WorldMapPoint? position = null;
        var height = 0;
        string? dimension = null;
        while (reader.ReadTag(out var name) is var tag && tag != NbtTag.End)
        {
            if (name == "Dimension" && tag == NbtTag.String) dimension = reader.ReadString();
            else if (name == "Dimension" && tag == NbtTag.Int)
                dimension = reader.ReadInt() switch
                {
                    0 => "minecraft:overworld",
                    -1 => "minecraft:the_nether",
                    1 => "minecraft:the_end",
                    var id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)
                };
            else if (name == "Pos" && tag == NbtTag.List)
            {
                var (element, count) = reader.ReadList(3);
                if (element != NbtTag.Double || count != 3)
                    throw new InvalidDataException("玩家位置格式无效。");
                var x = Math.Floor(reader.ReadDouble());
                var y = Math.Floor(reader.ReadDouble());
                var z = Math.Floor(reader.ReadDouble());
                if (double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z)
                    && Math.Abs(x) <= WorldMapRegion.CoordinateLimit && Math.Abs(z) <= WorldMapRegion.CoordinateLimit
                    && y >= int.MinValue && y <= int.MaxValue)
                {
                    position = new((int)x, (int)z);
                    height = (int)y;
                }
            }
            else reader.Skip(tag);
        }
        return position is { } point && !string.IsNullOrWhiteSpace(dimension)
            ? new(point, height, dimension) : null;
    }

    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _offset;

        private ReadOnlySpan<byte> Take(int length)
        {
            if (length < 0 || length > _data.Length - _offset)
                throw new InvalidDataException("NBT 数据长度无效。");
            var value = _data.Slice(_offset, length);
            _offset += length;
            return value;
        }

        public byte ReadByte() => Take(1)[0];
        public int ReadInt() => BinaryPrimitives.ReadInt32BigEndian(Take(4));
        public double ReadDouble() => BinaryPrimitives.ReadDoubleBigEndian(Take(8));
        public string ReadString() => Encoding.UTF8.GetString(Take(ReadStringLength()));
        private ushort ReadStringLength() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));

        public void StartRoot()
        {
            if ((NbtTag)ReadByte() != NbtTag.Compound) throw new InvalidDataException("NBT 根数据无效。");
            Take(ReadStringLength());
        }

        public NbtTag ReadTag(out string name)
        {
            var tag = (NbtTag)ReadByte();
            name = tag == NbtTag.End ? "" : ReadString();
            return tag;
        }

        public (NbtTag Tag, int Count) ReadList(int maximum)
        {
            var tag = (NbtTag)ReadByte();
            var count = ReadCount(maximum);
            if (tag > NbtTag.LongArray || (tag == NbtTag.End && count != 0))
                throw new InvalidDataException("NBT 列表类型无效。");
            return (tag, count);
        }

        public byte[] ReadByteArray(int maximum) => Take(ReadCount(maximum)).ToArray();

        public int[] ReadIntArray(int maximum)
        {
            var array = new int[ReadCount(maximum)];
            for (var i = 0; i < array.Length; i++) array[i] = ReadInt();
            return array;
        }

        public ulong[] ReadLongArray(int maximum)
        {
            var array = new ulong[ReadCount(maximum)];
            for (var i = 0; i < array.Length; i++) array[i] = BinaryPrimitives.ReadUInt64BigEndian(Take(8));
            return array;
        }

        private int ReadCount(int maximum)
        {
            var count = ReadInt();
            if (count < 0 || count > maximum || count > _data.Length - _offset)
                throw new InvalidDataException("NBT 集合长度无效。");
            return count;
        }

        public void Skip(NbtTag tag, int depth = 0)
        {
            if (depth >= 64) throw new InvalidDataException("NBT 层级过深。");
            var width = ScalarWidth(tag);
            if (width != 0) { Take(width); return; }

            switch (tag)
            {
                case NbtTag.String: Take(ReadStringLength()); break;
                case NbtTag.ByteArray: SkipArray(1); break;
                case NbtTag.IntArray: SkipArray(4); break;
                case NbtTag.LongArray: SkipArray(8); break;
                case NbtTag.List:
                    var (item, count) = ReadList(_data.Length);
                    var itemWidth = ScalarWidth(item);
                    if (itemWidth != 0)
                    {
                        if (count > (_data.Length - _offset) / itemWidth)
                            throw new InvalidDataException("NBT 列表长度无效。");
                        Take(count * itemWidth);
                    }
                    else for (var i = 0; i < count; i++) Skip(item, depth + 1);
                    break;
                case NbtTag.Compound:
                    while ((tag = (NbtTag)ReadByte()) != NbtTag.End)
                    {
                        Take(ReadStringLength());
                        Skip(tag, depth + 1);
                    }
                    break;
                default: throw new InvalidDataException("NBT 字段类型无效。");
            }
        }

        private void SkipArray(int width)
        {
            var count = ReadCount((_data.Length - _offset) / width);
            Take(count * width);
        }

        private static int ScalarWidth(NbtTag tag) => tag switch
        {
            NbtTag.Byte => 1,
            NbtTag.Short => 2,
            NbtTag.Int or NbtTag.Float => 4,
            NbtTag.Long or NbtTag.Double => 8,
            _ => 0
        };
    }
}

internal sealed class WorldMapSection
{
    private readonly int[]? _palette;
    private readonly ulong[]? _states;
    private readonly byte[]? _blocks;
    private readonly byte[]? _additionalIds;
    private readonly int _bits;
    private readonly int _entriesPerLong;
    private readonly bool _padded;
    public int Y { get; }
    public bool HasBlocks { get; }

    private WorldMapSection(int y, int[]? palette, ulong[]? states, byte[]? blocks, byte[]? additionalIds)
    {
        Y = y;
        _palette = palette;
        _states = states;
        _blocks = blocks;
        _additionalIds = additionalIds;
        HasBlocks = blocks is not null || palette?.Any(color => color != 0) == true;
        if (palette is not { Length: > 1 }) return;
        _bits = Math.Max(4, BitOperations.Log2((uint)palette.Length - 1) + 1);
        _entriesPerLong = 64 / _bits;
        _padded = states?.Length == (4096 + _entriesPerLong - 1) / _entriesPerLong;
        if (!_padded && states?.Length != (4096 * _bits + 63) / 64)
            throw new InvalidDataException("方块状态数组长度无效。");
    }

    internal static WorldMapSection FromPalette(int y, int[] palette, ulong[]? states) =>
        new(y, palette, states, null, null);
    internal static WorldMapSection FromLegacy(int y, byte[] blocks, byte[]? additionalIds) =>
        new(y, null, null, blocks, additionalIds);

    public int ColorAt(int index)
    {
        if (_blocks is not null)
        {
            var id = (int)_blocks[index];
            if (_additionalIds is not null)
                id |= ((_additionalIds[index / 2] >> ((index & 1) * 4)) & 15) << 8;
            return WorldMapPalette.ForLegacyId(id);
        }
        if (_palette!.Length == 1) return _palette[0];

        ulong value;
        if (_padded)
            value = _states![index / _entriesPerLong] >> (index % _entriesPerLong * _bits);
        else
        {
            var bitOffset = index * _bits;
            var word = bitOffset / 64;
            var shift = bitOffset % 64;
            value = _states![word] >> shift;
            if (shift + _bits > 64) value |= _states[word + 1] << (64 - shift);
        }
        var paletteIndex = (int)(value & ((1UL << _bits) - 1));
        return paletteIndex < _palette.Length ? _palette[paletteIndex] : 0;
    }
}
