using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using FocusMinecraftLauncher.Infrastructure.Runtime;
using FocusMinecraftLauncher.Navigation;
using FocusMinecraftLauncher.Presentation;
using FocusMinecraftLauncher.Presentation.Controls;
using FocusMinecraftLauncher.Presentation.Dialogs;

namespace FocusMinecraftLauncher.Features.Home.Views;

internal sealed partial class TileSurface
{
    private readonly TranslateTransform _lift = new();
    private readonly ScaleTransform _zoom = new();
    private DispatcherTimer? _pending;
    private bool _pressed;
    private bool _second;
    private bool Motion => Tile.Flag("motion",true) && UiMotion.Allowed(this);
    private int DurationMs => Tile.Int("duration",250,0,3000);

    private DoubleAnimation Tween(double from, double to, bool fast = false) => new(from, to,
        TimeSpan.FromMilliseconds(fast ? Math.Min(160,DurationMs) : DurationMs))
    {
        BeginTime = TimeSpan.FromMilliseconds(Tile.Int("delay",0,0,5000)),
        FillBehavior = FillBehavior.Stop,
        EasingFunction = Tile.Get("ease") switch
        {
            "线性" => null, "平滑" => new CubicEase { EasingMode = EasingMode.EaseInOut },
            "缓入" => new CubicEase { EasingMode = EasingMode.EaseIn }, _ => UiMotion.Arrival
        }
    };

    private void Animate(string key)
    {
        if (!Motion || Context.Preview) return;
        switch (Tile.Get(key,"淡入"))
        {
            case "淡入": _panel.BeginAnimation(OpacityProperty,Tween(0,1)); break;
            case "滑入": _lift.BeginAnimation(TranslateTransform.YProperty,Tween(12,0)); break;
            case "缩放": Scale(.93,1); break;
        }
    }

    private void Scale(double from, double to)
    {
        _zoom.ScaleX = _zoom.ScaleY = to;
        _zoom.BeginAnimation(ScaleTransform.ScaleXProperty,Tween(from,to,true));
        _zoom.BeginAnimation(ScaleTransform.ScaleYProperty,Tween(from,to,true));
    }

    private void Hover(bool enter)
    {
        if (!Motion || !Active || Context.Preview) return;
        switch (Tile.Get("hover"))
        {
            case "浮起":
                var y = _lift.Y;
                _lift.Y = enter ? -4 : 0;
                _lift.BeginAnimation(TranslateTransform.YProperty,Tween(y,_lift.Y,true));
                break;
            case "放大": Scale(_zoom.ScaleX,enter ? 1.04 : 1); break;
            case "发光":
                var color = (TryFindResource("FocusRing") as SolidColorBrush)?.Color ?? Colors.White;
                if (_highlight.Effect is not DropShadowEffect glow || glow.Color != color)
                {
                    _highlight.SetResourceReference(Border.BorderBrushProperty,"FocusRing");
                    _highlight.BorderThickness = new Thickness(1.5);
                    glow = new DropShadowEffect { Color = color, BlurRadius = 12, ShadowDepth = 0 };
                    glow.Freeze();
                    _highlight.Effect = glow;
                }
                goto case "高亮";
            case "高亮":
                var alpha = _highlight.Opacity;
                _highlight.Opacity = enter ? .27 : 0;
                _highlight.BeginAnimation(OpacityProperty,Tween(alpha,_highlight.Opacity,true));
                break;
        }
    }

    private void ConfigureInput()
    {
        bool interactive = !Context.Preview && Tile.Flag("mouse",true);
        IsHitTestVisible = interactive;
        var navigation = interactive ? KeyboardNavigationMode.Continue : KeyboardNavigationMode.None;
        KeyboardNavigation.SetTabNavigation(this,navigation);
        KeyboardNavigation.SetDirectionalNavigation(this,navigation);
        Focusable = interactive && Tile.Get("click","默认") is not ("默认" or "无");
        Cursor = Focusable ? Cursors.Hand : null;
        System.Windows.Automation.AutomationProperties.SetName(this,Focusable ? Tile.Get("title",Tile.Title) + "，" + Tile.Get("click") : "");
        ToolTip = Tile.Get("tip") is { Length: > 0 } tip ? tip : null;
    }

