using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Presentation.Dialogs;

namespace FocusMinecraftLauncher.Features.Home.Views;

public partial class CustomHomeView
{
    private readonly HashSet<Guid> _selection = [];
    private readonly Dictionary<Guid,double> _createMs = [];
    private HomeTile[] _clipboard = [];
    private Point? _boxStart;
    private Guid[] _baseSelection = [];
    private readonly HashSet<Guid> _boxHits = [];
    private TileRects? _boxTiles;
    private HomeTile[] Selected => Tiles.Where(t => _selection.Contains(t.Id)).ToArray();
    private static bool ControlHeld => Keyboard.Modifiers.HasFlag(ModifierKeys.Control);

    private ContextMenu NewMenu()
    {
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("AccountMenu"), ItemContainerStyle = (Style)FindResource("AccountMenuItem")
        };
        menu.SetResourceReference(BackgroundProperty,"AppBackground");
        return menu;
    }

    private static void Option(ContextMenu menu, string label, Action action, bool enabled = true, bool selected = false)
    {
        var item = new MenuItem { Header=label, IsEnabled=enabled, IsChecked=selected };
        item.Click += (_,_) => action();
        menu.Items.Add(item);
    }

    private static void ShowMenu(FrameworkElement button, ContextMenu menu)
    {
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.VerticalOffset = 4;
        menu.IsOpen = true;
    }

    private void SelectOnly(Guid id)
    {
        _selection.Clear();
        _selection.Add(id);
        RefreshSelection();
    }

    private void ToggleSelected(Guid id)
    {
        if (!_selection.Remove(id)) _selection.Add(id);
        RefreshSelection();
    }

    private void RefreshSelection()
    {
        foreach (var frame in Frames) Selector.SetIsSelected(frame,IsEditing && _selection.Contains(((HomeTile)frame.Tag).Id));
        if (!IsEditing) return;
        EditHint.Text = _selection.Count == 0 ? Instructions : $"已选 {_selection.Count} 个组件   Ctrl+D 复制，Delete 删除";
        if (Layers.IsVisible && !_boxStart.HasValue) RefreshLayers();
    }

    private void StartBox(object sender, MouseButtonEventArgs e)
    {
        if (!IsEditing || _saving || e.OriginalSource != Board || !FinishEditor()) return;
        Board.Focus();
        _boxStart = e.GetPosition(Board);
        SetGridActive(true);
        _baseSelection = ControlHeld ? _selection.ToArray() : [];
        if (!ControlHeld) _selection.Clear();
        RefreshSelection();
        _boxTiles = new TileRects(Tiles);
        if (!Board.CaptureMouse()) EndBox();
        e.Handled = true;
    }

    private void MoveBox(object sender, MouseEventArgs e)
    {
        if (!_boxStart.HasValue || !Board.IsMouseCaptured) return;
        QueueDragFrame();
    }

    private void UpdateBox(Point point, bool draw)
    {
        if (_boxStart is not { } origin || _boxTiles is not { } tiles) return;
        var rect = new Rect(origin, point);
        if (draw) Guides.Draw([rect], true);
        _boxHits.Clear();
        _boxHits.UnionWith(_baseSelection);
        double ux = UnitX, uy = UnitY;
        for (int i = 0; i < tiles.Boxes.Length; i++)
        {
            var box = tiles.Boxes[i];
            box.Scale(ux, uy);
            if (rect.IntersectsWith(box)) _boxHits.Add(tiles.Tiles[i].Id);
        }
        if (_selection.SetEquals(_boxHits)) return;
        _selection.Clear();
        _selection.UnionWith(_boxHits);
        if (draw) RefreshSelection();
    }

    private void FinishBox(object sender, MouseButtonEventArgs e)
    {
        if (_boxStart.HasValue && _dragFramePending) UpdateBox(e.GetPosition(Board), draw: false);
        EndBox();
    }
    private void LostBox(object sender, MouseEventArgs e) { if (e.OriginalSource == Board) EndBox(); }
    private void EndBox()
    {
        if (!_boxStart.HasValue) return;
        _boxStart = null;
        SetGridActive(false);
        _baseSelection = [];
        CancelDragFrame();
        _boxTiles = null;
        _boxHits.Clear();
        Guides.Clear();
        if (Board.IsMouseCaptured) Board.ReleaseMouseCapture();
        RefreshSelection();
    }

    private void RefreshLayers()
    {
        LayerList.Children.Clear();
        var status = new TextBlock { Text = $"{Frames.Count} 个图层    {TileResources.CacheSummary()}", Margin = new(4,0,0,8) };
        status.SetResourceReference(StyleProperty,"Caption");
        LayerList.Children.Add(status);
        foreach (var frame in Frames.AsEnumerable().Reverse().OrderByDescending(Panel.GetZIndex))
        {
            var t = (HomeTile)frame.Tag;
            var panel = new DockPanel { Margin = new(0,2,0,2) };
            void ActionButton(string title, string hint, Action action)
            {
                var button = Tool(title,hint,action);
                DockPanel.SetDock(button,Dock.Right);
                panel.Children.Add(button);
            }
            ActionButton("↓","下移一层",() => MoveLayer(t,false));
            ActionButton("↑","上移一层",() => MoveLayer(t,true));
            bool locked = t.Flag("lockPosition") && t.Flag("lockSize");
            ActionButton(locked ? "解锁" : "锁定","位置和大小",() => UpdateOne(frame,t.With("lockPosition",(!locked).ToString()).With("lockSize",(!locked).ToString())));
            bool visible = t.Flag("visible",true);
            ActionButton(visible ? "隐藏" : "显示","主页可见性",() => UpdateOne(frame,t.With("visible",(!visible).ToString())));
            string name = string.IsNullOrWhiteSpace(t.Get("title")) ? t.Title : t.Get("title");
            var select = Tool(name,$"{name}   层级 {t.Int("layer")}   创建界面 {_createMs.GetValueOrDefault(t.Id):0.##} ms",() =>
            {
                if (ControlHeld) ToggleSelected(t.Id);
                else { SelectOnly(t.Id); frame.BringIntoView(); }
            });
            select.HorizontalContentAlignment = HorizontalAlignment.Left;
            select.Content = new TextBlock { Text = name, TextTrimming=TextTrimming.CharacterEllipsis };
            if (_selection.Contains(t.Id)) select.SetResourceReference(BackgroundProperty,"SelectionBackground");
            panel.Children.Add(select);
            LayerList.Children.Add(panel);
        }
    }

    private void UpdateOne(ContentControl frame, HomeTile tile)
    {
        UpdateFrame(frame,tile);
        Checkpoint();
    }

    private void MoveLayer(HomeTile tile,bool up)
    {
        var order = Frames.OrderBy(Panel.GetZIndex).ToList();
        int index = order.FindIndex(f => ((HomeTile)f.Tag).Id == tile.Id);
        int target = index + (up ? 1 : -1);
        if (target < 0 || target >= order.Count) return;
        (order[index],order[target]) = (order[target],order[index]);
        for (int i=0;i<order.Count;i++)
        {
            var frame = order[i];
            var original = (HomeTile)frame.Tag;
            if (original.Int("layer") != i) UpdateFrame(frame,original.With("layer",i.ToString()));
        }
        SelectOnly(tile.Id);
        Checkpoint("调整图层");
    }

    private void EditSelection(object sender, RoutedEventArgs e)
    {
        if (!FinishEditor()) return;
        var menu = NewMenu();
        var chosen = Selected;
        bool any = chosen.Length > 0;
        Option(menu,"编辑属性",() => Inspect(Frames.First(f => ((HomeTile)f.Tag).Id == chosen[0].Id)),chosen.Length == 1);
        Option(menu,"全选    Ctrl+A",SelectAll);
        Option(menu,"复制    Ctrl+C",() => CopyTiles(chosen),any);
        Option(menu,"粘贴    Ctrl+V",() => PasteTiles(_clipboard),_clipboard.Length > 0);
        Option(menu,"创建副本    Ctrl+D",() => PasteTiles(chosen),any);
        SelectionOptions(menu,(FrameworkElement)sender,chosen);
        Option(menu,"拖动时自动避让",() => _avoidOccupied = !_avoidOccupied,selected:_avoidOccupied);
        Option(menu,"复制外观",() => { _copiedStyle = chosen[0]; Home.Session.NotifyTask("已复制组件外观。", false); },chosen.Length == 1);
        Option(menu,"粘贴外观到所选",() => PaintSelection(false),any && _copiedStyle != null);
        Option(menu,"将外观应用到全部",() => PaintSelection(true),_copiedStyle != null && Frames.Count != 0);
        AddEditorOptions(menu);
        Option(menu,"删除所选    Delete",DeleteSelection,any);
        Option(menu,"恢复默认布局",() => ApplyLayout(HomeTileLayout.Default(Home.Session.ShowGameUpdates,Home.Session.ShowLauncherUpdates).ToArray(),1));
        ShowMenu((FrameworkElement)sender,menu);
    }

    private void CopyTiles(HomeTile[] tiles)
    {
        if (tiles.Length == 0) return;
        _clipboard = tiles;
        EditHint.Text = Home.Session.NotifyResult($"已复制 {tiles.Length} 个组件");
    }

    private void PaintSelection(bool all)
    {
        if (_copiedStyle is not { } source) return;
        if (all && !MessageDialog.Confirm("统一外观","应用已复制的外观到全部组件，包括容器中的组件？","应用", "取消", warning: false)) return;
        var fields = TileRegistry.Fields(source).Where(TileRegistry.IsStyle).DistinctBy(f=>f.Key).ToDictionary(f=>f.Key);
        HomeTile Paint(HomeTile tile)
        {
            var options = new Dictionary<string,string>(tile.Options);
            foreach (var f in TileRegistry.Fields(tile).Where(TileRegistry.IsStyle))
                if (fields.TryGetValue(f.Key,out var field)) options[f.Key] = source.Get(f.Key,field.Default);
            return tile with { Options = options, Children = all ? tile.Children.Select(Paint).ToArray() : tile.Children };
        }
        foreach (var frame in Frames)
            if (frame.Tag is HomeTile t && (all || _selection.Contains(t.Id))) UpdateFrame(frame,Paint(t));
        Checkpoint();
    }

    private void SelectAll()
    {
        _selection.UnionWith(Tiles.Select(t=>t.Id));
        RefreshSelection();
        Board.Focus();
    }

    private void DeleteSelection()
    {
        foreach (var frame in Frames.Where(f=>_selection.Contains(((HomeTile)f.Tag).Id)).ToArray()) Detach(frame);
        Checkpoint();
        Board.Focus();
    }

    private void PasteTiles(HomeTile[] source)
    {
        var existing = Tiles;
        if (source.Length == 0) return;
        if (HomeTileLayout.Flatten(existing).Count()+HomeTileLayout.Flatten(source).Count()>HomeTileLayout.Limit)
        { EditHint.Text = "已达到组件数量上限"; return; }
        var copies = source.Select(t=>t.Duplicate().OnGrid(_density)).ToArray();
        var group = Envelope(copies);
        var step = copies.Min(t=>t.Step);
        for (double y = 0; y <= 5-group.Height+.0001; y+=step)
        for (double x = 0; x <= 6-group.Width+.0001; x+=step)
        {
            if (Math.Abs(x-group.Left)<.0001 && Math.Abs(y-group.Top)<.0001 && (group.Width<6 || group.Height<5)) continue;
            var set = copies.Select(t=>PlaceExact(t,t.X-group.Left+x,t.Y-group.Top+y,t.W,t.H)).ToArray();
            if (set.Any(t=>existing.Any(t.Intersects))) continue;
            AddCopies(set);
            return;
        }
        EditHint.Text = "没有足够的空位容纳副本";
    }

    private void AddCopies(HomeTile[] copies)
    {
        foreach (var copy in copies) AddFrame(copy);
        _selection.Clear();
        _selection.UnionWith(copies.Select(t=>t.Id));
        Checkpoint("复制组件");
        Board.Focus();
    }

    private void GroupTiles()
    {
        var selected = Selected;
        if (selected.Length is < 2 or > 24 || selected.Any(t=>t.Kind==HomeTileKind.Container || t.Flag("lockPosition") || t.Flag("lockSize")) ||
            HomeTileLayout.Flatten(Tiles).Count()>=HomeTileLayout.Limit)
        { EditHint.Text = "可组合 2 至 24 个未锁定的非容器组件，且需留有一个组件名额"; return; }
        var bounds = Envelope(selected);
        var container = PlaceExact(new HomeTile(HomeTileKind.Container,0,0,1,1).OnGrid(_density),bounds.X,bounds.Y,bounds.Width,bounds.Height)
            .With("flow","网格").With("columns",Math.Min(8,selected.Select(t=>t.X).Distinct().Count()).ToString());
        if (Tiles.Any(t=>!_selection.Contains(t.Id) && t.Intersects(container)))
        { EditHint.Text = "组合区域内还有未选中的组件"; return; }
        foreach (var frame in Frames.Where(f=>_selection.Contains(((HomeTile)f.Tag).Id)).ToArray()) Detach(frame);
        AddFrame(container with { Children = selected.OrderBy(t=>t.Y).ThenBy(t=>t.X).ToArray() });
        SelectOnly(container.Id);
        Checkpoint("组合组件");
        Board.Focus();
    }

    private void Distribute(bool horizontal)
    {
        var tiles = Selected.OrderBy(t=> horizontal ? t.X : t.Y).ToArray();
        if (tiles.Length < 3 || tiles.Any(t=>t.Flag("lockPosition"))) { EditHint.Text="请选择至少三个未锁定位置的组件"; return; }
        var box = Envelope(tiles);
        double gap = ((horizontal ? box.Width : box.Height)-tiles.Sum(t=>horizontal?t.W:t.H))/(tiles.Length-1);
        if (gap < -.0001) { EditHint.Text="空间不足，无法均匀分布"; return; }
        double p = horizontal ? box.X : box.Y;
        var result = new List<HomeTile>();
        foreach (var t in tiles)
        {
            result.Add(PlaceExact(t,horizontal?p:t.X,horizontal?t.Y:p,t.W,t.H));
            p += gap + (horizontal?t.W:t.H);
        }
        CommitGroup(result.ToArray(),horizontal ? "水平等间距" : "垂直等间距");
    }

    private void HandleEscape(object sender, KeyEventArgs e)
    {
        if (!IsEditing || _saving) return;
        if (HandleCanvasShortcut(e)) return;
        if (_inlineText != null)
        {
            if (e.Key == Key.Escape || e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            {
                FinishInlineText(e.Key == Key.Enter);
                Board.Focus();
                e.Handled = true;
            }
            return;
        }
        if (Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true } ||
            Keyboard.FocusedElement is ComboBoxItem item && ItemsControl.ItemsControlFromItemContainer(item) is ComboBox { IsDropDownOpen: true }) return;
        if (e.Key == Key.Escape)
        {
            if (_drag != null) _drag.CancelDrag();
            else if (_boxStart.HasValue) EndBox();
            else if (_draft != null) CloseEditor(sender,e);
            else if (SidePanel.IsVisible) ClosePanels();
            else
            {
                SaveDraft(null,EventArgs.Empty);
                _history.Clear();
                LeaveEdit();
            }
            e.Handled = true;
            return;
        }
        if (_drag != null || _boxStart != null || Keyboard.FocusedElement is TextBoxBase or ComboBox or Slider ||
            Editor.IsKeyboardFocusWithin || LibraryHost.IsKeyboardFocusWithin) return;
        if (ControlHeld && e.Key is Key.Z or Key.Y)
        { StepHistory(e.Key == Key.Z ? -1 : 1); e.Handled=true; return; }
        if (ControlHeld && e.Key is Key.C or Key.D or Key.V or Key.G or Key.A)
        {
            e.Handled=true;
            if (!FinishEditor()) return;
            switch (e.Key)
            {
                case Key.C: CopyTiles(Selected); break;
                case Key.D: PasteTiles(Selected); break;
                case Key.V: PasteTiles(_clipboard); break;
                case Key.G:
                    if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) UngroupTiles();
                    else GroupTiles();
                    break;
                case Key.A: SelectAll(); break;
            }
            return;
        }
        if (e.Key == Key.Delete && _selection.Count > 0)
        { if (FinishEditor()) DeleteSelection(); e.Handled=true; }
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.Up or Key.Down or Key.Left or Key.Right && _selection.Count>0)
        {
            e.Handled = true;
            if (!FinishEditor()) return;
            bool resize = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            double dx = key == Key.Left ? -1 : key == Key.Right ? 1 : 0;
            double dy = key == Key.Up ? -1 : key == Key.Down ? 1 : 0;
            var set = Selected.Select(t=>t.OnGrid(_density)).ToArray();
            if (set.Length == 0) return;
            bool precise = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) || set.Any(t=>t.Free);
            double x = dx * (precise ? 1/Math.Max(1,UnitX) : 1d/_density);
            double y = dy * (precise ? 1/Math.Max(1,UnitY) : 1d/_density);
            CommitGroup(TransformSelection(set,x,y,resize ? new Grip(1,1) : default));
        }
    }

    private void MoveWithKeys(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not Thumb { TemplatedParent: ContentControl frame }) return;
        Inspect(frame);
        e.Handled=true;
    }
}
