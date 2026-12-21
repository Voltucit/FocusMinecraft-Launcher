using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using FocusMinecraftLauncher.Presentation.Controls;

namespace FocusMinecraftLauncher.Features.Home.Views;

public partial class CustomHomeView
{
    public static readonly DependencyProperty ShowChromeProperty = DependencyProperty.Register(
        nameof(ShowChrome),typeof(bool),typeof(CustomHomeView),new PropertyMetadata(false));
    public bool ShowChrome => (bool)GetValue(ShowChromeProperty);

    private bool _previewing, _holdingSpace;
    private Window? _previewWindow;
    private Visibility _beforeEditor, _beforeSidebar;
    private double _zoomLevel = 1;
    private static readonly double[] ZoomSteps = [.25,.5,.75,1,1.25,1.5,2,2.5,3];

    private void SetGridActive(bool active)
    {
        active &= IsEditing && !_previewing;
        UiMotion.Move(Slots, OpacityProperty, active ? 1 : 0, UiMotion.Allowed(this) ? 145 : 0, !active);
    }

    private void AddEditorOptions(ContextMenu menu)
    {
        Option(menu,"外观预设…",() =>
        {
            var choices = NewMenu();
            foreach (var look in TileRegistry.Looks)
                Option(choices, look, () =>
                {
                    foreach (var frame in Frames)
                        if (frame.Tag is Models.HomeTile t && _selection.Contains(t.Id))
                            UpdateFrame(frame, TileRegistry.ApplyLook(t,look));
                    Checkpoint();
                });
            if (menu.PlacementTarget is FrameworkElement button) ShowMenu(button,choices);
        },Selected.Length > 0);
        Option(menu,"组件性能", OpenPerformance);
    }

    private void ChooseLook(object sender, RoutedEventArgs args)
    {
        if (_draft == null) return;
        var menu = NewMenu();
        foreach (var look in TileRegistry.Looks)
            Option(menu,look,() => { if (_draft != null) EditDraft(TileRegistry.ApplyLook(_draft,look)); });
        ShowMenu((FrameworkElement)sender,menu);
    }

    private void TogglePreview(object sender, RoutedEventArgs e)
    {
        if (_previewing) EndPreview();
        else BeginPreview(false);
    }

    private void BeginPreview(bool space)
    {
        if (!IsEditing || _previewing || _saving || _drag != null || _boxStart.HasValue) return;
        if (_previewTimer.IsEnabled) RefreshSample();
        _previewing = true;
        _holdingSpace = space;
        _beforeSidebar = SidePanel.Visibility;
        _beforeEditor = Editor.Visibility;
        _previewWindow = Window.GetWindow(this);
        if (_previewWindow != null) _previewWindow.Deactivated += PreviewWindowDeactivated;
        Board.Focus();
        Board.IsHitTestVisible = false;
        SetValue(ShowChromeProperty,false);
        foreach (var frame in Frames) Position(frame,(Models.HomeTile)frame.Tag);
        PositionPreview();
        Editor.Visibility = SidePanel.Visibility = Visibility.Collapsed;
        BackToEdit.Visibility = space ? Visibility.Collapsed : Visibility.Visible;
        SetGridActive(false);
        SizeWorkspace();
    }

    private void PreviewWindowDeactivated(object? sender, EventArgs e) => EndPreview();

    private void EndPreview()
    {
        if (!_previewing) return;
        if (_previewWindow != null) _previewWindow.Deactivated -= PreviewWindowDeactivated;
        _previewWindow = null;
        _previewing = _holdingSpace = false;
        SetValue(ShowChromeProperty,IsEditing);
        foreach (var frame in Frames) Position(frame,(Models.HomeTile)frame.Tag);
        PositionPreview();
        Board.IsHitTestVisible = true;
        BackToEdit.Visibility = Visibility.Collapsed;
        SidePanel.Visibility = _beforeSidebar;
        Editor.Visibility = _beforeEditor;
        SizeWorkspace();
        if (IsVisible) Board.Focus();
    }

    private void CanvasKeyUp(object sender, KeyEventArgs e)
    {
        if (_holdingSpace && e.Key == Key.Space) { EndPreview(); e.Handled = true; }
    }

    private bool HandleCanvasShortcut(KeyEventArgs e)
    {
        if (_previewing)
        {
            if (e.Key == Key.Escape) EndPreview();
            return e.Handled = true;
        }
        if (e.Key != Key.Space || Keyboard.Modifiers != ModifierKeys.None ||
            Keyboard.FocusedElement is TextBoxBase or ComboBox or Slider or ComboBoxItem or PasswordBox ||
            Editor.IsKeyboardFocusWithin || LibraryHost.IsKeyboardFocusWithin || _drag != null) return false;
        if (!e.IsRepeat) BeginPreview(true);
        return e.Handled = true;
    }

    private void CanvasWheel(object sender, MouseWheelEventArgs e)
    {
        if (!IsEditing || _previewing || !ControlHeld || !TileScroll.IsMouseOver || e.Delta == 0 || _drag != null) return;
        e.Handled = true;
        var index = Array.IndexOf(ZoomSteps,_zoomLevel);
        var next = ZoomSteps[Math.Clamp(index+Math.Sign(e.Delta),0,ZoomSteps.Length-1)];
        if (next == _zoomLevel) return;
        var point = e.GetPosition(Workspace);
        var viewport = e.GetPosition(TileScroll);
        ZoomTo(next);
        TileScroll.ScrollToHorizontalOffset(Math.Max(0,point.X * CanvasScale.ScaleX - viewport.X));
        TileScroll.ScrollToVerticalOffset(Math.Max(0,point.Y * CanvasScale.ScaleY - viewport.Y));
    }

    private void ChooseZoom(object sender, RoutedEventArgs e)
    {
        var menu = NewMenu();
        foreach (var zoom in ZoomSteps)
            Option(menu,zoom == 1 ? "100%  适应画布" : $"{zoom*100:0}%",()=>ZoomTo(zoom),selected:zoom==_zoomLevel);
        ShowMenu(ZoomButton,menu);
    }

    private void ZoomTo(double zoom)
    {
        _zoomLevel = zoom;
        SizeWorkspace();
    }

    // 先按模拟尺寸布局，让各组件响应实际可用宽高。缩放仅影响编辑器视图。
    private void SizeWorkspace()
    {
        if (TileScroll == null || CanvasScale == null || TileScroll.ViewportWidth < 1 || TileScroll.ViewportHeight < 1) return;
        double width = TileScroll.ViewportWidth, height = TileScroll.ViewportHeight;
        bool simulate = IsEditing && _screenWidth > 0;
        double w = simulate ? _screenWidth : Math.Max(IsEditing ? 420 : 1,width);
        double h = simulate ? _screenHeight : Math.Max(height,340);
        Workspace.Width = w;
        Workspace.Height = h;
        double fit = simulate ? Math.Min(width/w,height/h) : 1;
        CanvasScale.ScaleX = CanvasScale.ScaleY = fit * (ShowChrome ? _zoomLevel : 1);
        ZoomButton.Content = $"{_zoomLevel*100:0}%";
    }
}