    private void AttachInput()
    {
        MouseEnter += (_,_) => Hover(true);
        MouseEnter += TrackPointer;
        MouseMove += TrackPointer;
        MouseLeave += (_,_) =>
        {
            Hover(false);
            ResetPointer(true);
            _pressed = _soundDown = false;
        };
        PreviewKeyDown += (_,args) =>
        {
            if (!Active || Context.Preview || !IsHitTestVisible || args.Key is not (Key.Space or Key.Enter) || args.IsRepeat) return;
            if (Tile.Get("click","默认") == "默认" && !Tile.Flag("confirm"))
            {
                if (Keyboard.FocusedElement is ButtonBase { IsEnabled: true }) PlayClick();
                return;
            }
            args.Handled = true;
            Dispatch("click",args.OriginalSource as DependencyObject);
        };
        PreviewMouseLeftButtonDown += Press;
        PreviewMouseLeftButtonUp += Click;
    }

    private void Press(object sender, MouseButtonEventArgs e)
    {
        if (!Active || Context.Preview || !IsHitTestVisible) return;
        _soundDown = Tile.Flag("useSound");
        if (Motion && Tile.Get("press") == "缩放")
        {
            var animation = Tween(_zoom.ScaleX,.96,true);
            animation.AutoReverse = true;
            _zoom.BeginAnimation(ScaleTransform.ScaleXProperty,animation);
            _zoom.BeginAnimation(ScaleTransform.ScaleYProperty,animation);
        }
        if (Motion && Tile.Get("press") == "涟漪")
        {
            var p = e.GetPosition(_clip);
            var circle = new Ellipse { Fill = Brushes.White, Opacity = 0, IsHitTestVisible = false,
                RenderTransformOrigin = new Point(p.X/Math.Max(1,_clip.ActualWidth),p.Y/Math.Max(1,_clip.ActualHeight)) };
            var zoom = new ScaleTransform();
            circle.RenderTransform = zoom;
            _clip.Children.Add(circle);
            var fade = Tween(.26,0);
            fade.Completed += (_,_) => _clip.Children.Remove(circle);
            circle.BeginAnimation(OpacityProperty,fade);
            zoom.BeginAnimation(ScaleTransform.ScaleXProperty,Tween(.1,2.2));
            zoom.BeginAnimation(ScaleTransform.ScaleYProperty,Tween(.1,2.2));
        }
        if (Tile.Get("click","默认") == "默认" && Tile.Get("double","默认") == "默认" && !Tile.Flag("confirm")) return;
        _second = e.ClickCount == 2 && Tile.Get("double","默认") != "默认";
        if (_second) _pending?.Stop();
        _pressed = true;
        e.Handled = true;
    }

