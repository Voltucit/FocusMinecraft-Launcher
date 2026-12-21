using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using FocusMinecraftLauncher.Presentation.Controls;

namespace FocusMinecraftLauncher.Features.ExtraPages.Views;

/// <summary>仅展示启动前的淡入下滑和淡出，不模拟业务进度或额外等待。</summary>
public partial class StartupWindow : Window
{
    internal event EventHandler? Completed;

    public StartupWindow()
    {
        InitializeComponent();

        if (SystemParameters.HighContrast)
        {
            StartupSurface.Background = SystemColors.WindowBrush;
            ProductName.Foreground = SystemColors.WindowTextBrush;
        }

        ContentRendered += FirstFrameRendered;
    }

    /// <summary>在 250ms 内同步淡入并下滑 6 DIP，以减速曲线自然落位。</summary>
    private void FirstFrameRendered(object? sender, EventArgs e)
    {
        ContentRendered -= FirstFrameRendered;
        Opacity = 1;
        var entrance = UiMotion.Tween(0, 1, UiMotion.Enter);
        var slide = UiMotion.Tween(-6, 0, UiMotion.Enter);
        EntranceOffset.BeginAnimation(TranslateTransform.YProperty, slide);
        entrance.Completed += (_, _) => FadeOut();
        BeginAnimation(OpacityProperty, entrance);
    }

    /// <summary>淡入下滑结束后直接淡出，完成时通知应用显示主窗口。</summary>
    private void FadeOut()
    {
        if (!IsVisible) return;

        Opacity = 0;
        var exit = UiMotion.Tween(1, 0, UiMotion.Exit, exiting: true);
        exit.Completed += (_, _) =>
        {
            if (!IsVisible) return;
            Completed?.Invoke(this, EventArgs.Empty);
            Close();
        };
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
        BeginAnimation(OpacityProperty, null);
        EntranceOffset.BeginAnimation(TranslateTransform.YProperty, null);
        base.OnClosed(e);
    }
}
