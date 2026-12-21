using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FocusMinecraftLauncher.Features.Home.Models;

internal sealed class LayoutFileException(string reason) : Exception(reason) { }

/// <summary>方案与分享包保留相同的布局坐标和网格密度。只有本机方案可以保留本地绑定。</summary>
internal sealed record HomeLayoutPlan(HomeTile[] Tiles, int Density, HomeLayoutPlan? Small = null,
    HomeLayoutPlan? Large = null, SkinDetails? Skin = null)
{
    public const int JsonLimit = 2 * 1024 * 1024;

    public byte[] Serialize()
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(
            new { schema = HomeTileLayout.Schema, density = Density, tiles = Tiles, Small, Large, Skin }, JsonSerializerOptions.Web);
        if (data.Length > JsonLimit) throw new LayoutFileException("布局超过 2 MB，请减少文字或图片列表的长度。");
        return data;
    }

    public static HomeLayoutPlan Read(byte[] data)
    {
        if (data.Length > JsonLimit) throw new InvalidDataException();
        ReadOnlySpan<byte> content = data;
        if (content.StartsWith(System.Text.Encoding.UTF8.Preamble)) content = content[3..];
        var json = JsonNode.Parse(content, documentOptions: new JsonDocumentOptions { MaxDepth = 16 });
        return ReadNode(json);
    }

    internal static HomeLayoutPlan? ReadVariant(JsonNode? node) => node == null ? null : ReadNode(node, false);

    internal static HomeLayoutPlan ReadNode(JsonNode? json, bool primary = true)
    {
        var doc = json as JsonObject;
        if (!primary && (doc?["small"] != null || doc?["large"] != null || doc?["skin"] != null))
            throw new InvalidDataException();
        if (doc?["schema"]?.GetValue<int>() > HomeTileLayout.Schema) throw new NotSupportedException();
        var density = (doc?["density"] ?? doc?["gridDensity"])?.GetValue<int>() ?? 1;
        var entries = json as JsonArray ?? doc?["tiles"] as JsonArray;
        if (entries == null || entries.Count > HomeTileLayout.Limit || density is not (1 or 2 or 4))
            throw new InvalidDataException();
        int count = entries.Count;
        foreach (var item in entries)
        {
            if (item is not JsonObject tile) throw new InvalidDataException();
            if (tile["children"] is not JsonArray children) continue;
            count += children.Count;
            if (children.Count > 24 || count > HomeTileLayout.Limit) throw new InvalidDataException();
        }
        var tiles = HomeTileLayout.Read(entries);
        if (tiles == null || entries.Count != tiles.Count || count != HomeTileLayout.Flatten(tiles).Count())
            throw new InvalidDataException();
        return new(tiles.ToArray(), density, ReadVariant(doc?["small"]), ReadVariant(doc?["large"]),
            doc?["skin"]?.Deserialize<SkinDetails>(JsonSerializerOptions.Web));
    }

    public static HomeLayoutPlan Preset(string name) => new(name switch
    {
        "极简" =>
        [
            new HomeTile(HomeTileKind.Clock, 2, 0, 2, 1).With("seconds", "false").With("bg", "无"),
            new(HomeTileKind.Account, 1, 3, 2, 1),
            new(HomeTileKind.Versions, 3, 3, 2, 1),
            new(HomeTileKind.Launch, 1, 4, 4, 1)
        ],
        "仪表盘" =>
        [
            new HomeTile(HomeTileKind.Cpu, 0, 0, 2, 2).With("chart", "面积图"),
            new HomeTile(HomeTileKind.Memory, 2, 0, 2, 2).With("chart", "环形进度"),
            new(HomeTileKind.Network, 4, 0, 2, 2),
            new HomeTile(HomeTileKind.Disk, 0, 2, 2, 2).With("chart", "进度条"),
            new(HomeTileKind.Gpu, 2, 2, 2, 2),
            new(HomeTileKind.Clock, 4, 2, 2, 1),
            new(HomeTileKind.Uptime, 4, 3, 2, 1),
            new(HomeTileKind.Versions, 0, 4, 2, 1),
            new(HomeTileKind.Settings, 2, 4, 1, 1),
            new(HomeTileKind.Launch, 3, 4, 3, 1)
        ],
        "娱乐" =>
        [
            new HomeTile(HomeTileKind.PlayerModel, 0, 0, 3, 4).With("bg", "无").With("spin", "12"),
            new HomeTile(HomeTileKind.Clock, 3, 0, 3, 1).With("seconds", "false"),
            new HomeTile(HomeTileKind.Quote, 3, 1, 3, 1)
                .With("quotes", "今天想去哪里探险？\n出发前记得带上火把。\n下一座山后面会是什么？"),
            new HomeTile(HomeTileKind.Spectrum, 3, 2, 3, 2).With("waveType", "波形"),
            new(HomeTileKind.Account, 0, 4, 2, 1),
            new HomeTile(HomeTileKind.Versions, 2, 4, 1, 1).With("gameView", "下拉"),
            new(HomeTileKind.Launch, 3, 4, 3, 1)
        ],
        "游戏中心" =>
        [
            new(HomeTileKind.Account, 0, 0, 3, 1),
            new(HomeTileKind.Multiplayer, 3, 0, 3, 1),
            new HomeTile(HomeTileKind.Versions, 0, 1, 3, 3).With("gameView", "列表"),
            new(HomeTileKind.Recent, 3, 1, 3, 3),
            new(HomeTileKind.Settings, 0, 4, 1, 1),
            new(HomeTileKind.Launch, 1, 4, 5, 1)
        ],
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    }, 1);
}

