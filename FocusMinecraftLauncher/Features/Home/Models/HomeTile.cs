using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Windows;

namespace FocusMinecraftLauncher.Features.Home.Models;

// 已发布的名称是磁贴类型 ID，旧版的前八个数值也保持原序。
[JsonConverter(typeof(JsonStringEnumConverter<HomeTileKind>))]
public enum HomeTileKind
{
    Launch, Account, Versions, Settings, GameNews, LauncherNews, Text, Picture,
    PlayerModel, Recent, Instance, Server, Multiplayer,
    Cpu, Gpu, Memory, Network, Disk, Clock, Calendar, Weather, Countdown, Uptime,
    Gif, Video, Carousel, Quote, Wallpaper, Music, Spectrum, Pet, Divider, Spacer, Container, Unknown
}

public enum TileInk { Theme, White, Dark, Accent }

public sealed record HomeTile(HomeTileKind Kind, int Column, int Row, int Width, int Height,
    string Value = "", int FontSize = 16, bool FitImage = false,
    int? Transparency = null, int? Radius = null, bool? Compact = null,
    TextAlignment Alignment = TextAlignment.Center, VerticalAlignment Vertical = VerticalAlignment.Center,
    bool Bold = false, TileInk Ink = TileInk.Theme)
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string? UnknownType { get; init; }
    public Dictionary<string, string> Options { get; init; } = [];
    public HomeTile[] Children { get; init; } = [];
    [JsonIgnore] public bool IsAction => Kind is HomeTileKind.Launch or HomeTileKind.Versions or HomeTileKind.Settings or HomeTileKind.Account;
    [JsonIgnore] public bool IsCompact => Get("density") switch
    {
        "紧凑" => true, "标准" or "详细" or "自定义" => false,
        _ => IsAction && (Compact ?? (Height == 1 && !Flag("showTitle") && !Flag("showSubtitle")))
    };
    [JsonIgnore] public int BackgroundTransparency => Transparency ?? Kind switch
    {
        HomeTileKind.Text or HomeTileKind.Picture or HomeTileKind.Gif or HomeTileKind.Pet or HomeTileKind.Spacer or HomeTileKind.Divider => 100,
        HomeTileKind.Account or HomeTileKind.Versions or HomeTileKind.Settings => 30,
        _ => 0
    };
    [JsonIgnore] public double BackgroundAlpha => 1 - BackgroundTransparency / 100d;
    [JsonIgnore] public string Title => Kind switch
    {
        HomeTileKind.Launch => "启动游戏", HomeTileKind.Account => "玩家信息", HomeTileKind.Versions => "版本选择",
        HomeTileKind.Settings => "版本设置", HomeTileKind.GameNews => "游戏更新记录", HomeTileKind.LauncherNews => "启动器更新记录",
        HomeTileKind.Text => "自定义文本", HomeTileKind.Picture => "自定义图片", HomeTileKind.Gif => "GIF 动图",
        HomeTileKind.PlayerModel => "3D 玩家模型", HomeTileKind.Recent => "最近游玩", HomeTileKind.Instance => "游戏实例",
        HomeTileKind.Server => "服务器状态", HomeTileKind.Multiplayer => "好友联机",
        HomeTileKind.Cpu => "CPU 监控", HomeTileKind.Gpu => "GPU 监控", HomeTileKind.Memory => "内存监控",
        HomeTileKind.Network => "网络监控", HomeTileKind.Disk => "磁盘监控", HomeTileKind.Clock => "时钟",
        HomeTileKind.Calendar => "日历", HomeTileKind.Weather => "天气", HomeTileKind.Countdown => "倒计时",
        HomeTileKind.Uptime => "系统运行时间", HomeTileKind.Video => "视频", HomeTileKind.Carousel => "图片轮播",
        HomeTileKind.Quote => "随机语录", HomeTileKind.Wallpaper => "每日壁纸", HomeTileKind.Music => "音乐播放器",
        HomeTileKind.Spectrum => "音频频谱", HomeTileKind.Pet => "桌面宠物", HomeTileKind.Divider => "分隔线",
        HomeTileKind.Spacer => "空白占位", HomeTileKind.Container => "自定义容器", _ => "未知组件 " + UnknownType
    };
    public string Get(string key, string fallback = "") => key == "value" ? Value : Options.GetValueOrDefault(key) ?? fallback;
    public bool Flag(string key, bool fallback = false) => bool.TryParse(Get(key), out var b) ? b : fallback;
    public double Num(string key, double fallback = 0, double min = -100000, double max = 100000) =>
        double.TryParse(Get(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n)
            ? Math.Clamp(n, min, max) : Math.Clamp(fallback, min, max);
    public int Int(string key, int fallback = 0, int min = -100000, int max = 100000) => (int)Num(key, fallback, min, max);

    public HomeTile With(string key, string value) => key == "value" ? this with { Value = value }
        : this with { Options = new(Options) { [key] = value } };
    public HomeTile Duplicate() => this with { Id = Guid.NewGuid(), Options = new(Options), Children = Children.Select(t => t.Duplicate()).ToArray() };

    // 坐标始终以旧布局的 6 × 5 为基准。提高密度只增加可停靠位置，不重新排列旧布局。
    [JsonIgnore] public int GridScale => Get("grid") switch { "2" => 2, "4" => 4, _ => 1 };
    [JsonIgnore] public bool Free => Flag("free");
    // 辅助线、等间距排列或 Alt 可产生非整格坐标，只保留精度，不改变下次拖动的吸附开关。
    [JsonIgnore] public bool Precise => Free || Flag("precise");
    [JsonIgnore] public bool Fractional => Precise || GridScale > 1;
    [JsonIgnore] public double Step => Precise ? .25 : 1d / GridScale;
    private double LimitSize(string key, double fallback, double lower, double upper)
    {
        double n = Num(key,fallback,lower,upper);
        return Precise ? Math.Round(n,5) : Math.Round(n * GridScale) / GridScale;
    }
    [JsonIgnore] public double MinWidth => LimitSize("minW", Step, Step, HomeTileLayout.Columns);
    [JsonIgnore] public double MinHeight => LimitSize("minH", Step, Step, HomeTileLayout.Rows);
    [JsonIgnore] public double MaxWidth => LimitSize("maxW", HomeTileLayout.Columns, MinWidth, HomeTileLayout.Columns);
    [JsonIgnore] public double MaxHeight => LimitSize("maxH", HomeTileLayout.Rows, MinHeight, HomeTileLayout.Rows);
    [JsonIgnore] public double X => Fractional ? Num("x", Column, 0, HomeTileLayout.Columns - W) : Column;
    [JsonIgnore] public double Y => Fractional ? Num("y", Row, 0, HomeTileLayout.Rows - H) : Row;
    [JsonIgnore] public double W => Fractional ? Num("w", Width, MinWidth, MaxWidth) : Width;
    [JsonIgnore] public double H => Fractional ? Num("h", Height, MinHeight, MaxHeight) : Height;
    [JsonIgnore] public bool Collides => !Flag("overlap") && (Kind != HomeTileKind.Spacer || Flag("collision", true));

    public HomeTile OnGrid(int scale)
    {
        if (scale == GridScale) return this;
        var target = With("grid", scale.ToString(CultureInfo.InvariantCulture));
        if (new[] { X, Y, W, H }.Any(n => Math.Abs(n*scale - Math.Round(n*scale)) > .0001))
            target = target.With("precise","true");
        return target.Place(X,Y,W,H);
    }

    public HomeTile Place(double x, double y, double w, double h)
    {
        int grid = GridScale;
        bool exact = Precise;
        double Snap(double n) => exact ? n : Math.Round(n * grid) / grid;
        w = Math.Clamp(Snap(w), MinWidth, MaxWidth);
        h = Math.Clamp(Snap(h), MinHeight, MaxHeight);
        x = Math.Clamp(Snap(x), 0, HomeTileLayout.Columns - w);
        y = Math.Clamp(Snap(y), 0, HomeTileLayout.Rows - h);
        var next = this with { Column = (int)x, Row = (int)y, Width = Math.Max(1,(int)Math.Round(w)), Height = Math.Max(1,(int)Math.Round(h)) };
        if (!Fractional) return next;
        static string F(double value) => value.ToString("0.#####", CultureInfo.InvariantCulture);
        return next with { Options = new(Options) { ["x"] = F(x), ["y"] = F(y), ["w"] = F(w), ["h"] = F(h) } };
    }

    public HomeTile Adjust(double dx, double dy, bool resize)
    {
        if (Flag(resize ? "lockSize" : "lockPosition")) return this;
        if (!resize) return Place(X + dx, Y + dy, W, H);
        // 贴边的小数坐标相减可能比最小尺寸少一个浮点尾数。
        double maxW = Math.Max(MinWidth, Math.Min(MaxWidth, HomeTileLayout.Columns - X));
        double maxH = Math.Max(MinHeight, Math.Min(MaxHeight, HomeTileLayout.Rows - Y));
        double w = Math.Clamp(W + dx, MinWidth, maxW);
        double h = Math.Clamp(H + dy, MinHeight, maxH);
        if (Flag("aspect"))
        {
            var scale = Math.Abs(dx) >= Math.Abs(dy) ? w / W : h / H;
            double lower = Math.Max(MinWidth / W, MinHeight / H);
            scale = Math.Clamp(scale, lower, Math.Max(lower, Math.Min(maxW / W, maxH / H)));
            w = W * scale;
            h = H * scale;
        }
        return Place(X, Y, w, h);
    }

    public bool Intersects(HomeTile other) => Collides && other.Collides &&
        X < other.X + other.W - .0001 && other.X < X + W - .0001 &&
        Y < other.Y + other.H - .0001 && other.Y < Y + H - .0001;
}

