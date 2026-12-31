using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Presentation.Controls;

namespace FocusMinecraftLauncher.Features.Home.Views;

internal sealed class MediaImageTile : TileWidget
{
    private readonly HomeTileImage _image = new();
    private readonly TextBlock _status = new()
    {
        TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8), IsHitTestVisible = false
    };
    private readonly TilePulse _motion;
    private readonly TranslateTransform _offset = new();
    private readonly ScaleTransform _scale = new();
    private int _index = -1;
    private BitmapSource? _wallpaper;
    private DateTime _expires;
    private long _start, _jump;
    private bool _playingGame;
    private bool Motion => !_playingGame && Tile.Flag("motion", true) && UiMotion.Allowed(this);

    internal bool UpdatePlaying(bool running)
    {
        if (_playingGame == running) return false;
        _playingGame = running;
        return true;
    }

    public MediaImageTile(TileContext context) : base(context)
    {
        _motion = new TilePulse(33, PositionPet);
        ClipToBounds = true;
        _image.Configure(context.Tile);
        Children.Add(_image);
        Children.Add(_status);
        if (Tile.Kind != HomeTileKind.Pet) return;
        _image.RenderTransformOrigin = new Point(.5, .5);
        _image.RenderTransform = new TransformGroup { Children = { _scale, _offset } };
        SizeChanged += (_, _) => PositionPet();
        if (Tile.Flag("petInteraction", true))
        {
            _image.MouseLeftButtonDown += (_, _) =>
            {
                if (Active && !Context.Preview && Motion)
                {
                    _jump = Stopwatch.GetTimestamp();
                    _motion.Start();
                }
            };
        }
    }

    internal void RefreshView()
    {
        _image.Configure(Tile);
        if (Tile.Kind == HomeTileKind.Pet) PositionPet();
    }

    protected override void Resume(CancellationToken token)
    {
        _start = Stopwatch.GetTimestamp();
        if (Tile.Kind == HomeTileKind.Pet) PositionPet();
        if (Context.Preview && _image.HasImage) return;
        _ = RenderAsync(token);
    }

    protected override void Pause()
    {
        _motion.Stop();
        ClearHiddenImage();
        _status.Text = "";
    }

    internal void ClearHiddenImage()
    {
        if (!IsLoaded || !IsVisible || !InViewport || !ThemeVisuals.GetWindowActive(this)) Release();
    }

    protected override void Release()
    {
        _image.Present(null);
        _wallpaper = null;
    }

    private static bool IsGif(ReadOnlySpan<char> path)
    {
        int end = path.IndexOfAny('?', '#');
        return (end < 0 ? path : path[..end]).EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
    }

    private async Task RenderAsync(CancellationToken token)
    {
        try
        {
            if (Tile.Kind == HomeTileKind.Carousel)
            {
                var slides = MediaPresentation.Items(Tile.Get("slides"));
                if (slides.Length == 0) { _status.Text = "请添加图片"; return; }
                while (!token.IsCancellationRequested)
                {
                    int step = Tile.Get("slideMode") == "随机" && slides.Length > 1 ? Random.Shared.Next(1, slides.Length) : 1;
                    _index = (_index + step) % slides.Length;
                    try
                    {
                        if (PreviewRemote(slides[_index])) return;
                        var photo = await TileResources.ImageAsync(slides[_index], token, edge: TileResources.EdgeFor(this));
                        token.ThrowIfCancellationRequested();
                        _image.Present(photo);
                        _status.Text = "";
                        MediaPresentation.Transition(_image, Tile);
                    }
                    catch (Exception) when (!token.IsCancellationRequested)
                    {
                        _image.Present(null);
                        _status.Text = $"第 {_index + 1} 张图片无法读取";
                    }
                    if (slides.Length == 1 || Context.Preview) return;
                    await Task.Delay(TimeSpan.FromSeconds(Tile.Int("slideSeconds", 8, 2, 86400)), token);
                }
                return;
            }
            if (Tile.Kind == HomeTileKind.Wallpaper)
            {
                var source = Tile.Get("wallUrl");
                if (!MediaPresentation.IsWeb(source)) { _status.Text = "请填写图片接口网址"; return; }
                bool cache = Tile.Flag("wallCache", true);
                var cycle = Tile.Get("wallCycle", "每天");
                while (!token.IsCancellationRequested)
                {
                    if (_wallpaper == null || DateTime.Now >= _expires || cycle == "每次显示")
                    {
                        if (PreviewRemote(source)) return;
                        var wallpaper = await TileResources.ImageAsync(source, token, false, TileResources.EdgeFor(this));
                        token.ThrowIfCancellationRequested();
                        _wallpaper = cache ? wallpaper : null;
                        _image.Present(wallpaper);
                        _expires = cycle == "每小时" ? DateTime.Now.AddHours(1) : DateTime.Today.AddDays(1);
                        MediaPresentation.Transition(_image, Tile);
                    }
                    else _image.Present(_wallpaper);
                    if (cycle == "每次显示" || Context.Preview) return;
                    await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, (_expires - DateTime.Now).TotalSeconds)), token);
                }
                return;
            }
            if (string.IsNullOrWhiteSpace(Tile.Value)) { _status.Text = "请选择图片"; return; }
            var path = Tile.Value.Trim();
            if (PreviewRemote(path)) return;
            var pet = Tile.Kind == HomeTileKind.Pet;
            if (pet && !Context.Preview && Motion &&
                (Tile.Get("petAction", "呼吸") != "静止" || Tile.Int("petFrames", 1) > 1)) _motion.Start();

            bool gif = Tile.Kind == HomeTileKind.Gif || IsGif(path);
            if (gif && !Context.Preview && Motion && !Tile.Flag("gifPause"))
            {
                var bytes = await TileResources.ReadAsync(path, token);
                token.ThrowIfCancellationRequested();
                var dpi = VisualTreeHelper.GetDpi(this);
                int edge = Math.Clamp((int)Math.Ceiling(Math.Max(ActualWidth * dpi.DpiScaleX, ActualHeight * dpi.DpiScaleY)), 384, 1280);
                bool loop = Tile.Flag("gifLoop", true);
                var speed = Tile.Num("gifSpeed", 100, 10, 400) / 100;
                await Task.Run(() => _image.PlayAsync(bytes, edge, loop, speed, token), token);
            }
            else
            {
                var image = await TileResources.ImageAsync(path, token, edge: TileResources.EdgeFor(this));
                token.ThrowIfCancellationRequested();
                _image.Present(image);
            }
        }
        catch (Exception)
        {
            if (token.IsCancellationRequested) return;
            _motion.Stop();
            _status.Text = "图片无法读取，请检查文件或网址";
        }
    }

    private bool PreviewRemote(string path)
    {
        if (!Context.Preview || !MediaPresentation.IsWeb(path)) return false;
        _status.Text = "网络图片将在主页显示";
        return true;
    }

    private void PositionPet()
    {
        bool moving = !Context.Preview && Active && Motion;
        var action = moving ? Tile.Get("petAction", "呼吸") : "静止";
        double elapsed = moving ? Stopwatch.GetElapsedTime(_start).TotalSeconds : 0;
        double pulse = Math.Sin(elapsed * 3);
        var size = Tile.Num("petScale", 65, 10, 100) / 100;
        var range = Tile.Num("petRange", 80, 0, 100) / 100;
        var jump = _jump == 0 ? 1 : Stopwatch.GetElapsedTime(_jump).TotalSeconds / .45;
        _scale.ScaleX = size;
        _scale.ScaleY = action == "呼吸" ? size * (.97 + .03 * pulse) : size;
        _offset.X = action == "漫步" ? ActualWidth * (1 - size) * .5 * range * Math.Sin(elapsed * 1.2) : 0;
        double y = moving && jump < 1 ? -Math.Sin(Math.PI * jump) : action == "跳跃" ? pulse * range : 0;
        _offset.Y = y * ActualHeight * (1 - size) * .5;
        if (Tile.Int("petFrames", 1) > 1)
            _image.Sprite(Tile, (int)(elapsed * Tile.Int("spriteFps", 12, 1, 30)));
        if (!moving || (action == "静止" && jump >= 1 && Tile.Int("petFrames", 1) <= 1)) _motion.Stop();
    }
}

