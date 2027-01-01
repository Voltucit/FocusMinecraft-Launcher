using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Features.Home.ViewModels;
using FocusMinecraftLauncher.Presentation.Controls;

namespace FocusMinecraftLauncher.Features.Home.Views;

public partial class CustomHomeView : UserControl
{
    public static readonly DependencyProperty IsEditingProperty = DependencyProperty.Register(
        nameof(IsEditing), typeof(bool), typeof(CustomHomeView), new PropertyMetadata(false));

    public bool IsEditing
    {
        get => (bool)GetValue(IsEditingProperty);
        private set
        {
            SetValue(IsEditingProperty, value);
            SetValue(ShowChromeProperty, value && !_previewing);
        }
    }

    private const string Instructions = "单击编辑，拖动空白处框选，Ctrl 多选，按住 Alt 自由移动";
    private HomeViewModel Home => (HomeViewModel)DataContext;
    private readonly List<ContentControl> Frames = [];
    private HomeTile[] Tiles => Frames.Select(frame => (HomeTile)frame.Tag).ToArray();
    private ContentControl? _editingFrame;
    private HomeTile? _draft;
    private bool _saving, _editOnLoad;
    private HomeLayoutPlan? _pendingImport;
    private int _density = 1;
    private double UnitX => Board.ActualWidth / HomeTileLayout.Columns;
    private double UnitY => Board.ActualHeight / HomeTileLayout.Rows;

    private HomeTileLibrary Library
    {
        get
        {
            if (LibraryHost.Content is HomeTileLibrary existing) return existing;
            var library = new HomeTileLibrary();
            library.AddRequested += AddTile;
            LibraryHost.Content = library;
            return library;
        }
    }

