using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FocusMinecraftLauncher.Presentation.Controls;
using FocusMinecraftLauncher.Preview;
using SkinImage = FocusMinecraftLauncher.Infrastructure.Authentication.OfficialSkinService.SkinImage;

namespace FocusMinecraftLauncher.Features.Accounts.Controls;

/// <summary>账号外观的原生 3D 展示；不承担认证、纹理下载或游戏文件写入。</summary>
public partial class PlayerModelView : UserControl
{
    public static readonly DependencyProperty AccountProperty = DependencyProperty.Register(
        nameof(Account), typeof(PreviewAccount), typeof(PlayerModelView), new PropertyMetadata(null, AccountChanged));
    public PreviewAccount? Account { get => (PreviewAccount?)GetValue(AccountProperty); set => SetValue(AccountProperty, value); }

    /// <summary>皮肤库试穿与真实账号分开，不向账号发布预览变化。</summary>
    public static readonly DependencyProperty PreviewSkinProperty = DependencyProperty.Register(
        nameof(PreviewSkin), typeof(SkinImage), typeof(PlayerModelView),
        new PropertyMetadata(null, (sender, _) =>
        {
            var view = (PlayerModelView)sender;
            if (view.CompareToggle != null) view.CompareToggle.IsChecked = false;
            view.RefreshModel();
        }));
    public SkinImage? PreviewSkin { get => (SkinImage?)GetValue(PreviewSkinProperty); set => SetValue(PreviewSkinProperty, value); }

    private MinecraftPlayerModel? _model;
    private byte[]? _skin, _cape;
    private bool _slim, _subscribed, _dragging;
    private Point _previous;
    public bool TryOn { get; set; }
    private bool _outer = true;
    private double _zoom = 1;
    private double _yaw = -25, _pitch = 10;

