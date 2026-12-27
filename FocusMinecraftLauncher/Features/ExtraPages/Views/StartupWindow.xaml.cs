using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using FocusMinecraftLauncher.Infrastructure.Configuration;
using FocusMinecraftLauncher.Presentation.Controls;

namespace FocusMinecraftLauncher.Features.ExtraPages.Views;

/// <summary>开场与启动准备并行，主窗口接管前保持最后一帧。</summary>
public partial class StartupWindow : Window
{
    private readonly TaskCompletionSource _introFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Storyboard _intro = new();
    private readonly List<(TranslateTransform Offset, Vector Start, int Delay)> _pieces = [];
    private TimeSpan? _lastFrame;
    private double _elapsed;
    internal Task IntroFinished => _introFinished.Task;

    public StartupWindow(StartupAnimationMode mode)
    {
        InitializeComponent();
        if (SystemParameters.HighContrast)
        {
            Brand.Visibility = Visibility.Collapsed;
            ContrastSurface.Visibility = Visibility.Visible;
        }
        else if (mode == StartupAnimationMode.Classic)
        {
            Wordmark.Visibility = Visibility.Collapsed;
            Mark.Width = Mark.Height = 128;
            Gleam.X = Mark.Width;
        }
        else
        {
            Logo.Visibility = Wordmark.Visibility = Visibility.Hidden;
            PreparePieces((ImageSource)FindResource("LauncherIcon"));
            Opacity = 1;
        }
        ContentRendered += FirstFrameRendered;
    }

    // 每片从同一张图标取样，保持原来的朝向、颜色和透明圆角，只做平移。
    private void PreparePieces(ImageSource icon)
    {
        const int count = 4;
        var size = Mark.Width / count;
        for (int row = 0; row < count; row++)
        for (int col = 0; col < count; col++)
        {
            var target = new Vector((col + .5) * size - Mark.Width / 2,
                                    (row + .5) * size - Mark.Height / 2);
            var inner = (row is 1 or 2) && (col is 1 or 2);
            var angle = Math.Atan2(target.Y, target.X) + (inner ? -.2 : .12);
            var start = new Vector((inner ? 68 : 156) * Math.Cos(angle),
                                   (inner ? 54 : 112) * Math.Sin(angle)) - target;
            var offset = new TranslateTransform(start.X, start.Y);
            var tile = new System.Windows.Shapes.Rectangle
            {
                Width = size, Height = size, RenderTransform = offset,
                Fill = new ImageBrush(icon)
                {
                    ViewboxUnits = BrushMappingMode.RelativeToBoundingBox,
                    Viewbox = new Rect((double)col / count, (double)row / count, 1d / count, 1d / count),
                    Stretch = Stretch.Fill
                }
            };
            Canvas.SetLeft(tile, col * size);
            Canvas.SetTop(tile, row * size);
            Pieces.Children.Add(tile);
            _pieces.Add((offset, start, (inner ? 0 : 75) + (row * 3 + col * 5) % 7 * 12));
        }
    }

    private void FirstFrameRendered(object? sender, EventArgs e)
    {
        ContentRendered -= FirstFrameRendered;
        if (_pieces.Count > 0)
        {
            CompositionTarget.Rendering += Assemble;
            return;
        }

        if (ContrastSurface.Visibility == Visibility.Visible)
        {
            Animate(ContrastSurface, OpacityProperty, 0, 1, 0, UiMotion.Enter);
            Animate(ContrastOffset, TranslateTransform.YProperty, -6, 0, 0, UiMotion.Enter);
        }
        else
        {
            Animate(Brand, OpacityProperty, 0, 1, 0, UiMotion.Enter);
            // 在同一时间轴上保留完整图标，背景加载可同时进行。
            _intro.Duration = TimeSpan.FromMilliseconds(UiMotion.Enter + 300);
        }
        BeginIntro();
    }

    private void Assemble(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        // 首帧显示完整的散开状态，限制冷启动长帧推进的时间，避免跳过拼合。
        if (_lastFrame is { } last) _elapsed += Math.Clamp((now - last).TotalMilliseconds, 0, 50);
        _lastFrame = now;
        var finished = true;
        foreach (var (offset, start, delay) in _pieces)
        {
            var t = Math.Clamp((_elapsed - delay) / 520, 0, 1);
            var remaining = 1 - t * t * (3 - 2 * t);
            offset.X = start.X * remaining;
            offset.Y = start.Y * remaining;
            finished &= t >= 1;
        }
        if (!finished) return;

        // 所有碎片归位后原位换成同尺寸原图，避免非整数 DPI 下的拼接缝。
        Logo.Visibility = Wordmark.Visibility = Visibility.Visible;
        ClearPieces();
        MarkOffset.Y = -22;
        Animate(MarkOffset, TranslateTransform.YProperty, 0, -22, 0, UiMotion.Enter);
        Animate(Gleam, TranslateTransform.XProperty, -100, 100, 10, 310, linear: true);
        Animate(Wordmark, OpacityProperty, 0, 1, 50, 200);
        Animate(NameOffset, TranslateTransform.YProperty, 24, 0, 50, UiMotion.Enter);
        BeginIntro();
    }

    private void ClearPieces()
    {
        CompositionTarget.Rendering -= Assemble;
        Pieces.Children.Clear();
        _pieces.Clear();
    }

    private void BeginIntro()
    {
        _intro.Completed += IntroCompleted;
        _intro.Begin(this, isControllable: true);
        Opacity = 1;
    }

    // 所有通道共用同一时间轴。延迟期间保持起点，避免文字或图标先闪现一帧。
    private void Animate(DependencyObject target, DependencyProperty property,
                         double from, double to, int start, int duration, bool linear = false)
    {
        var track = new DoubleAnimationUsingKeyFrames();
        track.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, TimeSpan.Zero));
        if (start > 0)
            track.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, TimeSpan.FromMilliseconds(start)));
        track.KeyFrames.Add(new EasingDoubleKeyFrame(to, TimeSpan.FromMilliseconds(start + duration),
            linear ? null : UiMotion.Arrival));
        Storyboard.SetTarget(track, target);
        Storyboard.SetTargetProperty(track, new PropertyPath(property));
        _intro.Children.Add(track);
    }

    private void IntroCompleted(object? sender, EventArgs e)
    {
        ReleaseIntro();
        _introFinished.TrySetResult();
    }

    private void ReleaseIntro()
    {
        _intro.Completed -= IntroCompleted;
        _intro.Remove(this);
        _intro.Children.Clear();
    }

    internal void Dismiss()
    {
        if (!SystemParameters.ClientAreaAnimation)
        {
            Close();
            return;
        }

        if (Brand.Visibility == Visibility.Visible)
        {
            var shrink = UiMotion.Tween(1, .93, UiMotion.Exit, exiting: true);
            BrandScale.BeginAnimation(ScaleTransform.ScaleXProperty, shrink);
            BrandScale.BeginAnimation(ScaleTransform.ScaleYProperty, shrink);
        }
        var exit = UiMotion.Tween(1, 0, UiMotion.Exit, exiting: true);
        Opacity = 0;
        exit.Completed += (_, _) => Close();
        BeginAnimation(OpacityProperty, exit);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
        base.OnKeyDown(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        ContentRendered -= FirstFrameRendered;
        ClearPieces();
        if (!IntroFinished.IsCompleted)
        {
            ReleaseIntro();
            _introFinished.TrySetResult();
        }
        BeginAnimation(OpacityProperty, null);
        BrandScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        BrandScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        base.OnClosed(e);
    }
}
