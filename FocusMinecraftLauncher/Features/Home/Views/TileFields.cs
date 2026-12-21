using FocusMinecraftLauncher.Features.Home.Models;
using static FocusMinecraftLauncher.Features.Home.Views.FieldKind;

namespace FocusMinecraftLauncher.Features.Home.Views;

internal static partial class TileRegistry
{
    internal static readonly string[] Looks = ["透明", "磨砂玻璃", "极简", "悬浮卡片", "纯色"];

    // 只改变底板外观。保留字体、尺寸、内容、绑定和交互，用户可以继续逐项调整。
    internal static HomeTile ApplyLook(HomeTile tile, string look)
    {
        if (!Looks.Contains(look)) return tile;
        var options = new Dictionary<string, string>(tile.Options)
        {
            ["bg"] = look switch { "透明" => "无", "纯色" => "主题纯色", _ => "跟随主题" },
            ["bgAlpha"] = look switch { "磨砂玻璃" => "58", "极简" => "75", _ => "100" },
            ["blur"] = look == "磨砂玻璃" ? "14" : "0",
            ["corner"] = "统一",
            ["round"] = look switch { "透明" => "0", "极简" => "8", _ => "14" },
            ["border"] = look == "磨砂玻璃" ? "自动" : "无",
            ["shadow"] = look == "悬浮卡片" ? "阴影" : "无"
        };
        if (look == "悬浮卡片")
        {
            options["shadowBlur"] = "14";
            options["shadowDepth"] = "3";
            options["shadowDirection"] = "270";
            options["shadowColor"] = "#35000000";
        }
        return tile with { Options = options };
    }

    internal static int DefaultPadding(HomeTileKind kind) => kind switch
    {
        HomeTileKind.Cpu or HomeTileKind.Gpu or HomeTileKind.Memory or HomeTileKind.Disk or HomeTileKind.Network => 12,
        HomeTileKind.Text => 8,
        _ => 0
    };

    // 只决定编辑器中的顺序和层级，不改变字段原分组、存储键或外观复制范围。
    internal static string[] CommonKeys(HomeTileKind kind)
    {
        string[] keys = kind switch
        {
            HomeTileKind.Launch => ["gameId", "launchLabel", "showGameName", "gameIcons"],
            HomeTileKind.Account => ["avatar", "playerName", "accountKind", "accountSwitch"],
            HomeTileKind.Versions => ["gameView", "gameSort", "gameFilter", "favorites"],
            HomeTileKind.PlayerModel => ["skinMode", "skin", "model", "cape", "pose", "modelZoom"],
            HomeTileKind.Recent => ["recentCount", "gameSort", "showLastStart", "showPlayTime"],
            HomeTileKind.Instance => ["gameId", "gameName", "gameCover", "showVersion"],
            HomeTileKind.Server => ["server", "port", "online", "ping"],
            HomeTileKind.Multiplayer => ["roomCount", "showButtons"],
            HomeTileKind.Cpu or HomeTileKind.Gpu or HomeTileKind.Memory or HomeTileKind.Disk or HomeTileKind.Network =>
                ["gpu", "adapter", "drive", "metric", "chart", "chartColor", "monitorDetails"],
            HomeTileKind.Clock => ["clockFace", "clockCycle", "seconds", "valueSize"],
            HomeTileKind.Calendar => ["calendarMode", "weekStart", "weekday", "todayHighlight"],
            HomeTileKind.Weather => ["city", "temperatureUnit", "forecast", "weatherIcon"],
            HomeTileKind.Countdown => ["eventName", "target", "timeUnit", "repeat"],
            HomeTileKind.Uptime => ["uptimeFormat", "timeUnit", "accuracy"],
            HomeTileKind.Text => ["value", "bodyFont", "bodySize", "bodyColor", "alignX"],
            HomeTileKind.Picture => ["value", "mediaFill", "mediaZoom"],
            HomeTileKind.Gif => ["value", "mediaFill", "gifSpeed", "gifLoop"],
            HomeTileKind.Video => ["videoPath", "mediaFill", "mediaAuto", "mediaMute", "mediaVolume"],
            HomeTileKind.Carousel => ["slides", "slideMode", "slideSeconds", "mediaFill"],
            HomeTileKind.Quote => ["quotes", "quoteAuthor", "quoteMinutes"],
            HomeTileKind.Wallpaper => ["wallUrl", "wallCycle", "mediaFill"],
            HomeTileKind.Music => ["musicFiles", "mediaLoop", "mediaAuto", "mediaMute", "mediaVolume"],
            HomeTileKind.Spectrum => ["waveType", "waveColor", "waveGain"],
            HomeTileKind.Pet => ["value", "petAction", "petScale", "petRange", "petInteraction"],
            HomeTileKind.Divider => ["lineOrientation", "lineColor", "lineSize", "lineLength", "dashed"],
            HomeTileKind.Spacer => ["w", "h", "collision", "opacity"],
            HomeTileKind.Container => ["flow", "columns", "gap"],
            HomeTileKind.Unknown => [],
            _ => ["visible", "density", "showTitle", "title"]
        };

        // 选了图片、纯色或渐变后，紧跟背景类型显示对应的必填项。
        return kind is HomeTileKind.Spacer or HomeTileKind.Divider or HomeTileKind.Unknown
            ? keys : [..keys, "bg", "bgColor", "bgPath", "stops"];
    }