    private void Click(object sender, MouseButtonEventArgs e)
    {
        if (_soundDown && !_pressed && IsMouseOver) PlayClick();
        _soundDown = false;
        if (!_pressed) return;
        _pressed = false;
        e.Handled = true;
        if (_second) { Dispatch("double",null); return; }
        if (Tile.Get("double","默认") == "默认") { Dispatch("click",e.OriginalSource as DependencyObject); return; }
        _pending?.Stop();
        var source = e.OriginalSource as DependencyObject;
        _pending = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(System.Windows.Forms.SystemInformation.DoubleClickTime) };
        _pending.Tick += (_,_) => { _pending?.Stop(); Dispatch("click",source); };
        _pending.Start();
    }

    private void CancelInput()
    {
        _pending?.Stop();
        _pending = null;
        _pressed = false;
        ResetPointer(false);
        ResetSound();
        _lift.BeginAnimation(TranslateTransform.YProperty,null);
        _lift.Y = 0;
        _zoom.BeginAnimation(ScaleTransform.ScaleXProperty,null);
        _zoom.BeginAnimation(ScaleTransform.ScaleYProperty,null);
        _zoom.ScaleX = _zoom.ScaleY = 1;
        _highlight.BeginAnimation(OpacityProperty,null);
        _highlight.Opacity = 0;
        _highlight.Effect = null;
        _highlight.BorderThickness = new Thickness(0);
        _panel.BeginAnimation(OpacityProperty,null);
        foreach (var ripple in _clip.Children.OfType<Ellipse>().ToArray()) _clip.Children.Remove(ripple);
    }

    private async void Dispatch(string key, DependencyObject? source)
    {
        if (!Active || Context.Preview || !IsVisible || !IsHitTestVisible) return;
        var action = Tile.Get(key,"默认");
        if (action == "无") return;
        var session = Home.Session;
        try
        {
            if (Tile.Flag("confirm") && !MessageDialog.Confirm(Tile.Title, "确认执行" + (action == "默认" ? "此操作" : action) + "？", "执行", "取消", warning: false)) return;
            if (!Active || Context.Preview || !IsHitTestVisible) return;
            PlayClick();
            switch (action)
            {
                case "默认":
                    for (var v = source as Visual; v != null && v != this; v = VisualTreeHelper.GetParent(v) as Visual)
                    {
                        if (v is not ButtonBase button || !button.IsEnabled) continue;
                        if (button.Command is { } cmd && cmd.CanExecute(button.CommandParameter)) cmd.Execute(button.CommandParameter);
                        else if (button.Command == null) button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        break;
                    }
                    break;
                case "启动游戏" or "切换实例":
                    if (Tile.Get(key+"IdRoot") is { Length: > 0 } root && !root.Equals(session.SelectedRoot,StringComparison.OrdinalIgnoreCase) ||
                        !TileRegistry.SelectInstance(Home,Tile.Get(key+"Id"),action == "启动游戏"))
                        session.NotifyTask("无法切换或启动，请检查实例与游戏目录。",true);
                    break;
                case "打开页面":
                    switch (Tile.Get(key+"Page"))
                    {
                        case "版本选择": if (Home.OpenInstances.CanExecute(null)) Home.OpenInstances.Execute(null); break;
                        case "版本设置": if (Home.OpenInstanceSettings.CanExecute(null)) Home.OpenInstanceSettings.Execute(null); break;
                        default:
                            session.Navigate(Tile.Get(key+"Page") switch
                            {
                                "下载" => MainPage.Downloads, "设置" => MainPage.Settings, "更多" => MainPage.More,
                                "联机" => MainPage.Multiplayer, _ => MainPage.Accounts
                            });
                            break;
                    }
                    break;
                case "打开网页":
                    if (!Uri.TryCreate(Tile.Get(key+"Url"),UriKind.Absolute,out var uri) || !TileResources.Web(uri)) throw new ArgumentException();
                    Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                    break;
                case "打开目录":
                    var path = Tile.Get(key+"Folder");
                    if (!TileResources.Local(path)) throw new ArgumentException();
                    RuntimeSupport.OpenFolder(path);
                    break;
                case "切换主题":
                    session.Theme = Tile.Get(key+"Theme","轮换") == "轮换" ? session.Theme switch
                    {
                        UiTheme.GlassThemeName => UiTheme.FlatThemeName, UiTheme.FlatThemeName => UiTheme.SoftThemeName,
                        _ => UiTheme.GlassThemeName
                    } : Tile.Get(key+"Theme");
                    break;
                case "切换壁纸":
                    var image = Tile.Get(key+"Wall");
                    if (!TileResources.Local(image)) throw new ArgumentException();
                    await session.SetCustomBackgroundAsync(image);
                    if (session.BackgroundError.Length > 0) session.NotifyTask(session.BackgroundError,true);
                    break;
                case "刷新组件":
                    if (Parent is ContentControl host)
                    {
                        Dispose();
                        host.Content = Create(Context);
                    }
                    else if (Parent is UniformGrid grid)
                    {
                        int i = grid.Children.IndexOf(this);
                        Dispose();
                        grid.Children.RemoveAt(i);
                        var replacement = Create(Context);
                        replacement.Margin = Margin;
                        grid.Children.Insert(i,replacement);
                    }
                    break;
            }
        }
        catch (Exception) { session.NotifyTask("无法执行" + action + "，请检查组件设置。",true); }
    }
}
