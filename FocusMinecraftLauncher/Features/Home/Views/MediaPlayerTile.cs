using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using FocusMinecraftLauncher.Features.Home.Models;
using Button = Wpf.Ui.Controls.Button;

namespace FocusMinecraftLauncher.Features.Home.Views;

// 本地播放器发布当前曲目信息。今后接入系统媒体会话时由桥接层订阅，无需轮询媒体控件。
internal sealed record LocalPlayback(string Name, TimeSpan Duration, TimeSpan Position, bool Playing);

internal sealed class MediaPlayerTile : TileWidget
{
    private readonly string[] _tracks;
    private readonly TilePulse _timer;
    private readonly Grid _art = new() { Margin = new Thickness(8, 2, 8, 2) };
    private readonly TextBlock _title = new() { TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _words = new() { TextTrimming = TextTrimming.CharacterEllipsis, Opacity = .8, FontSize = 12 };
    private readonly Image _cover = new() { Stretch = Stretch.UniformToFill, Margin = new Thickness(0, 0, 10, 0) };
    private readonly Slider _progress = new() { Minimum = 0, Maximum = 1, IsMoveToPointEnabled = true };
    private readonly Slider _volume = new() { Minimum = 0, Maximum = 1, IsMoveToPointEnabled = true, Width = 70 };
    private readonly TextBlock _stamp = new() { FontSize = 12, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _toggle;
    private readonly Button _previous;
    private readonly Button _next;
    private readonly bool _video;
    private bool _play, _updating, _ready;
    private int _index;
    private TimeSpan _position;
    private MediaElement? _element;
    private CancellationTokenSource? _track;
    private CancellationToken _lifetime;
    private FileStream? _movie;
    private (double Seconds, string Text)[] _lines = [];

    public event Action<LocalPlayback>? PlaybackChanged;

    public MediaPlayerTile(TileContext context) : base(context)
    {
        _video = Tile.Kind == HomeTileKind.Video;
        var video = Tile.Get("videoPath").Trim();
        _tracks = _video ? (video.Length == 0 ? [] : [video]) : MediaPresentation.Items(Tile.Get("musicFiles"));
        _play = Tile.Flag("mediaAuto", _video);
        ClipToBounds = true;
        int controlRow = Tile.Flag("buttonFirst") ? 0 : 1;
        RowDefinitions.Add(new RowDefinition());
        RowDefinitions.Add(new RowDefinition());
        RowDefinitions[controlRow].Height = GridLength.Auto;
        SetRow(_art,1-controlRow);
        _art.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _art.ColumnDefinitions.Add(new ColumnDefinition());
        _art.Children.Add(_cover);
        var details = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        SetColumn(details, 1);
        details.Children.Add(_title);
        details.Children.Add(_words);
        _art.Children.Add(details);
        Children.Add(_art);
        TileTypography.Apply(_title, Tile, "body");
        TileTypography.Apply(_words, Tile, "value");
        TileTypography.Apply(_stamp, Tile, "value");
        var row = new DockPanel { Margin = new Thickness(4, 0, 4, 2) };
        SetRow(row, controlRow);
        _previous = Control("\uE892", "上一首", () => Change(-1));
        _next = Control("\uE893", "下一首", () => Change(1));
        _toggle = Control("\uE768", "播放", Toggle);
        row.Children.Add(_previous);
        row.Children.Add(_toggle);
        row.Children.Add(_next);
        _volume.Value = Tile.Flag("mediaMute", _video) ? 0 : Tile.Num("mediaVolume", 50, 0, 100) / 100;
        AutomationProperties.SetName(_volume, "音量");
        _volume.ValueChanged += (_, _) => { if (_element != null && !Context.Preview) _element.Volume = _volume.Value; };
        DockPanel.SetDock(_volume, Dock.Right);
        DockPanel.SetDock(_stamp, Dock.Right);
        row.Children.Add(_volume);
        row.Children.Add(_stamp);
        row.Children.Add(_progress);
        AutomationProperties.SetName(_progress, "播放进度");
        _progress.ValueChanged += (_, _) =>
        {
            if (!_updating && _ready && _element != null && !Context.Preview)
                _element.Position = TimeSpan.FromSeconds(_progress.Value);
        };
        if (Tile.Flag("showButtons", true)) Children.Add(row);
        _timer = new TilePulse(400, Tick);
        SizeChanged += (_, _) => ArrangePlayer();
    }

    private void ArrangePlayer()
    {
        _previous.Visibility = _next.Visibility = _tracks.Length > 1 && ActualWidth >= 158 ? Visibility.Visible : Visibility.Collapsed;
        _stamp.Visibility = ActualWidth >= 340 && Tile.Flag("showValue", true) ? Visibility.Visible : Visibility.Collapsed;
        _volume.Visibility = ActualWidth >= 260 ? Visibility.Visible : Visibility.Collapsed;
        _words.Visibility = ActualHeight >= 86 && Tile.Flag("showValue", true) ? Visibility.Visible : Visibility.Collapsed;
        _cover.Width = _cover.Height = Math.Clamp(ActualHeight - 50, 20, Math.Min(96, Math.Max(20, ActualWidth * .3)));
        _cover.Visibility = !_video && ActualWidth >= 145 && _cover.Source != null ? Visibility.Visible : Visibility.Collapsed;
    }

    private Button Control(string glyph, string label, Action action)
    {
        var button = new Button
        {
            ToolTip = label, Padding = new Thickness(5), MinWidth = 28, MinHeight = 28
        };
        button.SetResourceReference(StyleProperty, "QuietButton");
        SetControlLabel(button, glyph, label);
        button.Click += (_, _) => action();
        return button;
    }

    private void SetControlLabel(Button button, string glyph, string label)
    {
        var caption = new TextBlock { Text = label, FontSize = 14 };
        if (Tile.Get("buttonFont").Length == 0)
        {
            caption.Text = glyph;
            caption.FontFamily = new FontFamily("Segoe MDL2 Assets");
        }
        TileTypography.Apply(caption, Tile, "button");
        button.Content = caption;
        button.ToolTip = label;
        AutomationProperties.SetName(button, label);
    }

    protected override void Resume(CancellationToken token)
    {
        _lifetime = token;
        _ = OpenAsync();
    }

    protected override void Pause()
    {
        try
        {
            if (_ready && _element != null) _position = _element.Position;
        }
        finally { CloseTrack(); }
    }

    protected override void Release()
    {
        CloseTrack();
        PlaybackChanged = null;
    }

    private void CloseTrack()
    {
        _timer.Stop();
        _track?.Cancel();
        _track?.Dispose();
        _track = null;
        _ready = false;
        if (_element != null)
        {
            _element.MediaOpened -= Opened;
            _element.MediaEnded -= Ended;
            _element.MediaFailed -= Failed;
            try { _element.Close(); }
            catch (InvalidOperationException) { /* 媒体后端已关闭。 */ }
            Children.Remove(_element);
            _element = null;
        }
        _movie?.Dispose();
        _movie = null;
        _cover.Source = null;
        _words.Text = _stamp.Text = "";
        _lines = [];
    }

    private async Task OpenAsync()
    {
        CloseTrack();
        _art.Visibility = Visibility.Visible;
        if (_tracks.Length == 0) { _title.Text = _video ? "请选择视频" : "请添加本地音乐"; return; }
        var source = _tracks[_index];
        _track = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        var token = _track.Token;
        try
        {
            var remote = _video && MediaPresentation.IsWeb(source);
            _title.Text = remote ? "网络视频" : Path.GetFileNameWithoutExtension(source);
            _title.ToolTip = _title.Text;
            if (!remote && !Playable(source)) throw new InvalidDataException();
            if (remote)
            {
                if (Context.Preview) { _title.Text = "网络视频将在主页播放"; return; }
                if (!_play) return;
                _title.Text = "正在载入视频…";
                var movie = await HomeMovieCache.AcquireAsync(source, token);
                if (token.IsCancellationRequested) { movie.Dispose(); return; }
                _movie = movie;
                source = movie.Name;
            }
            if (!_video)
            {
                _ = LoadArtworkAsync(source, token);
                if (Context.Preview) return;
            }
            _element = new MediaElement
            {
                LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Close, ScrubbingEnabled = true,
                Volume = Context.Preview ? 0 : _volume.Value,
                Stretch = MediaPresentation.Fill(Tile), IsHitTestVisible = false
            };
            if (!_video) _element.Width = _element.Height = 0;
            _element.MediaOpened += Opened;
            _element.MediaEnded += Ended;
            _element.MediaFailed += Failed;
            SetRow(_element,GetRow(_art));
            Children.Insert(0, _element);
            _element.Source = new Uri(source, UriKind.Absolute);
            _element.Pause();
        }
        catch (Exception)
        {
            if (token.IsCancellationRequested) return;
            CloseTrack();
            _title.Text = _video ? "请检查视频文件或 MP4 直链（限 256 MB）" : "音乐文件无法读取";
        }
    }

    private bool Playable(string path)
    {
        if (!TileResources.Local(path)) return false;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return _video ? ext is ".mp4" or ".wmv" or ".avi" or ".mov" or ".m4v" or ".webm"
            : ext is ".mp3" or ".wav" or ".m4a" or ".wma" or ".flac" or ".aac";
    }

    private void Opened(object sender, RoutedEventArgs args)
    {
        if (sender != _element || _element == null || !Active) return;
        _ready = true;
        if (_video) _art.Visibility = Visibility.Collapsed;
        _element.Position = _position;
        _element.SpeedRatio = _video ? Tile.Num("mediaSpeed", 100, 25, 300) / 100 : 1;
        Synchronize();
    }

    private void Failed(object? sender, ExceptionRoutedEventArgs args)
    {
        if (_element == null || sender != _element) return;
        CloseTrack();
        _art.Visibility = Visibility.Visible;
        _title.Text = "媒体无法播放，请检查文件和系统解码器";
    }

    private void Toggle()
    {
        if (!Active || Context.Preview || _tracks.Length == 0) return;
        if (!_ready) { _play = true; _ = OpenAsync(); return; }
        _play = !_play;
        Synchronize();
    }

    private void Synchronize()
    {
        if (_element == null || !_ready || Context.Preview || !Active) return;
        SetControlLabel(_toggle, _play ? "\uE769" : "\uE768", _play ? "暂停" : "播放");
        if (_play) { _element.Play(); _timer.Start(); }
        else { _element.Pause(); _timer.Stop(); }
        Tick();
    }

    private void Ended(object sender, RoutedEventArgs e)
    {
        if (_element == null || sender != _element || Context.Preview || !Active) return;
        var repeat = Tile.Get("mediaLoop", _video ? "单曲循环" : "列表循环");
        if (repeat == "单曲循环" || _tracks.Length == 1 && repeat is "随机播放" or "列表循环")
        {
            _element.Position = TimeSpan.Zero;
            _element.Play();
        }
        else if (repeat == "停止" || repeat == "顺序播放" && _index == _tracks.Length - 1)
        {
            _play = false;
            _element.Position = TimeSpan.Zero;
            Synchronize();
        }
        else Change(repeat == "随机播放" && _tracks.Length > 1 ? Random.Shared.Next(1, _tracks.Length) : 1);
    }

    private void Change(int delta)
    {
        if (!Active || Context.Preview || _tracks.Length == 0) return;
        _index = (_index + _tracks.Length + delta) % _tracks.Length;
        _position = TimeSpan.Zero;
        _play = true;
        _ = OpenAsync();
    }

    private void Tick()
    {
        if (!_ready || _element == null) return;
        var position = _element.Position;
        var duration = _element.NaturalDuration.HasTimeSpan ? _element.NaturalDuration.TimeSpan : TimeSpan.Zero;
        if (duration > TimeSpan.Zero && !_progress.IsMouseCaptureWithin)
        {
            _updating = true;
            _progress.Maximum = duration.TotalSeconds;
            _progress.Value = position.TotalSeconds;
            _updating = false;
            _stamp.Text = duration.TotalHours >= 1 ? $@"{position:h\:mm\:ss}/{duration:h\:mm\:ss}" : $@"{position:mm\:ss}/{duration:mm\:ss}";
        }
        if (_lines.Length > 0)
        {
            var line = Array.FindLastIndex(_lines, l => l.Seconds <= position.TotalSeconds);
            _words.Text = line < 0 ? "" : _lines[line].Text;
        }
        PlaybackChanged?.Invoke(new(_title.Text, duration, position, _play));
    }

    private async Task LoadArtworkAsync(string path, CancellationToken token)
    {
        var cover = Tile.Get("songCover").Trim();
        try
        {
            var lyrics = Tile.Get("songLyrics").Trim();
            if (lyrics == "") lyrics = Path.ChangeExtension(path, ".lrc");
            if (TileResources.Local(lyrics) && Path.GetExtension(lyrics).ToLowerInvariant() is ".lrc" or ".txt")
            {
                var bytes = await TileResources.ReadAsync(lyrics, token);
                if (bytes.Length <= 512 * 1024)
                {
                    var lines = await Task.Run(() => Lyrics(bytes), token);
                    token.ThrowIfCancellationRequested();
                    _lines = lines;
                    if (_ready) Tick();
                }
            }
        }
        catch (Exception) { /* 歌词和封面均可独立缺省。 */ }
        if (token.IsCancellationRequested) return;
        string[] paths = cover != "" ? [cover] : [Path.ChangeExtension(path, ".jpg"), Path.Combine(Path.GetDirectoryName(path)!, "cover.jpg")];
        foreach (var item in paths)
        {
            try
            {
                if (Context.Preview && !TileResources.Local(item)) continue;
                var bitmap = await TileResources.ImageAsync(item, token, edge: 256);
                token.ThrowIfCancellationRequested();
                _cover.Source = bitmap;
                ArrangePlayer();
                break;
            }
            catch (Exception) { if (token.IsCancellationRequested) return; }
        }
    }

    private static (double, string)[] Lyrics(byte[] data)
    {
        var list = new List<(double, string)>();
        var lines = System.Text.Encoding.UTF8.GetString(data).TrimStart('\uFEFF').Split('\n').Take(4096);
        foreach (var line in lines)
        {
            var value = line.Trim();
            int end = value.IndexOf(']');
            if (value.StartsWith('[') && end > 0)
            {
                var time = value[1..end].Split(':');
                if (time.Length == 2 && int.TryParse(time[0], out int m) &&
                    double.TryParse(time[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                    list.Add((m * 60d + seconds, value[(end + 1)..].Trim()));
            }
            else if (value.Length > 0) list.Add((list.Count * 5d, value));
        }
        return list.OrderBy(x => x.Item1).ToArray();
    }
}