    public CustomHomeView()
    {
        InitializeComponent();
        Board.DragLeave += (_, _) => SetGridActive(false);
        LayoutArea.SizeChanged += (_, _) => Editor.MaxWidth = Math.Max(316, LayoutArea.ActualWidth - 320);
        Editor.IsVisibleChanged += (_, _) => { if (Editor.IsVisible) ClosePanels(); };
        _draftTimer.Tick += SaveDraft;
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is false) EndPreview();
            else QueueViewportCheck();
        };
        TileScroll.ScrollChanged += (_, e) =>
        {
            if (e.OriginalSource != TileScroll) return;
            if (e.ViewportWidthChange != 0 || e.ViewportHeightChange != 0) SizeWorkspace();
            QueueViewportCheck();
        };
    }

    // 滚动和缩放可能在同一轮布局中连续触发。布局完成后统一判断，包含编辑器缩放和部分可见的组件。
    private bool _viewportQueued;
    private void QueueViewportCheck()
    {
        if (_viewportQueued || !IsLoaded) return;
        _viewportQueued = true;
        Dispatcher.InvokeAsync(() =>
        {
            _viewportQueued = false;
            if (!IsLoaded || !TileScroll.IsVisible) return;
            var viewport = new Rect(0, 0, TileScroll.ViewportWidth, TileScroll.ViewportHeight);
            foreach (var frame in Frames)
            {
                if (!frame.IsDescendantOf(TileScroll)) continue;
                var bounds = frame.TransformToAncestor(TileScroll).TransformBounds(new Rect(frame.RenderSize));
                TileWidget.SetViewportActive(frame, bounds.IntersectsWith(viewport));
            }
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is not HomeViewModel vm) return;
        vm.Session.PropertyChanged -= LayoutChanged;
        vm.Session.PropertyChanged += LayoutChanged;
        try { LoadWorkspace(); QueueViewportCheck(); }
        catch (Exception error) { vm.FallbackHome(error); }
    }

    private void LoadWorkspace()
    {
        if (IsEditing && !Home.Session.HomeEditorActive && !_saving)
        {
            // 离开主页时已保存草稿。若随后切换了布局，丢弃缓存的编辑视图，保留磁盘草稿。
            DiscardEditor();
            _history.Clear();
            LeaveEdit();
        }
        SizeWorkspace();
        if (!IsEditing && !_editOnLoad && Board.ActualWidth > 0) ShowSavedPlan();
        if (_editOnLoad)
        {
            _editOnLoad = false;
            var imported = _pendingImport;
            _pendingImport = null;
            RequestEdit(imported);
        }
    }

    private void LayoutChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (IsEditing || e.PropertyName is not ("HomeTiles" or "AutomaticHomePlan")) return;
        QueueBoardLayout(false);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _boardLayout?.Abort();
        _boardLayout = null;
        _boardResized = false;
        if (DataContext is HomeViewModel vm) vm.Session.PropertyChanged -= LayoutChanged;
        EndPreview();
        FinishInlineText(true);
        CancelCanvasDrag();
        if (_draftTimer.IsEnabled) SaveDraft(null, EventArgs.Empty);
    }

    private DispatcherOperation? _boardLayout;
    private bool _boardResized;
    private void BoardResized(object sender, SizeChangedEventArgs e) => QueueBoardLayout(true);

    private void QueueBoardLayout(bool resized)
    {
        _boardResized |= resized;
        _boardLayout ??= Dispatcher.InvokeAsync(ApplyBoardLayout, DispatcherPriority.Render);
    }

    private void ApplyBoardLayout()
    {
        _boardLayout = null;
        var resized = _boardResized;
        _boardResized = false;
        if (!IsLoaded || DataContext is not HomeViewModel) return;
        try
        {
            // 切换响应式布局时 Render 已为所有磁贴定位。
            var rendered = !IsEditing && !_editOnLoad && ShowSavedPlan();
            if (!resized) return;
            if (!rendered)
                for (var i = 0; i < Frames.Count; i++) Position(Frames[i], (HomeTile)Frames[i].Tag, i);
            PositionPreview();
        }
        catch (Exception error) { Home.FallbackHome(error); }
    }

    private Rect Bounds(HomeTile t) => new(t.X*UnitX, t.Y*UnitY, t.W*UnitX, t.H*UnitY);

    private void Position(FrameworkElement element, HomeTile tile, int? frameIndex = null)
    {
        var rect = Bounds(tile);
        string anchor = tile.Get("anchor","跟随网格");
        // 保持小窗口的相对位置。大窗口中，固定大小的组件贴在所属网格的指定边缘。
        if (anchor != "跟随网格" && tile.Num("pixelW") <= 0 && tile.Num("pixelH") <= 0)
        {
            double w = Math.Min(rect.Width,tile.W * 180), h = Math.Min(rect.Height,tile.H * 124);
            double fx = anchor.Contains('左') ? 0 : anchor.Contains('右') ? 1 : .5;
            double fy = anchor.Contains('上') || anchor == "顶部" ? 0 : anchor.Contains('下') || anchor == "底部" ? 1 : .5;
            rect = new(rect.X + (rect.Width-w)*fx,rect.Y + (rect.Height-h)*fy,w,h);
        }
        double margin = Math.Min(tile.Num("margin",6,0,40), Math.Max(0,(Math.Min(rect.Width,rect.Height)-32)/2));
        var inset = new Rect(rect.X + margin, rect.Y + margin, rect.Width - 2*margin, rect.Height - 2*margin);
        PositionResponsive(element,tile,ref inset);
        element.Width = inset.Width;
        element.Height = inset.Height;
        Canvas.SetLeft(element,inset.Left);
        Canvas.SetTop(element,inset.Top);
        if (element is ContentControl item)
        {
            int index = frameIndex ?? (item == Sample
                ? (_editingFrame == null ? Frames.Count : Frames.IndexOf(_editingFrame))
                : Frames.IndexOf(item));
            SetFrameLayer(item,index);
            if (item != Sample) QueueViewportCheck();
        }
        element.IsHitTestVisible = element != Sample && (IsEditing || tile.Flag("visible",true) && tile.Flag("mouse",true));
        if (IsEditing && element is ContentControl frame && frame.IsLoaded) FitHandles(frame);
    }

    // 同层按布局中的顺序绘制，撤销删除或切换方案后仍保持相同的覆盖关系。
    private static void SetFrameLayer(ContentControl frame, int index) =>
        Panel.SetZIndex(frame, ((HomeTile)frame.Tag).Int("layer",0,-100,100) * (HomeTileLayout.Limit + 1) + index);

    private static void FitHandles(ContentControl frame)
    {
        if (frame.Template?.FindName("FrameButtons",frame) is Border tools)
            tools.Visibility = frame.Width >= 100 && frame.Height >= 54 ? Visibility.Visible : Visibility.Collapsed;
        if (frame.Template?.FindName("Grips",frame) is Grid grips)
        {
            var tile = (HomeTile)frame.Tag;
            grips.Visibility = tile.Flag("lockSize") ? Visibility.Collapsed : Visibility.Visible;
            foreach (Thumb handle in grips.Children)
            {
                bool tiny = frame.Width < 52 || frame.Height < 52;
                handle.Visibility = tiny && handle.Name != "ResizeHandle" ? Visibility.Collapsed : Visibility.Visible;
                handle.Width = handle.Height = tiny ? Math.Clamp(Math.Min(frame.Width,frame.Height)*.4,8,15) : 16;
            }
        }
    }

    private static void ReleaseFrame(ContentControl frame)
    {
        if (frame.Content is IDisposable item) item.Dispose();
        frame.Content = null;
    }

    private void Detach(ContentControl frame)
    {
        ReleaseFrame(frame);
        Board.Children.Remove(frame);
        int removed = Frames.IndexOf(frame);
        Frames.RemoveAt(removed);
        for (int i = removed; i < Frames.Count; i++) SetFrameLayer(Frames[i], i);
        _selection.Remove(((HomeTile)frame.Tag).Id);
        _createMs.Remove(((HomeTile)frame.Tag).Id);
    }

    // 同一实例只更新配置。历史回退或删除时，准确释放不再使用的项。
    private void Render(IEnumerable<HomeTile> tiles)
    {
        var desired = tiles.ToArray();
        var map = Frames.ToDictionary(f => ((HomeTile)f.Tag).Id);
        var order = new List<ContentControl>(desired.Length);
        foreach (var t in desired)
        {
            if (map.Remove(t.Id, out var frame)) UpdateFrame(frame,t);
            else frame = AddFrame(t);
            order.Add(frame);
        }
        foreach (var stale in map.Values) Detach(stale);
        Frames.Clear();
        Frames.AddRange(order);
        for (int i = 0; i < Frames.Count; i++) SetFrameLayer(Frames[i], i);
        RefreshSelection();
    }

    private void UpdateFrame(ContentControl frame, HomeTile tile)
    {
        if (tile.Radius == null) frame.Resources.Remove("CardCornerRadius");
        else frame.Resources["CardCornerRadius"] = new CornerRadius(tile.Radius.Value);
        frame.Tag = tile;
        bool preview = IsEditing || frame == Sample;
        if (frame.Content is not TileSurface surface || !surface.TryUpdate(tile,preview))
        {
            ReleaseFrame(frame);
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            frame.Content = TileSurface.Create(new(tile,Home,preview));
            if (frame != Sample) _createMs[tile.Id] = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        if (frame != Sample) Position(frame,tile);
    }

    private ContentControl AddFrame(HomeTile tile)
    {
        var frame = new ContentControl { Focusable = false, Template = (ControlTemplate)FindResource("TileFrame") };
        TileWidget.SetViewportActive(frame, false);
        frame.Loaded += (_,_) =>
        {
            if (IsEditing) FitHandles(frame);
            QueueViewportCheck();
        };
        Frames.Add(frame);
        UpdateFrame(frame,tile);
        Board.Children.Add(frame);
        return frame;
    }

    internal void RequestEdit(HomeLayoutPlan? imported = null)
    {
        if (!IsLoaded)
        {
            _editOnLoad = true;
            _pendingImport = imported ?? _pendingImport;
            return;
        }
        if (_saving) { EditHint.Text = "正在处理布局，请稍后再试"; return; }
        if (!IsEditing)
        {
            IsEditing = true;
            Home.Session.HomeEditorActive = true;
            Workspace.MinWidth = 420;
            RestoreResponsive(SavedResponsive);
            SetDensity(Home.Session.HomeGridDensity);
            Render(Home.Session.HomeTiles);
            EditHint.Text = Instructions;
            BeginHistory();
            SetGridActive(false);
            SizeWorkspace();
            AddButton.Focus();
        }
        if (imported != null && FinishEditor())
        {
            if (Home.Session.HomeLayout != HomeLayout.Custom) Home.PreviewCustomHome = true;
            ClosePanels();
            PreviewImport(imported);
        }
    }

    private async void SaveLayout(object sender, RoutedEventArgs e)
    {
        if (_saving || !FinishEditor()) return;
        _saving = true;
        LayoutArea.IsEnabled = false;
        try
        {
            var previous = new LayoutState(Home.Session.HomeTiles.ToArray(), Home.Session.HomeGridDensity,SavedResponsive);
            var plan = EditedPlan();
            if (!await Home.Session.SaveHomePlanAsync(plan))
            {
                EditHint.Text = Home.Session.NotifyResult("保存失败，草稿已保留，请检查配置目录权限。", true);
                return;
            }
            if (Home.PreviewCustomHome) Home.Session.HomeLayout = HomeLayout.Custom;
            if (plan.Skin != null) await Home.Session.ApplySkinAppearanceAsync(plan.Skin);
            EndHistory(previous);
            LeaveEdit();
            Home.Session.NotifyTask("已保存主页布局。", false);
        }
        catch (Exception) { EditHint.Text = Home.Session.NotifyResult("无法保存布局，请检查配置文件。", true); }
        finally
        {
            LayoutArea.IsEnabled = true;
            _saving = false;
            if (IsEditing) QueueDraft();
        }
        TileScroll.Focus();
    }

    private void CancelEdit(object? sender, RoutedEventArgs e)
    {
        if (_saving) return;
        DiscardEditor();
        EndHistory(null);
        LeaveEdit();
        TileScroll.Focus();
    }

    private void LeaveEdit()
    {
        EndPreview();
        FinishInlineText(false);
        CancelCanvasDrag();
        SetGridActive(false);
        ClosePanels();
        IsEditing = false;
        Home.Session.HomeEditorActive = false;
        Workspace.MinWidth = 0;
        _selection.Clear();
        Home.PreviewCustomHome = false;
        _zoomLevel = 1;
        _responsive = null;
        Simulate(Standard,false);
        if (!_editOnLoad && Home.Session.HomeLayout == HomeLayout.Custom && Home.Session.HomeLayoutReadError is { } error)
            Home.FallbackHome(error);
        else ShowSavedPlan(true);
    }

    private void ApplyLayout(HomeTile[] tiles, int density)
    {
        _selection.Clear();
        SetDensity(density);
        Render(tiles);
        Checkpoint();
    }

    private void ResizeInspector(object sender, DragDeltaEventArgs e) =>
        Editor.Width = Math.Clamp(Editor.ActualWidth - e.HorizontalChange, Editor.MinWidth, Editor.MaxWidth);

    private void ClosePanels()
    {
        SidePanel.Visibility = LibraryHost.Visibility = Layers.Visibility = Visibility.Collapsed;
        LayerList.Children.Clear();
    }

    private void CloseSide(object sender, RoutedEventArgs e) => ClosePanels();
    private void OpenAddMenu(object sender, RoutedEventArgs e) => TogglePanel(false);
    private void OpenLayers(object sender, RoutedEventArgs e) => TogglePanel(true);

    private void TogglePanel(bool layers)
    {
        if (!FinishEditor()) return;
        bool close = layers ? Layers.IsVisible : LibraryHost.IsVisible;
        ClosePanels();
        if (close) return;
        SidePanel.Visibility = Visibility.Visible;
        PanelTitle.Text = layers ? "图层" : "组件库";
        if (layers) { Layers.Visibility = Visibility.Visible; RefreshLayers(); }
        else
        {
            _ = Library;
            LibraryHost.Visibility = Visibility.Visible;
        }
        UiMotion.Arrive(SidePanel);
    }

    private void SetDensity(int density)
    {
        _density = density is 2 or 4 ? density : 1;
        GridButton.Content = $"{6*_density} × {5*_density}";
        Slots.Density = _density;
        Slots.InvalidateVisual();
    }

    private void ChooseDensity(object sender, RoutedEventArgs e)
    {
        if (!FinishEditor()) return;
        var menu = NewMenu();
        foreach (int scale in new[] {1,2,4})
            Option(menu,$"{6*scale} × {5*scale}",() =>
            {
                SetDensity(scale);
                Checkpoint();
                EditHint.Text = "磁贴保持原位，移动或调整尺寸时按新网格吸附";
            },selected:scale==_density);
        ShowMenu(GridButton,menu);
    }

    private static HomeTileKind? DragKind(DragEventArgs e) =>
        e.Data.GetDataPresent(HomeTileLibrary.DragFormat,false) &&
        e.Data.GetData(HomeTileLibrary.DragFormat,false) is string id &&
        Enum.TryParse<HomeTileKind>(id,out var kind) && TileRegistry.Get(kind).Kind != HomeTileKind.Unknown ? kind : null;

    private void LibraryOver(object sender, DragEventArgs e)
    {
        if (!IsEditing || DragKind(e) == null) return;
        SetGridActive(true);
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void LibraryDrop(object sender, DragEventArgs e)
    {
        SetGridActive(false);
        if (!IsEditing || _saving || UnitX <= 0 || UnitY <= 0 || DragKind(e) is not { } kind) return;
        var p = e.GetPosition(Board);
        var template = TileRegistry.Get(kind).Create().OnGrid(_density);
        var tile = template.Place(p.X/UnitX-template.W/2,p.Y/UnitY-template.H/2,template.W,template.H);
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (HomeTileLayout.Flatten(Tiles).Count() >= HomeTileLayout.Limit) { EditHint.Text = "已达到组件数量上限"; return; }
        if (Tiles.Any(tile.Intersects)) { EditHint.Text = "落点已占用，请拖到空白位置"; return; }
        AddFrame(tile);
        Library.RecordUse(tile.Kind);
        SelectOnly(tile.Id);
        Checkpoint();
        EditHint.Text = "已添加" + tile.Title;
        e.Effects = DragDropEffects.Copy;
    }

    private void AddTile(HomeTile template)
    {
        if (!IsEditing || _saving || !FinishEditor()) return;
        var tile = HomeTileLayout.FindSpace(Tiles,template.OnGrid(_density));
        if (tile == null || HomeTileLayout.Flatten(Tiles).Count() >= HomeTileLayout.Limit)
        {
            EditHint.Text = "布局空间不足，请缩小磁贴或使用容器";
            return;
        }
        ClosePanels();
        EditHint.Text = Instructions;
        OpenEditor(null,tile);
    }

    private void RemoveTile(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { TemplatedParent: ContentControl frame } && FinishEditor())
        {
            Detach(frame);
            Checkpoint();
            AddButton.Focus();
        }
    }

    private void EditTile(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { TemplatedParent: ContentControl frame }) Inspect(frame);
    }

    private void Inspect(ContentControl frame)
    {
        if (_editingFrame == frame || !FinishEditor()) return;
        ClosePanels();
        var tile = ((HomeTile)frame.Tag).OnGrid(_density);
        SelectOnly(tile.Id);
        OpenEditor(frame,tile);
    }
}