public static class HomeTileLayout
{
    public const int Columns = 6, Rows = 5;

    public static List<HomeTile> Default(bool gameNews, bool launcherNews)
    {
        List<HomeTile> tiles =
        [
            new(HomeTileKind.Account, 0, 0, 3, 1),
            new(HomeTileKind.Launch, 0, 2, 3, 2),
            new(HomeTileKind.Versions, 0, 4, 2, 1),
            new(HomeTileKind.Settings, 2, 4, 1, 1)
        ];
        if (gameNews) tiles.Add(new(HomeTileKind.GameNews, 3, 0, 3, launcherNews ? 3 : 5));
        if (launcherNews) tiles.Add(new(HomeTileKind.LauncherNews, 3, gameNews ? 3 : 0, 3, gameNews ? 2 : 5));
        return tiles;
    }

    public static HomeTile? FindSpace(IReadOnlyList<HomeTile> tiles, HomeTile tile)
    {
        var used = tiles.Where(t => t.Collides).Select(t => (t.X,t.Y,t.W,t.H)).ToArray();
        bool collides = tile.Collides;
        bool Occupied(double x, double y, double w, double h)
        {
            if (!collides) return false;
            foreach (var t in used)
                if (x < t.X+t.W-.0001 && t.X < x+w-.0001 && y < t.Y+t.H-.0001 && t.Y < y+h-.0001) return true;
            return false;
        }
        if (tile.Precise)
        {
            // 复制自由磁贴优先保留小数尺寸与相对边界。
            double width = tile.W, height = tile.H;
            var columns = used.Select(t => t.X+t.W).Append(0d).Where(x => x+width<=Columns+.00001).Distinct().Order().ToArray();
            foreach (var y in used.Select(t => t.Y+t.H).Append(0d).Where(y => y+height<=Rows+.00001).Distinct().Order())
            foreach (var x in columns)
            {
                if (Occupied(x,y,width,height)) continue;
                var candidate = tile.Place(x,y,width,height);
                if (!tiles.Any(candidate.Intersects)) return candidate;
            }
        }
        // 密集布局先按默认尺寸寻找，受限时逐级缩小。先比对数值，命中后再创建配置副本。
        double step = tile.Step;
        for (double h = Math.Clamp(tile.H, tile.MinHeight, tile.MaxHeight); h >= tile.MinHeight - .0001; h -= step)
        for (double w = Math.Clamp(tile.W, tile.MinWidth, tile.MaxWidth); w >= tile.MinWidth - .0001; w -= step)
        for (double y = 0; y <= Rows - h + .0001; y += step)
        for (double x = 0; x <= Columns - w + .0001; x += step)
        {
            if (Occupied(x,y,w,h)) continue;
            var candidate = tile.Place(x,y,w,h);
            if (!tiles.Any(candidate.Intersects)) return candidate;
        }
        return null;
    }

