using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FocusMinecraftLauncher.Presentation.Controls;

/// <summary>只过渡模板背景，不改变文字、焦点框或命中范围。保留主题画刷，单独创建过渡画刷。</summary>
public sealed class StateBorder : Border
{
    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill), typeof(Brush), typeof(StateBorder), new PropertyMetadata(null,
            (sender, _) => ((StateBorder)sender).ChangeFill()));

    public Brush? Fill { get => (Brush?)GetValue(FillProperty); set => SetValue(FillProperty, value); }

    public StateBorder()
    {
        // 虚拟化列表复用容器时，上一行的选中颜色不能留到下一行。
        DataContextChanged += (_, _) => Background = Fill;
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if ((e.Property == ThemeVisuals.MotionAllowedProperty || e.Property == ThemeVisuals.WindowActiveProperty)
            && e.NewValue is false) Background = Fill;
    }

    private void ChangeFill()
    {
        if (!IsLoaded || !IsVisible || !IsEnabled || !UiMotion.Allowed(this) || SystemParameters.HighContrast ||
            Background is not SolidColorBrush { Opacity: 1 } current ||
            Fill is not SolidColorBrush { Opacity: 1 } next || current.Color == next.Color)
        {
            Background = Fill;
            return;
        }

        var from = current.Color;
        var to = next.Color;
        // Transparent 默认带白色分量，直接插值会在深色主题中闪白。
        if (from.A == 0) from = Color.FromArgb(0, to.R, to.G, to.B);
        if (to.A == 0) to = Color.FromArgb(0, from.R, from.G, from.B);
        var ms = TemplatedParent is ButtonBase { IsPressed: true } ? UiMotion.Press :
            to.A == 0 ? UiMotion.Release : UiMotion.Hover;
        var brush = new SolidColorBrush(to);
        var transition = new ColorAnimation(from, to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = UiMotion.Arrival, FillBehavior = FillBehavior.Stop
        };
        transition.Completed += (_, _) => { if (ReferenceEquals(Background, brush)) Background = Fill; };
        brush.BeginAnimation(SolidColorBrush.ColorProperty, transition);
        Background = brush;
    }
}

/// <summary>滚动条、导航和标签指示条共用的透明度过渡。</summary>
public sealed class FadeBorder : Border
{
    public static readonly DependencyProperty TargetOpacityProperty = DependencyProperty.Register(
        nameof(TargetOpacity), typeof(double), typeof(FadeBorder),
        new PropertyMetadata(1d, (sender, _) => ((FadeBorder)sender).Transition()));

    public double TargetOpacity { get => (double)GetValue(TargetOpacityProperty); set => SetValue(TargetOpacityProperty, value); }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if ((e.Property == ThemeVisuals.MotionAllowedProperty || e.Property == ThemeVisuals.WindowActiveProperty) && e.NewValue is false) Transition();
    }

    private void Transition()
    {
        var animate = IsLoaded && IsVisible && UiMotion.Allowed(this);
        if (TemplatedParent is TabItem)
        {
            if (RenderTransform == Transform.Identity)
            {
                RenderTransformOrigin = new Point(.5, .5);
                RenderTransform = new ScaleTransform();
            }
            if (RenderTransform is ScaleTransform { IsFrozen: false } line)
                UiMotion.Move(line, ScaleTransform.ScaleXProperty, TargetOpacity > 0 ? 1 : .35,
                    animate ? UiMotion.Release : 0);
        }
        UiMotion.Move(this, OpacityProperty, TargetOpacity, !animate ? 0 :
            TargetOpacity > Opacity ? UiMotion.Hover : UiMotion.Release);
    }
}