    static PlayerModelView()
    {
        ThemeVisuals.MotionAllowedProperty.OverrideMetadata(typeof(PlayerModelView),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.Inherits, MotionPreferenceChanged));
        ThemeVisuals.WindowActiveProperty.OverrideMetadata(typeof(PlayerModelView),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.Inherits, MotionPreferenceChanged));
    }

    public PlayerModelView() => InitializeComponent();

    private static void AccountChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var view = (PlayerModelView)sender;
        if (view._subscribed)
        {
            if (e.OldValue is PreviewAccount previous) previous.PropertyChanged -= view.AppearanceChanged;
            if (e.NewValue is PreviewAccount current) current.PropertyChanged += view.AppearanceChanged;
        }
        view.ReleaseModel();
        view.RefreshModel();
    }

    private void ViewLoaded(object sender, RoutedEventArgs e)
    {
        if (TryOn)
        {
            StandardTools.Visibility = Visibility.Collapsed;
            TryOnTools.Visibility = Visibility.Visible;
            RotationSurface.ToolTip = "拖动旋转，滚轮缩放，Home 重置";
            System.Windows.Automation.AutomationProperties.SetHelpText(RotationSurface, "方向键调整视角，加减键缩放，Home 重置");
        }
        if (!_subscribed)
        {
            _subscribed = true;
            if (Account != null) Account.PropertyChanged += AppearanceChanged;
            SystemParameters.StaticPropertyChanged += SystemPreferenceChanged;
        }
        RefreshModel();
        UpdateWalking();
    }

    private void ViewUnloaded(object sender, RoutedEventArgs e)
    {
        if (_subscribed)
        {
            if (Account != null) Account.PropertyChanged -= AppearanceChanged;
            SystemParameters.StaticPropertyChanged -= SystemPreferenceChanged;
            _subscribed = false;
        }
        ReleaseModel();
    }

    private void ReleaseModel()
    {
        StopDragging();
        if (_model != null)
        {
            _yaw = _model.Yaw.Angle;
            _pitch = _model.Pitch.Angle;
            _model.SetWalking(false);
            _model = null;
        }
        _skin = _cape = null;
        if (PlayerVisual != null) PlayerVisual.Content = null;
    }

    private void AppearanceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName is nameof(PreviewAccount.SkinPng) or nameof(PreviewAccount.CapePng) or nameof(PreviewAccount.IsSlimSkin))
            RefreshModel();
    }

    private void RefreshModel()
    {
        if (PlayerVisual == null || !IsLoaded || !IsVisible || !ThemeVisuals.GetWindowActive(this)) return;
        if (_model != null) { _yaw = _model.Yaw.Angle; _pitch = _model.Pitch.Angle; }
        CompareToggle.IsEnabled = Account != null && PreviewSkin != null;
        if (!CompareToggle.IsEnabled) CompareToggle.IsChecked = false;
        var preview = CompareToggle.IsChecked == true ? null : PreviewSkin;
        if (Account == null && preview == null)
        {
            ReleaseModel();
            return;
        }
        var skin = preview?.Png ?? Account?.SkinPng;
        var cape = preview != null ? preview.CapePng : Account?.CapePng;
        CapeToggle.IsEnabled = cape != null;
        if (CapeToggle.IsChecked == false) cape = null;
        bool outer = OuterToggle.IsChecked != false;
        var slim = preview?.IsSlim ?? Account?.IsSlimSkin ?? false;
        if (_model != null && ReferenceEquals(_skin, skin) && ReferenceEquals(_cape, cape) && _slim == slim && _outer == outer) return;
        _outer = outer;
        _model?.SetWalking(false);
        _skin = skin; _cape = cape; _slim = slim;
        try { _model = new MinecraftPlayerModel(MinecraftPlayerModel.Prepare(_skin, _slim, _cape, outer)); }
        catch (Exception error) when (error is IOException or InvalidDataException or NotSupportedException or ArgumentException or InvalidOperationException or FileFormatException or System.Runtime.InteropServices.COMException)
        {
            Trace.TraceWarning("玩家模型纹理无法读取：{0}", error.GetType().Name);
            _model = new MinecraftPlayerModel(null, false, null);
        }
        _model.Yaw.Angle = _yaw; _model.Pitch.Angle = _pitch;
        PlayerVisual.Content = _model.Root;
        UpdateWalking();
    }

    private static void MotionPreferenceChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var view = (PlayerModelView)sender;
        if (e.Property == ThemeVisuals.WindowActiveProperty) view.UpdateVisibility();
        else view.UpdateWalking();
    }
    private void SystemPreferenceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation)) Dispatcher.InvokeAsync(UpdateWalking);
    }
    private void ViewVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateVisibility();
    private void UpdateVisibility()
    {
        if (!IsLoaded || !IsVisible || !ThemeVisuals.GetWindowActive(this)) ReleaseModel();
        else RefreshModel();
    }
    private void WalkChanged(object sender, RoutedEventArgs e) => UpdateWalking();
    private void UpdateWalking()
    {
        if (WalkToggle == null || PosePicker == null) return;
        var allowed = ThemeVisuals.GetMotionAllowed(this) && SystemParameters.ClientAreaAnimation;
        WalkToggle.IsEnabled = allowed;
        var pose = TryOn ? (MinecraftPlayerModel.Pose)PosePicker.SelectedIndex :
            WalkToggle.IsChecked == true ? MinecraftPlayerModel.Pose.Walk : MinecraftPlayerModel.Pose.Stand;
        if (pose is MinecraftPlayerModel.Pose.Run or MinecraftPlayerModel.Pose.Walk &&
            (!IsLoaded || !IsVisible || !IsEnabled || !allowed || !ThemeVisuals.GetWindowActive(this)))
            pose = MinecraftPlayerModel.Pose.Stand;
        _model?.SetPose(pose);
    }

    private void LayerChanged(object sender, RoutedEventArgs e) => RefreshModel();
    private void PoseChanged(object sender, SelectionChangedEventArgs e) => UpdateWalking();
    private void AngleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { SelectedIndex: > 0 } picker) return;
        _yaw = (picker.SelectedIndex - 1) * 90;
        _pitch = 0;
        if (_model != null) { _model.Yaw.Angle = _yaw; _model.Pitch.Angle = _pitch; }
    }

    private void ResizeViewport(object sender, SizeChangedEventArgs e) => AdjustZoom(1);
    private void AdjustZoom(double factor)
    {
        _zoom = Math.Clamp(_zoom * factor, .55, 3);
        if (PlayerViewport.ActualHeight > 0)
            PlayerCamera.Width = Math.Max(26, 39 * PlayerViewport.ActualWidth / PlayerViewport.ActualHeight) / _zoom;
    }
    private void ZoomPlayer(object sender, MouseWheelEventArgs e)
    {
        if (!TryOn || _model == null) return;
        AdjustZoom(Math.Pow(1.12, e.Delta / 120d));
        e.Handled = true;
    }
    private void StartRotation(object sender, MouseButtonEventArgs e)
    {
        if (_model == null) return;
        RotationSurface.Focus();
        _previous = e.GetPosition(RotationSurface);
        _dragging = RotationSurface.CaptureMouse();
        e.Handled = true;
    }
    private void RotatePlayer(object sender, MouseEventArgs e)
    {
        if (!_dragging || _model == null) return;
        if (e.LeftButton != MouseButtonState.Pressed) { StopDragging(); return; }
        AnglePicker.SelectedIndex = 0;
        var point = e.GetPosition(RotationSurface);
        _model.Yaw.Angle = (_model.Yaw.Angle + (point.X - _previous.X) * .6) % 360;
        _model.Pitch.Angle = Math.Clamp(_model.Pitch.Angle - (point.Y - _previous.Y) * .4, -45, 45);
        _previous = point; e.Handled = true;
    }
    private void EndRotation(object sender, MouseButtonEventArgs e) { StopDragging(); e.Handled = true; }
    private void RotationCaptureLost(object sender, MouseEventArgs e) { _dragging = false; }
    private void StopDragging()
    {
        _dragging = false;
        if (RotationSurface?.IsMouseCaptured == true) RotationSurface.ReleaseMouseCapture();
    }
    private void ResetView(object sender, RoutedEventArgs e) => ResetAngles();
    private void ResetAngles()
    {
        if (_model == null) return;
        AnglePicker.SelectedIndex = 0;
        _model.Yaw.Angle = -25; _model.Pitch.Angle = 10;
        _zoom = 1; AdjustZoom(1);
    }
    private void RotationKeyDown(object sender, KeyEventArgs e)
    {
        if (_model == null) return;
        switch (e.Key)
        {
            case Key.Left: _model.Yaw.Angle = (_model.Yaw.Angle - 15) % 360; break;
            case Key.Right: _model.Yaw.Angle = (_model.Yaw.Angle + 15) % 360; break;
            case Key.Up: _model.Pitch.Angle = Math.Clamp(_model.Pitch.Angle + 5, -45, 45); break;
            case Key.Down: _model.Pitch.Angle = Math.Clamp(_model.Pitch.Angle - 5, -45, 45); break;
            case Key.Add or Key.OemPlus when TryOn: AdjustZoom(1.12); break;
            case Key.Subtract or Key.OemMinus when TryOn: AdjustZoom(1 / 1.12); break;
            case Key.Home: ResetAngles(); break;
            default: return;
        }
        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down) AnglePicker.SelectedIndex = 0;
        e.Handled = true;
    }
}
