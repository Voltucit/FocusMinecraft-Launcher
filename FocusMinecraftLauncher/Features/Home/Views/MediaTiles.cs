using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Presentation.Controls;

namespace FocusMinecraftLauncher.Features.Home.Views;

internal static partial class TileRegistry
{
    private static void RegisterMedia()
    {
        const string images = "图片和动画|*.jpg;*.jpeg;*.png;*.bmp;*.gif";
        var picture = new TileField("value", "图片文件或网址", Kind: FieldKind.File, Choices: images, Private: true);
        var fill = new TileField("mediaFill", "填充方式", "覆盖", FieldKind.Choice, "覆盖|完整|拉伸|原始大小");
        var random = new TileField("slideMode", "播放顺序", "顺序", FieldKind.Choice, "顺序|随机");
        TileField[] crop =
        [
            fill,
            new("mediaZoom", "缩放 (%)", "100", FieldKind.Slider, Min: 10, Max: 400),
            new("mediaAngle", "图片旋转 (°)", "0", FieldKind.Number, Min: -180, Max: 180),
            new("flipX", "水平翻转", "false", FieldKind.Toggle),
            new("flipY", "垂直翻转", "false", FieldKind.Toggle),
            new("cropLeft", "裁剪起点 X (%)", "0", FieldKind.Slider, Max: 99),
            new("cropTop", "裁剪起点 Y (%)", "0", FieldKind.Slider, Max: 99),
            new("cropWidth", "保留宽度 (%)", "100", FieldKind.Slider, Min: 1),
            new("cropHeight", "保留高度 (%)", "100", FieldKind.Slider, Min: 1)
        ];
        TileField[] gif =
        [
            new("gifSpeed", "动图速度 (%)", "100", FieldKind.Slider, Min: 10, Max: 400),
            new("gifLoop", "循环播放", "true", FieldKind.Toggle),
            new("gifPause", "暂停播放", "false", FieldKind.Toggle)
        ];
        Add(HomeTileKind.Picture, "自定义图片", "装饰", "\uEB9F", 2, 2,
            c => new MediaImageTile(c), [picture, .. crop]);
        Add(HomeTileKind.Gif, "GIF 动图", "装饰", "\uE91B", 2, 2,
            c => new MediaImageTile(c), [picture with { Label = "动图文件或网址", Choices = "GIF 动图|*.gif" }, .. gif, .. crop]);
        Add(HomeTileKind.Carousel, "图片轮播", "装饰", "\uE786", 3, 2, c => new MediaImageTile(c),
            new("slides", "图片列表", Kind: FieldKind.Images, Choices: images, Private: true),
            random, new("slideSeconds", "切换间隔 (秒)", "8", FieldKind.Number, Min: 2, Max: 86400), fill);
        Add(HomeTileKind.Wallpaper, "每日壁纸", "装饰", "\uE91B", 3, 2, c => new MediaImageTile(c),
            new("wallUrl", "图片接口网址", Private: true),
            new("wallCycle", "刷新策略", "每天", FieldKind.Choice, "每天|每小时|每次显示"),
            new("wallCache", "使用内存缓存", "true", FieldKind.Toggle), fill);
        Add(HomeTileKind.Quote, "随机语录", "装饰", "\uE8BD", 3, 1, c => new MediaQuoteTile(c),
            new("quotes", "语录库（正文 | 作者）", Kind: FieldKind.List),
            new("quoteUrl", "语录接口网址", Private: true),
            new("quoteAuthor", "显示作者", "true", FieldKind.Toggle),
            new("quoteMinutes", "切换间隔 (分钟)", "5", FieldKind.Number, Min: 1, Max: 1440));
        Add(HomeTileKind.Pet, "桌面宠物", "装饰", "\uE899", 2, 2, c => new MediaImageTile(c),
            picture with { Label = "角色图片、GIF 或精灵图" },
            new("petAction", "动作", "呼吸", FieldKind.Choice, "静止|呼吸|漫步|跳跃"),
            new("petScale", "大小 (%)", "65", FieldKind.Slider, Min: 10),
            new("petRange", "活动范围 (%)", "80", FieldKind.Slider, When: t => t.Get("petAction") is "漫步" or "跳跃"),
            new("petInteraction", "点击互动", "true", FieldKind.Toggle),
            new("petFrames", "精灵图列数", "1", FieldKind.Number, Min: 1, Max: 64),
            new("petRows", "精灵图行数", "1", FieldKind.Number, Min: 1, Max: 64),
            new("petRow", "当前动作行", "1", FieldKind.Number, Min: 1, Max: 64, When: t => t.Int("petRows", 1) > 1),
            new("spriteFps", "动画帧率", "12", FieldKind.Slider, Min: 1, Max: 30, When: t => t.Int("petFrames", 1) > 1));
        var volume = new TileField("mediaVolume", "音量 (%)", "50", FieldKind.Slider);
        var mute = new TileField("mediaMute", "静音", "false", FieldKind.Toggle);
        var auto = new TileField("mediaAuto", "自动播放", "false", FieldKind.Toggle);
        Add(HomeTileKind.Video, "视频磁贴", "装饰", "\uE714", 3, 2, c => new MediaPlayerTile(c),
            new("videoPath", "本地视频或网络 MP4 直链", Kind: FieldKind.File,
                Choices: "视频|*.mp4;*.wmv;*.avi;*.mov;*.m4v;*.webm", Private: true),
            fill, auto with { Default = "true" }, mute with { Default = "true" }, volume,
            new("mediaLoop", "播放结束", "单曲循环", FieldKind.Choice, "单曲循环|停止"),
            new("mediaSpeed", "播放速度 (%)", "100", FieldKind.Slider, Min: 25, Max: 300));
        Add(HomeTileKind.Music, "音乐播放器", "装饰", "\uE8D6", 3, 2, c => new MediaPlayerTile(c),
            new("musicFiles", "本地音乐", Kind: FieldKind.Images, Choices: "音乐|*.mp3;*.wav;*.m4a;*.wma;*.flac;*.aac", Private: true),
            new("songCover", "自定义封面", Kind: FieldKind.File, Choices: images, Private: true),
            new("songLyrics", "歌词文件", Kind: FieldKind.File, Choices: "歌词|*.lrc;*.txt", Private: true),
            new("mediaLoop", "循环模式", "列表循环", FieldKind.Choice, "顺序播放|单曲循环|列表循环|随机播放"),
            auto, mute, volume);
        Add(HomeTileKind.Spectrum, "音频频谱", "装饰", "\uE9D9", 3, 1, c => new MediaSpectrumTile(c),
            new("waveType", "显示方式", "柱状", FieldKind.Choice, "柱状|波形|环形"),
            new("waveColor", "频谱颜色", "#FF30A46C", FieldKind.Color),
            new("waveGain", "灵敏度 (%)", "100", FieldKind.Slider, Min: 10, Max: 500),
            new("waveSmooth", "平滑度 (%)", "65", FieldKind.Slider, Max: 95));
    }
}

