using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;
using FocusMinecraftLauncher.Features.Accounts.Controls;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Presentation.Controls;
using FocusMinecraftLauncher.Preview;

namespace FocusMinecraftLauncher.Features.Home.Views;

internal sealed class GameModelTile : TileWidget
{
    private readonly OrthographicCamera _camera = new(new(0, 0, 80), new(0, 0, -1), new(0, 1, 0), 50)
        { NearPlaneDistance = 1, FarPlaneDistance = 160 };
    private readonly ModelVisual3D _figure = new();
    private readonly Viewport3D _view;
    private readonly bool _custom;
    private PreviewAccount? _account;
    private byte[]? _skin, _cape;
    private bool _slim;
    private MinecraftPlayerModel? _model;
    private CancellationToken _life;
    private int _version;
    private Point _previous;
    private double _yaw, _pitch;

    internal GameModelTile(TileContext context) : base(context)
    {
        _custom = Tile.Get("skinMode") == "自定义";
        _yaw = Tile.Num("yaw", -25, -180, 180);
        _pitch = Tile.Num("pitch", 10, -60, 60);
        _view = new Viewport3D { Camera = _camera, IsHitTestVisible = false, ClipToBounds = true };
        var lights = new Model3DGroup();
        lights.Children.Add(new AmbientLight(Color.FromRgb(176, 176, 176)));
        lights.Children.Add(new DirectionalLight(Color.FromRgb(112, 112, 112), new Vector3D(-.4, -.8, -1)));
        _view.Children.Add(new ModelVisual3D { Content = lights });
        _view.Children.Add(_figure);
        Children.Add(_view);
        _view.SizeChanged += (_, _) => ResizeCamera();
        if (!Tile.Flag("modelDrag", true)) return;

        Background = Brushes.Transparent;
        Focusable = true;
        Cursor = Cursors.Hand;
        AutomationProperties.SetName(this, "玩家模型");
        AutomationProperties.SetHelpText(this, "拖动或用方向键旋转，按 Home 还原视角");
        MouseLeftButtonDown += (_, e) =>
        {
            if (!Active || Context.Preview || _model == null) return;
            Focus();
            _previous = e.GetPosition(this);
            if (CaptureMouse()) StopRotation();
            e.Handled = true;
        };
        MouseMove += (_, e) =>
        {
            if (!IsMouseCaptured || _model == null || !Active) return;
            if (e.LeftButton == MouseButtonState.Released) { ReleaseMouseCapture(); return; }
            var point = e.GetPosition(this);
            _model.Yaw.Angle = (_model.Yaw.Angle + (point.X - _previous.X) * .6) % 360;
            _model.Pitch.Angle = Math.Clamp(_model.Pitch.Angle - (point.Y - _previous.Y) * .4, -60, 60);
            _previous = point;
            e.Handled = true;
        };
        MouseLeftButtonUp += (_, e) => { if (IsMouseCaptured) { ReleaseMouseCapture(); e.Handled = true; } };
        LostMouseCapture += (_, _) => UpdateMotion();
        KeyDown += (_, e) =>
        {
            if (!Active || Context.Preview || _model == null || e.Key is not (Key.Up or Key.Down or Key.Left or Key.Right or Key.Home)) return;
            StopRotation();
            switch (e.Key)
            {
                case Key.Left: _model.Yaw.Angle -= 15; break;
                case Key.Right: _model.Yaw.Angle += 15; break;
                case Key.Up: _model.Pitch.Angle = Math.Min(60, _model.Pitch.Angle + 5); break;
                case Key.Down: _model.Pitch.Angle = Math.Max(-60, _model.Pitch.Angle - 5); break;
                case Key.Home:
                    _model.Yaw.Angle = Tile.Num("yaw", -25, -180, 180);
                    _model.Pitch.Angle = Tile.Num("pitch", 10, -60, 60);
                    break;
            }
            UpdateMotion();
            e.Handled = true;
        };
    }

    private void ResizeCamera()
    {
        if (_view.ActualHeight > 0)
            _camera.Width = Math.Max(26, 39 * _view.ActualWidth / _view.ActualHeight) / (Tile.Num("modelZoom", 100, 40, 240) / 100);
    }