    internal static string AdvancedGroup(TileField field) => field.Group switch
    {
        "常规" => "显示选项",
        "高级" => field.Key is "minW" or "minH" or "maxW" or "maxH" ? "布局" : "显示条件",
        "内容" => "内容细节",
        _ => field.Group
    };

    internal static bool HasButtons(HomeTileKind kind) => kind is HomeTileKind.Launch or HomeTileKind.Account or HomeTileKind.Instance or HomeTileKind.Recent
        or HomeTileKind.Multiplayer or HomeTileKind.Versions or HomeTileKind.Music or HomeTileKind.Video or HomeTileKind.Server;
    internal static bool HasValue(HomeTileKind kind) => kind is HomeTileKind.Cpu or HomeTileKind.Gpu or HomeTileKind.Memory or HomeTileKind.Network
        or HomeTileKind.Disk or HomeTileKind.Clock or HomeTileKind.Uptime or HomeTileKind.Countdown or HomeTileKind.Calendar or HomeTileKind.Weather or HomeTileKind.Server
        or HomeTileKind.Launch or HomeTileKind.Account or HomeTileKind.Instance or HomeTileKind.Versions or HomeTileKind.Multiplayer
        or HomeTileKind.Recent or HomeTileKind.Music or HomeTileKind.Video or HomeTileKind.Quote;
    internal static bool IsStyle(TileField f) => f.Group is "外观" or "动画" ||
        f.Key is "density" or "stack" or "gapInner" or "order" or "padding" or "alignX" or "alignY";

