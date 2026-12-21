using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Presentation.Controls;

namespace FocusMinecraftLauncher.Features.Home.Views;

public partial class CustomHomeView
{
    private readonly TranslateTransform _offset = new();
    private readonly RotateTransform _tilt = new();
    private Border? _ghost;
    private long _nextSwing;
    private int _direction;

    // 虚影直接引用磁贴内容，编辑把手不随鼠标重复出现，图片和 GIF 不会额外解码。
    private void FollowPointer(ContentControl frame, Vector delta)
    {
        if (_ghost == null)
        {
            if (frame.Template.FindName("Face", frame) is not Grid face || face.ActualWidth <= 0 || face.ActualHeight <= 0) return;
            // 紧凑磁贴在网格内有居中偏移。只在定位时使用该偏移，取图始终覆盖整个 Face。
            var corner = face.TranslatePoint(new Point(), DragLayer);
            var brush = new VisualBrush(face)
            {
                AutoLayoutContent = false,
                ViewboxUnits = BrushMappingMode.RelativeToBoundingBox,
                Viewbox = new Rect(0, 0, 1, 1),
                Stretch = Stretch.Fill
            };
            // 只缓存随指针变换的虚影，限制大组件在高 DPI 屏幕上的缓存尺寸。
            var dpi = VisualTreeHelper.GetDpi(face);
            var extent = Math.Max(face.ActualWidth * dpi.DpiScaleX, face.ActualHeight * dpi.DpiScaleY);
            _ghost = new Border
            {
                CacheMode = new BitmapCache { RenderAtScale = Math.Min(CanvasScale.ScaleX, 1536 / extent) },
                Width = face.ActualWidth, Height = face.ActualHeight, Background = brush, Opacity = .84,
                RenderTransformOrigin = new Point(.5, .5),
                RenderTransform = new TransformGroup { Children = { _tilt, _offset } }
            };
            Canvas.SetLeft(_ghost, corner.X);
            Canvas.SetTop(_ghost, corner.Y);
            DragLayer.Children.Add(_ghost);
            if (UiMotion.Allowed(this)) _ghost.BeginAnimation(OpacityProperty, UiMotion.Tween(.35, .84, UiMotion.Hover));
            if (!_copyDrag) frame.Opacity = .28;
            _direction = delta.X < 0 ? -1 : 1;
            _nextSwing = 0;
        }
        _offset.X = delta.X;
        _offset.Y = delta.Y;

        // 仅在移动时轻摆，停手后自行回正。宽磁贴减小角度，限制两端摆幅。
        if (!UiMotion.Allowed(this))
        {
            _tilt.BeginAnimation(RotateTransform.AngleProperty, null);
            return;
        }
        long now = Environment.TickCount64;
        if (now < _nextSwing) return;
        _nextSwing = now + 145;
        var angle = _direction * Math.Min(2.6, 1050 / _ghost.Width);
        _direction *= -1;
        _tilt.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimationUsingKeyFrames
        {
            FillBehavior = FillBehavior.Stop,
            KeyFrames =
            {
                new LinearDoubleKeyFrame(_tilt.Angle, TimeSpan.Zero),
                new EasingDoubleKeyFrame(angle, TimeSpan.FromMilliseconds(110), UiMotion.Arrival),
                new EasingDoubleKeyFrame(-angle * .35, TimeSpan.FromMilliseconds(240), UiMotion.Arrival),
                new EasingDoubleKeyFrame(0, TimeSpan.FromMilliseconds(350), UiMotion.Arrival)
            }
        });
    }

    private void RemoveGhost()
    {
        if (_ghost == null) return;
        _tilt.BeginAnimation(RotateTransform.AngleProperty, null);
        _ghost.BeginAnimation(OpacityProperty, null);
        _ghost.CacheMode = null;
        _ghost.Background = null;
        _ghost.RenderTransform = Transform.Identity;
        DragLayer.Children.Clear();
        _ghost = null;
        _offset.X = _offset.Y = 0;
    }

    // 先按网格提交位置，再用渲染变换衔接虚影与落点，不在动画帧中重新排版。
    private void Settle(ContentControl frame, HomeTile before, HomeTile after, Vector delta = default, double angle = 0)
    {
        if (!IsVisible || !UiMotion.Allowed(this) || before.W != after.W || before.H != after.H) return;
        var x = delta.X + (before.X - after.X) * Board.ActualWidth / HomeTileLayout.Columns;
        var y = delta.Y + (before.Y - after.Y) * Board.ActualHeight / HomeTileLayout.Rows;
        if (Math.Abs(x) + Math.Abs(y) < .1 && Math.Abs(angle) < .1) return;
        var shift = new TranslateTransform();
        var turn = new RotateTransform();
        frame.RenderTransformOrigin = new Point(.5, .5);
        frame.RenderTransform = new TransformGroup { Children = { turn, shift } };
        shift.BeginAnimation(TranslateTransform.XProperty, UiMotion.Tween(x, 0, UiMotion.Release));
        shift.BeginAnimation(TranslateTransform.YProperty, UiMotion.Tween(y, 0, UiMotion.Release));
        turn.BeginAnimation(RotateTransform.AngleProperty, UiMotion.Tween(angle, 0, UiMotion.Release));
        frame.BeginAnimation(OpacityProperty, UiMotion.Tween(.75, 1, UiMotion.Release));
    }
}