internal sealed class MediaQuoteTile : TileWidget
{
    private readonly StackPanel _panel = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 4, 10, 4) };
    private readonly TextBlock _quote = new() { TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _author = new() { TextAlignment = TextAlignment.Right, Margin = new Thickness(0, 4, 0, 0), Opacity = .78 };
    private int _last = -1;

    public MediaQuoteTile(TileContext context) : base(context)
    {
        Children.Add(_panel);
        _panel.Children.Add(_quote);
        _panel.Children.Insert(Tile.Flag("valueFirst") ? 0 : 1, _author);
        TileTypography.Apply(_quote, Tile, "body");
        TileTypography.Apply(_author, Tile, "value");
    }

    protected override void Resume(CancellationToken token) => _ = RunAsync(token);
    private async Task RunAsync(CancellationToken token)
    {
        var local = MediaPresentation.Items(Tile.Get("quotes"));
        string source = Tile.Get("quoteUrl").Trim();
        try
        {
            while (!token.IsCancellationRequested)
            {
                var data = (Text: "", By: "");
                if (!Context.Preview && MediaPresentation.IsWeb(source))
                {
                    try
                    {
                        var response = await TileResources.TextAsync(source, token, false);
                        data = Parse(response.Trim());
                    }
                    catch (Exception) when (!token.IsCancellationRequested) { /* 网络不可用时从本地语录库抽取。 */ }
                }
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(data.Text) && local.Length > 0)
                {
                    _last = _last < 0 ? Random.Shared.Next(local.Length)
                        : (_last + Random.Shared.Next(1, Math.Max(2, local.Length))) % local.Length;
                    data = Plain(local[_last]);
                }
                _quote.Text = data.Text.Length > 0 ? data.Text[..Math.Min(2048, data.Text.Length)]
                    : source.Length == 0 ? "请添加语录或填写接口网址" : Context.Preview ? "保存后获取网络语录" : "语录读取失败";
                _author.Text = data.By[..Math.Min(128, data.By.Length)];
                _author.Visibility = _author.Text != "" && Tile.Flag("quoteAuthor", true) && Tile.Flag("showValue", true)
                    ? Visibility.Visible : Visibility.Collapsed;
                MediaPresentation.Transition(_panel, Tile);
                if (Context.Preview || source == "" && local.Length < 2) return;
                await Task.Delay(TimeSpan.FromMinutes(Tile.Int("quoteMinutes", 5, 1, 1440)), token);
            }
        }
        catch (Exception)
        {
            if (!token.IsCancellationRequested) _quote.Text = "无法显示语录";
        }
    }

    private static (string, string) Plain(string line)
    {
        int split = line.LastIndexOf('|');
        return split < 0 ? (line, "") : (line[..split].Trim(), line[(split + 1)..].Trim());
    }

    private static (string, string) Parse(string response)
    {
        if (!response.StartsWith('{')) return Plain(response);
        using var json = JsonDocument.Parse(response);
        string Field(string key) => json.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";
        return (new[] { "text", "quote", "hitokoto", "content" }.Select(Field).FirstOrDefault(x => x != "") ?? "",
            new[] { "author", "from_who", "from" }.Select(Field).FirstOrDefault(x => x != "") ?? "");
    }
}