    internal static IEnumerable<TileField> Fields(HomeTile tile, bool child = false)
    {
        bool isBlank = tile.Kind == HomeTileKind.Spacer;
        bool text = tile.Kind == HomeTileKind.Text;
        bool hasButton = HasButtons(tile.Kind), hasValue = HasValue(tile.Kind);
        yield return new("visible", "显示组件", "true", Toggle, Group:"常规");
        yield return new("whenGame", "游戏状态", "不限", Choice, "不限|游戏运行时|游戏未运行时", Group:"高级");
        yield return new("whenLogin", "账号状态", "不限", Choice, "不限|已登录|未登录|离线账号", Group:"高级");
        yield return new("whenClock", "按时段显示", "false", Toggle, Group:"高级");
        yield return new("fromHour", "开始时间（时）", "8", Slider, Max:23, Group:"高级", When:t => t.Flag("whenClock"));
        yield return new("untilHour", "结束时间（时）", "18", Slider, Max:24, Group:"高级", When:t => t.Flag("whenClock"));
        if (!isBlank)
        {
            yield return new("density", "显示模式", "自动", Choice, "自动|紧凑|标准|详细|自定义", Group:"常规");
            yield return new("showTitle", "显示标题", "false", Toggle, Group:"常规");
            yield return new("title", "自定义标题", "", Group:"常规", When:t => t.Flag("showTitle"));
            yield return new("showSubtitle", "显示副标题", "false", Toggle, Group:"常规");
            yield return new("subtitle", "副标题", "", Group:"常规", When:t => t.Flag("showSubtitle"));
            yield return new("showIcon", "显示图标", "false", Toggle, Group:"常规");
            yield return new("showContent", "显示内容", "true", Toggle, Group:"常规");
            if (hasButton) yield return new("showButtons", "显示按钮", "true", Toggle, Group:"常规");
            if (hasValue) yield return new("showValue", "显示数值", "true", Toggle, Group:"常规", When:t => t.Get("clockFace") != "模拟");
        }
        if (!child)
        {
            int scale = tile.GridScale;
            yield return new("free", "自由布局", "false", Toggle, Group:"布局");
            yield return new("overlap", "允许重叠", "false", Toggle, Group:"布局");
            yield return new("hideSmall","小窗隐藏","false",Toggle,Group:"布局");
            yield return new("pixelW","固定宽度（0 自动）","0",Number,Max:3000,Group:"布局");
            yield return new("pixelH","固定高度（0 自动）","0",Number,Max:2000,Group:"布局");
            yield return new("readableW","低于此宽度隐藏","0",Number,Max:1600,Group:"布局");
            yield return new("readableH","低于此高度隐藏","0",Number,Max:1000,Group:"布局");
            yield return new("anchor", "缩放锚点", "跟随网格", Choice, "跟随网格|左上|顶部|右上|左侧|中心|右侧|左下|底部|右下", Group:"布局");
            foreach (var (key, label, max) in new[] { ("x","横向位置",5.75), ("y","纵向位置",4.75), ("w","宽度",6.0), ("h","高度",5.0) })
                yield return new(key, label + "（格）", key is "x" or "y" ? "0" : scale.ToString(), Number,
                    Min:key is "x" or "y" ? 0 : tile.Step*scale, Max:(key is "x" or "y" ? max + .25 - tile.Step : max)*scale, Group:"布局",
                    When:t => !t.Flag(key is "x" or "y" ? "lockPosition" : "lockSize"));
            yield return new("lockPosition", "锁定位置", "false", Toggle, Group:"布局");
            yield return new("lockSize", "锁定大小", "false", Toggle, Group:"布局");
            yield return new("aspect", "等比调整", "false", Toggle, Group:"布局", When:t => !t.Flag("lockSize"));
            yield return new("layer", "层级", "0", Number, Min:-100, Group:"布局");
            yield return new("margin", "外边距", "6", Slider, Max:40, Group:"布局");
            foreach (var (key, label, max) in new[] { ("minW","最小宽度",6), ("minH","最小高度",5), ("maxW","最大宽度",6), ("maxH","最大高度",5) })
                yield return new(key, label + "（格）", key.StartsWith("min") ? (tile.Step*scale).ToString(System.Globalization.CultureInfo.InvariantCulture) : (max*scale).ToString(), Number, Min:tile.Step*scale, Max:max*scale, Group:"高级");
        }
        yield return new("angle", "旋转角度", "0", Slider, Min:-180, Max:180, Group:"布局");
        yield return new("padding", "内边距", DefaultPadding(tile.Kind).ToString(), Slider, Max:64, Group:"布局");
        if (!isBlank)
        {
            yield return new("stack", "内部排列", "自动", Choice, "自动|水平|垂直|居中", Group:"布局");
            yield return new("order", "元素顺序", "图标\n标题\n副标题\n内容", List, Group:"布局");
            if (tile.Kind is HomeTileKind.Launch or HomeTileKind.Account or HomeTileKind.Instance or HomeTileKind.Recent
                or HomeTileKind.Versions or HomeTileKind.Server or HomeTileKind.Countdown or HomeTileKind.Quote
                or HomeTileKind.Cpu or HomeTileKind.Gpu or HomeTileKind.Network or HomeTileKind.Disk or HomeTileKind.Memory)
                yield return new("valueFirst", "数值放在前面", "false", Toggle, Group:"布局", When:t => t.Flag("showValue",true));
            if (tile.Kind is HomeTileKind.Music or HomeTileKind.Video or HomeTileKind.Multiplayer or HomeTileKind.Server)
                yield return new("buttonFirst", "按钮放在前面", "false", Toggle, Group:"布局", When:t => t.Flag("showButtons",true));
            yield return new("gapInner", "元素间距", "6", Slider, Max:48, Group:"布局");
            yield return new("alignX", "水平对齐", "居中", Choice, "靠左|居中|靠右", Group:"布局");
            yield return new("alignY", "垂直对齐", "居中", Choice, "顶部|居中|底部", Group:"布局");
        }
        foreach (var f in Get(tile.Kind).Fields) yield return f;
        yield return new("opacity", "整体不透明度 (%)", "100", Slider, Group:"外观");
        yield return new("contentAlpha", "内容不透明度 (%)", "100", Slider, Group:"外观");
        bool launch = tile.Kind == HomeTileKind.Launch;
        if (launch)
            yield return new("launchShape", "按钮形状", "跟随圆角", Choice, "跟随圆角|矩形|胶囊", Group:"外观");
        yield return new("bg", launch ? "按钮背景" : "背景", "跟随主题", Choice, "跟随主题|无|主题纯色|纯色|线性渐变|径向渐变|图片", Group:"外观");
        yield return new("bgColor", "背景颜色", "#FF1C2024", Color, Group:"外观", When:t => t.Get("bg") == "纯色");
        yield return new("stops", launch ? "按钮渐变节点" : "渐变节点", "0 #FF0090FF\n100 #FF12A594", Gradient, Group:"外观", When:t => t.Get("bg").EndsWith("渐变"));
        yield return new("bgAngle", "渐变角度", "45", Slider, Max:360, Group:"外观", When:t => t.Get("bg") == "线性渐变");
        yield return new("bgPath", "背景图片", "", File, Group:"外观", When:t => t.Get("bg") == "图片", Private:true);
        yield return new("bgFill", "图片填充", "覆盖", Choice, "覆盖|完整|拉伸|原始", Group:"外观", When:t => t.Get("bg") == "图片");
        yield return new("bgAlpha", "背景不透明度 (%)", (100 - new HomeTile(tile.Kind, 0, 0, 1, 1).BackgroundTransparency).ToString(), Slider,
            Group:"外观", When:t => t.Get("bg") != "无");
        yield return new("blur", "壁纸模糊半径", "0", Slider, Max:40, Group:"外观");
        static bool CustomCorners(HomeTile t) => t.Kind != HomeTileKind.Launch || t.Get("launchShape") is not ("矩形" or "胶囊");
        yield return new("corner", "圆角", "跟随主题", Choice, "跟随主题|统一|四角独立", Group:"外观", When:CustomCorners);
        yield return new("round", "圆角半径", "12", Slider, Max:96, Group:"外观", When:t => CustomCorners(t) && t.Get("corner") == "统一");
        foreach (var part in new[] { "左上", "右上", "右下", "左下" })
            yield return new("round" + part, part + "圆角", "12", Slider, Max:96, Group:"外观", When:t => CustomCorners(t) && t.Get("corner") == "四角独立");
        yield return new("border", "边框", "自动", Choice, "自动|无|统一|四边独立", Group:"外观");
        yield return new("borderSize", "边框宽度", "1", Slider, Max:24, Group:"外观", When:t => t.Get("border") == "统一");
        foreach (var part in new[] { "左", "上", "右", "下" })
            yield return new("border" + part, part + "边框", "1", Slider, Max:24, Group:"外观", When:t => t.Get("border") == "四边独立");
        static bool Stroke(HomeTile t) => t.Get("border") is "统一" or "四边独立";
        yield return new("borderColor", "边框颜色", "#80FFFFFF", Color, Group:"外观", When:Stroke);
        yield return new("borderAlpha", "边框不透明度 (%)", "100", Slider, Group:"外观", When:Stroke);
        yield return new("shadow", "阴影", "无", Choice, "无|阴影|发光", Group:"外观");
        static bool Shadow(HomeTile t) => t.Get("shadow") is "阴影" or "发光";
        yield return new("shadowColor", "阴影或发光颜色", "#99000000", Color, Group:"外观", When:Shadow);
        yield return new("shadowBlur", "扩散半径", "16", Slider, Max:64, Group:"外观", When:Shadow);
        yield return new("shadowDepth", "阴影偏移", "4", Slider, Max:48, Group:"外观", When:t => t.Get("shadow") == "阴影");
        yield return new("shadowDirection", "阴影方向", "270", Slider, Max:360, Group:"外观", When:t => t.Get("shadow") == "阴影");
        if (!isBlank)
        {
            static bool Icon(HomeTile t) => t.Flag("showIcon");
            yield return new("iconPath", "自定义图标", "", File, Group:"外观", When:Icon, Private:true);
            yield return new("iconSize", "图标大小", "24", Slider, Min:12, Max:144, Group:"外观", When:Icon);
            yield return new("iconColor", "图标颜色", "", Color, Group:"外观", When:Icon);
            yield return new("iconAlpha", "图标不透明度 (%)", "100", Slider, Group:"外观", When:Icon);
            yield return new("iconAngle", "图标旋转", "0", Slider, Min:-180, Max:180, Group:"外观", When:Icon);
            yield return new("iconGap", "图文间距", "6", Slider, Max:48, Group:"外观", When:Icon);
            foreach (var (key, label, size) in new[] { ("title","标题","16"), ("subtitle","副标题","12"), ("body","正文",text ? "16" : ""), ("value","数值",""), ("button","按钮","") })
            {
                bool Applies(HomeTile t) => key switch
                {
                    "title" => t.Flag("showTitle"), "subtitle" => t.Flag("showSubtitle"),
                    "button" => hasButton && t.Flag("showButtons",true), "value" => hasValue && t.Flag("showValue",true) && t.Get("clockFace") != "模拟",
                    _ => t.Flag("showContent",true) && t.Kind is not (HomeTileKind.Picture or HomeTileKind.Gif or HomeTileKind.Divider or HomeTileKind.Pet or HomeTileKind.Spectrum or HomeTileKind.Carousel or HomeTileKind.Wallpaper or HomeTileKind.PlayerModel)
                };
                yield return new(key+"Font", label+"字体", "", Font, Group:"外观", When:Applies);
                yield return new(key+"Size", label+"字号", size, Number, Min:12, Max:128, Group:"外观", When:Applies);
                yield return new(key+"Color", label+"颜色", "", Color, Group:"外观", When:Applies);
                if (key is "value" or "button" || key == "body" && !text) continue;
                yield return new(key+"Weight", label+"字重", key == "title" ? "半粗" : "常规", Choice, "细体|常规|半粗|粗体", Group:"外观", When:Applies);
                yield return new(key+"Italic", label+"斜体", "false", Toggle, Group:"外观", When:Applies);
                yield return new(key+"Alpha", label+"不透明度 (%)", "100", Slider, Group:"外观", When:Applies);
                yield return new(key+"Tracking", label+"字间距", "0", Number, Max:32, Group:"外观", When:Applies);
                yield return new(key+"Leading", label+"行间距", "0", Number, Max:64, Group:"外观", When:Applies);
                yield return new(key+"Wrap", label+"换行", text ? "true" : "false", Toggle, Group:"外观", When:Applies);
                yield return new(key+"Overflow", label+"溢出", "省略", Choice, "省略|裁剪|滚动", Group:"外观", When:Applies);
                yield return new(key+"Stroke", label+"描边宽度", "0", Number, Max:8, Group:"外观", When:Applies);
                yield return new(key+"Outline", label+"描边颜色", "#FF000000", Color, Group:"外观", When:t => Applies(t) && t.Num(key+"Stroke") > 0);
                yield return new(key+"Shadow", label+"阴影", "false", Toggle, Group:"外观", When:Applies);
            }
        }
        yield return new("motion", "启用动画", "true", Toggle, Group:"动画");
        static bool Motion(HomeTile t) => t.Flag("motion",true);
        yield return new("enter", "入场", "淡入", Choice, "无|淡入|滑入|缩放", Group:"动画", When:Motion);
        yield return new("hover", "悬停", "无", Choice, "无|浮起|放大|高亮|发光", Group:"动画", When:Motion);
        static bool Pointer(HomeTile t) => Motion(t) && t.Flag("mouse",true);
        yield return new("parallax", "鼠标视差", "false", Toggle, Group:"动画", When:Pointer);
        yield return new("parallaxDepth", "视差距离", "4", Slider, Min:1, Max:12, Group:"动画", When:t => Pointer(t) && t.Flag("parallax"));
        yield return new("spotlight", "悬停光照", "false", Toggle, Group:"动画", When:Pointer);
        yield return new("spotlightStrength", "光照强度 (%)", "16", Slider, Min:1, Max:50, Group:"动画", When:t => Pointer(t) && t.Flag("spotlight"));
        yield return new("press", "点击", "无", Choice, "无|缩放|涟漪", Group:"动画", When:Motion);
        yield return new("switchMotion", "切换内容", "淡入", Choice, "无|淡入|滑入|缩放", Group:"动画", When:Motion);
        yield return new("duration", "时长 (ms)", "250", Number, Max:3000, Group:"动画", When:Motion);
        yield return new("delay", "延迟 (ms)", "0", Number, Max:5000, Group:"动画", When:Motion);
        yield return new("ease", "缓动", "缓出", Choice, "缓出|缓入|平滑|线性", Group:"动画", When:Motion);
        yield return new("mouse", "响应鼠标", "true", Toggle, Group:"交互");
        yield return new("tip", "悬停提示", "", Group:"交互");
        yield return new("useSound", "点击音效", "false", Toggle, Group:"交互", When:t => t.Flag("mouse", true));
        yield return new("soundPath", "本地音效", "", File, "PCM WAV 音频|*.wav", Group:"交互",
            When:t => t.Flag("mouse", true) && t.Flag("useSound"), Private:true);
        foreach (var key in new[] { "click", "double" })
        {
            var label = key == "click" ? "单击" : "双击";
            yield return new(key, label+"操作", "默认", Choice, "默认|无|启动游戏|切换实例|打开页面|打开目录|打开网页|切换主题|切换壁纸|刷新组件", Group:"交互", When:t => t.Flag("mouse", true));
            yield return new(key+"Id", label+"实例", "", Instance, Group:"交互", When:t => t.Flag("mouse",true) && t.Get(key) is "启动游戏" or "切换实例", Private:true);
            yield return new(key+"Page", label+"页面", "账号", Choice, "账号|下载|设置|更多|联机|版本设置|版本选择", Group:"交互", When:t => t.Flag("mouse",true) && t.Get(key) == "打开页面");
            yield return new(key+"Folder", label+"目录", "", Folder, Group:"交互", When:t => t.Flag("mouse",true) && t.Get(key) == "打开目录", Private:true);
            yield return new(key+"Url", label+"网址", "", Group:"交互", When:t => t.Flag("mouse",true) && t.Get(key) == "打开网页", Private:true);
            yield return new(key+"Theme", label+"主题", "轮换", Choice, "轮换|模糊(默认)|极简|柔和", Group:"交互", When:t => t.Flag("mouse",true) && t.Get(key) == "切换主题");
            yield return new(key+"Wall", label+"壁纸", "", File, Group:"交互", When:t => t.Flag("mouse",true) && t.Get(key) == "切换壁纸", Private:true);
        }
        yield return new("confirm", "执行前确认", "false", Toggle, Group:"交互");
    }
}