/// <summary>将保留本机设置的私人方案与可分享的皮肤包分开。</summary>
internal static class HomeLayoutFiles
{
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "FMLauncher");
    private static readonly string Profiles = Path.Combine(Root, "Home", "Profiles");
    internal static readonly string Skin = Path.Combine(Root, "skin");

    internal static bool IsValidName(string name)
    {
        if (name.Length is 0 or > 60 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.EndsWith('.') || name != name.Trim()) return false;
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
            !(stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "0123456789¹²³".Contains(stem[3]));
    }

    internal static string PathFor(string name, string extension) => IsValidName(name)
        ? Path.Combine(extension == ".layout.json" ? Profiles : Skin, name + extension)
        : throw new LayoutFileException("请输入有效的文件名。");

    internal static string[] ListProfiles()
    {
        if (!Directory.Exists(Profiles)) return [];
        return Directory.EnumerateFiles(Profiles, "*.layout.json")
            .Select(path => Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(path)))
            .Where(IsValidName).Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    internal static HomeLayoutPlan Load(string name)
    {
        using var stream = File.OpenRead(PathFor(name, ".layout.json"));
        return HomeLayoutPlan.Read(ReadBytes(stream, stream.Length, HomeLayoutPlan.JsonLimit));
    }

    internal static void Save(string name, HomeLayoutPlan plan, bool replace)
    {
        var path = PathFor(name, ".layout.json");
        if (!replace && File.Exists(path)) throw new LayoutFileException("方案已存在，请更换名称或选择“用当前布局覆盖”。");
        var data = plan.Serialize();
        Write(path, replace, output => output.Write(data));
    }

    internal static void Delete(string name) => File.Delete(PathFor(name, ".layout.json"));

    // 对 ZIP 实际解压长度再做一次检查，不能只信中央目录。
    internal static byte[] ReadBytes(Stream input, long length, int limit)
    {
        if (length <= 0 || length > limit) throw new InvalidDataException();
        var data = new byte[(int)length];
        input.ReadExactly(data);
        if (input.ReadByte() != -1) throw new InvalidDataException();
        return data;
    }

    internal static void Write(string path, bool replace, Action<FileStream> write)
    {
        var folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(output);
                output.Flush(true);
            }
            File.Move(temp, path, replace);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