internal static class MediaPresentation
{
    public static Stretch Fill(HomeTile tile) => tile.Get("mediaFill", tile.FitImage ? "完整" : "覆盖") switch
    {
        "完整" => Stretch.Uniform, "拉伸" => Stretch.Fill, "原始大小" => Stretch.None, _ => Stretch.UniformToFill
    };

    public static string[] Items(string value) =>
        value.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Take(256).ToArray();

    public static bool IsWeb(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var url) && TileResources.Web(url);

    public static void Transition(UIElement view, HomeTile tile)
    {
        var mode = tile.Get("switchMotion", "淡入");
        if (!tile.Flag("motion", true) || !UiMotion.Allowed(view) || mode == "无") return;
        var animation = UiMotion.Tween(0, 1, tile.Int("duration", 250, 0, 3000));
        animation.BeginTime = TimeSpan.FromMilliseconds(tile.Int("delay", 0, 0, 5000));
        animation.EasingFunction = tile.Get("ease") switch
        {
            "线性" => null, "缓入" => new CubicEase { EasingMode = EasingMode.EaseIn },
            "平滑" => new CubicEase { EasingMode = EasingMode.EaseInOut }, _ => UiMotion.Arrival
        };
        view.BeginAnimation(UIElement.OpacityProperty, animation);
        if (mode == "滑入")
        {
            var shift = new TranslateTransform();
            view.RenderTransform = shift;
            animation.From = 12;
            animation.To = 0;
            shift.BeginAnimation(TranslateTransform.XProperty, animation);
        }
        if (mode == "缩放")
        {
            var scale = new ScaleTransform();
            view.RenderTransformOrigin = new Point(.5, .5);
            view.RenderTransform = scale;
            animation.From = .93;
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
        }
    }
}