    public const int Schema = 4;
    public const int Limit = 96;
    public static IEnumerable<HomeTile> Flatten(IEnumerable<HomeTile> tiles) =>
        tiles.SelectMany(t => t.Children.Prepend(t));

    // v1 是直接序列化的数组。按项迁移，避免单个未来类型让整页回到默认值。
    public static IReadOnlyList<HomeTile>? Read(JsonNode? node)
    {
        if (node is not JsonArray entries) return null;
        var ids = new HashSet<Guid>();
        HomeTile? Parse(JsonObject entry, bool child)
        {
            if (ids.Count >= Limit) return null;
            var data = (JsonObject)entry.DeepClone();
            // 仅接收契约内的逐项字段，子节点由有深度及总量上限的分支单独读取。
            foreach (var key in data.Select(k => k.Key).Where(k => k.Equals("children",StringComparison.OrdinalIgnoreCase) && k != "children").ToArray())
                data.Remove(key);
            var children = data["children"] as JsonArray;
            data.Remove("children");
            var raw = data["kind"]?.ToString() ?? "";
            if (!Enum.TryParse<HomeTileKind>(raw, true, out var kind) || !Enum.IsDefined(kind))
            {
                data["kind"] = nameof(HomeTileKind.Unknown);
                data["unknownType"] = raw;
            }
            if (!Guid.TryParse(data["id"]?.ToString(), out _)) data.Remove("id");
            foreach (var key in data.Select(k => k.Key).Where(k => k.Equals("options",StringComparison.OrdinalIgnoreCase) && k != "options").ToArray())
                data.Remove(key);
            bool legacy = data["options"] == null;
            if (data["options"] is JsonObject options)
            {
                foreach (var key in options.Select(k => k.Key).ToArray())
                    if (options[key] is not JsonValue v || !v.TryGetValue<string>(out var value) || value.Length > 65536)
                        options.Remove(key);
            }
            else data.Remove("options");
            HomeTile tile;
            try { tile = data.Deserialize<HomeTile>(JsonSerializerOptions.Web) ?? throw new JsonException(); }
            catch (JsonException) { tile = new(HomeTileKind.Unknown, 0, 0, 1, 1) { UnknownType = raw }; }
            if (tile.Id == Guid.Empty || ids.Contains(tile.Id)) tile = tile with { Id = Guid.NewGuid() };
            ids.Add(tile.Id);
            if (child && tile.Kind == HomeTileKind.Container) tile = tile with { Kind = HomeTileKind.Unknown, UnknownType = "Container" };
            tile = tile with
            {
                Value = tile.Value ?? "",
                FontSize = Math.Clamp(tile.FontSize, 12, 96),
                Transparency = tile.Transparency is >= 0 and <= 100 ? tile.Transparency : null,
                Radius = tile.Radius is >= 0 and <= 128 ? tile.Radius : null,
                Alignment = tile.Alignment is TextAlignment.Left or TextAlignment.Right ? tile.Alignment : TextAlignment.Center,
                Vertical = tile.Vertical is VerticalAlignment.Top or VerticalAlignment.Bottom ? tile.Vertical : VerticalAlignment.Center,
                Ink = Enum.IsDefined(tile.Ink) ? tile.Ink : TileInk.Theme,
                Children = tile.Kind == HomeTileKind.Container && children != null
                    ? children.OfType<JsonObject>().Take(24).Select(c => Parse(c, true)).OfType<HomeTile>().ToArray() : []
            };
            if (legacy)
            {
                if (tile.Transparency != null) tile.Options["bgAlpha"] = (100-tile.BackgroundTransparency).ToString();
                if (tile.Compact != null) tile.Options["density"] = tile.Compact.Value ? "紧凑" : "标准";
                if (tile.Radius is { } radius)
                {
                    tile.Options["corner"] = "统一";
                    tile.Options["round"] = radius.ToString();
                }
                if (tile.Kind == HomeTileKind.Picture && tile.FitImage) tile.Options["mediaFill"] = "完整";
                if (tile.Kind == HomeTileKind.Text)
                {
                    tile.Options["bodySize"] = tile.FontSize.ToString();
                    tile.Options["bodyWeight"] = tile.Bold ? "粗体" : "常规";
                    tile.Options["bodyOverflow"] = "滚动";
                    tile.Options["alignX"] = tile.Alignment switch { TextAlignment.Left => "靠左", TextAlignment.Right => "靠右", _ => "居中" };
                    tile.Options["alignY"] = tile.Vertical switch { VerticalAlignment.Top => "顶部", VerticalAlignment.Bottom => "底部", _ => "居中" };
                    if (tile.Ink == TileInk.White) tile.Options["bodyColor"] = "#FFFFFFFF";
                    if (tile.Ink == TileInk.Dark) tile.Options["bodyColor"] = "#FF1C2024";
                }
            }
            return tile.Place(tile.X, tile.Y, tile.W, tile.H);
        }
        var tiles = new List<HomeTile>();
        foreach (var entry in entries.OfType<JsonObject>().Take(Limit))
        {
            if (Parse(entry, false) is not { } tile) continue;
            if (tiles.Any(tile.Intersects)) tile = FindSpace(tiles, tile);
            if (tile != null) tiles.Add(tile);
        }
        return tiles.Count == 0 && entries.Count != 0 ? null : tiles;
    }
}