    // 保留已准备的皮肤网格和用户拖动后的视角。只在显式调整相应视角时覆盖它。
    internal void RefreshView(HomeTile previous)
    {
        if (Context.Preview && IsMouseCaptured) ReleaseMouseCapture();
        if (previous.Get("yaw") != Tile.Get("yaw"))
        {
            StopRotation();
            _yaw = Tile.Num("yaw", -25, -180, 180);
            if (_model != null) _model.Yaw.Angle = _yaw;
        }
        if (previous.Get("pitch") != Tile.Get("pitch"))
        {
            _pitch = Tile.Num("pitch", 10, -60, 60);
            if (_model != null) _model.Pitch.Angle = _pitch;
        }
        ResizeCamera();
        UpdateMotion();
    }

    protected override void Resume(CancellationToken token)
    {
        _life = token;
        TilePulse.RateChanged += UpdateMotion;
        if (!_custom) Home.Session.PropertyChanged += AccountChanged;
        AccountChanged(null, new(null));
    }

    private void AccountChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!Active) return;
        var next = _custom ? null : Home.Session.CurrentAccount;
        if (sender != null && ReferenceEquals(next, _account)) return;
        if (_account != null) _account.PropertyChanged -= AppearanceChanged;
        _account = next;
        if (_account != null) _account.PropertyChanged += AppearanceChanged;
        AppearanceChanged(null, new(null));
    }

    private async void AppearanceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!Active) return;
        var skin = _account?.SkinPng;
        var cape = Tile.Flag("cape", true) ? _account?.CapePng : null;
        var slim = Tile.Get("model") switch
        {
            "标准" => false, "纤细" => true, _ => _account?.IsSlimSkin == true
        };
        if (sender != null && ReferenceEquals(skin, _skin) && ReferenceEquals(cape, _cape) && slim == _slim) return;
        _skin = skin;
        _cape = cape;
        _slim = slim;
        var version = ++_version;
        var token = _life;
        try
        {
            if (_custom)
            {
                if (!TileResources.Local(Tile.Get("skin"))) { Unavailable("请选择皮肤 PNG"); return; }
                skin = await TileResources.ReadAsync(Tile.Get("skin"), token);
            }
            var mesh = await Task.Run(() => MinecraftPlayerModel.Prepare(skin, slim, cape), token);
            if (token.IsCancellationRequested || version != _version) return;
            ClearModel();
            _model = new MinecraftPlayerModel(mesh);
            _model.Yaw.Angle = _yaw;
            _model.Pitch.Angle = _pitch;
            _figure.Content = _model.Root;
            if (_view.Parent == null) { Children.Clear(); Children.Add(_view); }
            UpdateMotion();
        }
        catch (Exception)
        {
            if (token.IsCancellationRequested || version != _version) return;
            ClearModel();
            Unavailable(_custom ? "无法读取皮肤，请重新选择 PNG" : "无法显示当前玩家皮肤");
        }
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == ThemeVisuals.MotionAllowedProperty) UpdateMotion();
    }

    private void StopRotation()
    {
        if (_model == null) return;
        var yaw = _model.Yaw.Angle;
        _model.Yaw.BeginAnimation(AxisAngleRotation3D.AngleProperty, null);
        _model.Yaw.Angle = yaw % 360;
    }

    private void UpdateMotion()
    {
        if (_model == null) return;
        bool allowed = Active && !Context.Preview && Tile.Flag("motion", true) && UiMotion.Allowed(this);
        _model.SetWalking(allowed && Tile.Get("pose", "行走") == "行走", TilePulse.EffectiveFps);
        StopRotation();
        double speed = Tile.Num("spin", 0, -90, 90);
        if (!allowed || IsMouseCaptured || Math.Abs(speed) < .01) return;
        double from = _model.Yaw.Angle;
        var rotation = new DoubleAnimation(from, from + Math.Sign(speed) * 360, TimeSpan.FromSeconds(360 / Math.Abs(speed)))
            { RepeatBehavior = RepeatBehavior.Forever };
        Timeline.SetDesiredFrameRate(rotation, TilePulse.EffectiveFps);
        _model.Yaw.BeginAnimation(AxisAngleRotation3D.AngleProperty, rotation);
    }

    private void ClearModel()
    {
        if (_model == null) return;
        StopRotation();
        _model.SetWalking(false);
        _yaw = _model.Yaw.Angle;
        _pitch = _model.Pitch.Angle;
        _model = null;
        _figure.Content = null;
    }

    protected override void Pause()
    {
        TilePulse.RateChanged -= UpdateMotion;
        Home.Session.PropertyChanged -= AccountChanged;
        if (_account != null) _account.PropertyChanged -= AppearanceChanged;
        _account = null;
        _skin = _cape = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        ClearModel();
    }
}
