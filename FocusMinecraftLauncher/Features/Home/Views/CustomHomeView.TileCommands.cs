using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using FocusMinecraftLauncher.Features.Home.Models;

namespace FocusMinecraftLauncher.Features.Home.Views;

public partial class CustomHomeView
{
    private TextBox? _inlineText;
    private DispatcherTimer? _textClick;

    // 只延迟文本组件的单击操作。先打开属性栏会改变画布尺寸，第二次点击就可能落在其他组件上。
    private void InspectAfterClick(ContentControl frame)
    {
        if (frame.Tag is not HomeTile { Kind: HomeTileKind.Text } tile) { Inspect(frame); return; }
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(System.Windows.Forms.SystemInformation.DoubleClickTime),
            Tag = frame
        };
        _textClick = timer;
        timer.Tick += (_,_) =>
        {
            timer.Stop();
            if (_textClick != timer) return;
            _textClick = null;
            if (ShowChrome && !_saving && _drag == null && _selection.SetEquals([tile.Id]) &&
                frame.IsKeyboardFocusWithin && Frames.Contains(frame)) Inspect(frame);
        };
        timer.Start();
    }

    private void OnTilePress(object sender,MouseButtonEventArgs e)
    {
        if (!ShowChrome || _saving || sender is not Thumb { TemplatedParent: ContentControl frame }) return;
        bool twice = e.ClickCount == 2 && _textClick?.Tag == frame && !ControlHeld;
        FinishInlineText(true);
        if (!twice || frame.Tag is not HomeTile { Kind: HomeTileKind.Text }) return;
        e.Handled = true;
        BeginInlineText(frame);
    }

    private void BeginInlineText(ContentControl frame)
    {
        if (!FinishEditor() || frame.Tag is not HomeTile { Kind: HomeTileKind.Text } tile ||
            frame.Template?.FindName("TileRoot",frame) is not Grid root) return;
        SelectOnly(tile.Id);
        var input = new TextBox
        {
            Tag = frame, Text = tile.Value, TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true, MaxLength = 65536, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalContentAlignment = VerticalAlignment.Center, FontSize = tile.Num("bodySize",16,12,96),
            TextAlignment = tile.Get("alignX") switch { "靠左" => TextAlignment.Left, "靠右" => TextAlignment.Right, _ => TextAlignment.Center }
        };
        System.Windows.Automation.AutomationProperties.SetName(input,"编辑文本");
        _inlineText = input;
        root.Children.Add(input);
        input.LostFocus += (_,_) => { if (input == _inlineText) FinishInlineText(true); };
        input.TextChanged += (_,_) => QueueDraft();
        input.Focus();
        input.SelectAll();
        EditHint.Text = "Enter 应用，Shift+Enter 换行，Esc 取消";
    }

    private void FinishInlineText(bool commit)
    {
        _textClick?.Stop();
        _textClick = null;
        if (_inlineText is not { } input) return;
        _inlineText = null;
        if (input.Parent is Grid root) root.Children.Remove(input);
        if (commit && input.Tag is ContentControl { Tag: HomeTile tile } frame && Frames.Contains(frame) &&
            input.Text != tile.Value)
        {
            UpdateFrame(frame,tile.With("value",input.Text));
            Checkpoint("编辑文本");
        }
        else
        {
            RefreshSelection();
            RefreshHistory();
            if (!commit) QueueDraft();
        }
    }

    private void OnTileMenu(object sender,MouseButtonEventArgs e)
    {
        if (!ShowChrome || _saving || _drag != null ||
            sender is not Thumb { TemplatedParent: ContentControl frame } handle || !FinishEditor()) return;
        e.Handled = true;
        var tile = (HomeTile)frame.Tag;
        if (!_selection.Contains(tile.Id)) SelectOnly(tile.Id);
        handle.Focus();
        var menu = NewMenu();
        var chosen = Selected;
        bool locked = chosen.All(t=>t.Flag("lockPosition") && t.Flag("lockSize"));
        Option(menu,"编辑属性",() => Inspect(frame));
        if (tile.Kind == HomeTileKind.Text) Option(menu,"编辑文本",() => BeginInlineText(frame));
        Option(menu,"复制    Ctrl+C",() => { _clipboard = chosen; EditHint.Text = $"已复制 {chosen.Length} 个组件"; });
        Option(menu,"创建副本    Ctrl+D",() => PasteTiles(chosen));
        Option(menu,locked ? "解锁" : "锁定位置和大小",() =>
        {
            foreach (var f in Frames)
                if (f.Tag is HomeTile t && _selection.Contains(t.Id))
                    UpdateFrame(f,t.With("lockPosition",(!locked).ToString()).With("lockSize",(!locked).ToString()));
            Checkpoint(locked ? "解锁组件" : "锁定组件");
        });
        Option(menu,"上移一层",() => MoveLayer(tile,true),Frames.Any(f=>Panel.GetZIndex(f)>Panel.GetZIndex(frame)));
        Option(menu,"下移一层",() => MoveLayer(tile,false),Frames.Any(f=>Panel.GetZIndex(f)<Panel.GetZIndex(frame)));
        SelectionOptions(menu,handle,chosen);
        Option(menu,chosen.Length > 1 ? "移除所选    Delete" : "移除    Delete",DeleteSelection);
        menu.PlacementTarget = handle;
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private void SelectionOptions(ContextMenu menu,FrameworkElement anchor,HomeTile[] chosen)
    {
        if (chosen.Length == 1 && chosen[0].Kind == HomeTileKind.Container)
            Option(menu,"取消组合    Ctrl+Shift+G",UngroupTiles,chosen[0].Children.Length > 0);
        else if (chosen.Length > 1)
        {
            Option(menu,"组合成容器    Ctrl+G",GroupTiles,chosen.Length <= 24 && chosen.All(t=>t.Kind != HomeTileKind.Container));
            Option(menu,"对齐与分布…",() =>
            {
                var alignment = NewMenu();
                void Align(string label,bool horizontal,double anchorPoint) =>
                    Option(alignment,label,() => AlignSelection(horizontal,anchorPoint,label));
                Align("左对齐",true,0);
                Align("水平居中",true,.5);
                Align("右对齐",true,1);
                Align("顶端对齐",false,0);
                Align("垂直居中",false,.5);
                Align("底端对齐",false,1);
                Option(alignment,"水平等间距",() => Distribute(true),chosen.Length >= 3);
                Option(alignment,"垂直等间距",() => Distribute(false),chosen.Length >= 3);
                ShowMenu(anchor,alignment);
            });
        }
    }

    private void AlignSelection(bool horizontal,double anchor,string action)
    {
        var tiles = Selected;
        if (tiles.Length < 2 || tiles.Any(t=>t.Flag("lockPosition")))
        { EditHint.Text = "请选择至少两个未锁定位置的组件"; return; }
        var box = Envelope(tiles);
        CommitGroup(tiles.Select(t=>PlaceExact(t,
            horizontal ? box.X+(box.Width-t.W)*anchor : t.X,
            horizontal ? t.Y : box.Y+(box.Height-t.H)*anchor,t.W,t.H)).ToArray(),action);
    }

    private void UngroupTiles()
    {
        if (Selected is not [HomeTile { Kind: HomeTileKind.Container, Children.Length: > 0 } group] ||
            group.Flag("lockPosition") || group.Flag("lockSize"))
        { EditHint.Text = "请选择一个未锁定且包含组件的容器"; return; }

        var others = Tiles.Where(t=>t.Id != group.Id).ToList();
        var source = group.Children;
        var bounds = Envelope(source);
        double sx = group.W/bounds.Width, sy = group.H/bounds.Height;
        // 组合保留原始坐标。容器移动或缩放后按相同的变换还原每个子项。
        var children = source.Select(t=>PlaceExact(t,
            group.X+(t.X-bounds.X)*sx,group.Y+(t.Y-bounds.Y)*sy,t.W*sx,t.H*sy)).ToArray();
        if (!ValidateGroup(children,out _,others.ToArray(),allowSwap:false))
        {
            // 手工添加的子项可能共用初始坐标，按容器的实际排列顺序尝试放置。
            int cols = group.Get("flow") switch { "纵向" => 1, "网格" => group.Int("columns",2,1,8), _ => source.Length };
            double w = group.W/cols, h = group.H/Math.Ceiling((double)source.Length/cols);
            for (int i=0;i<source.Length;i++)
            {
                var child = PlaceExact(source[i].With("precise","true"),group.X+(i%cols)*w,group.Y+(i/cols)*h,w,h);
                if (others.Any(child.Intersects))
                {
                    if (HomeTileLayout.FindSpace(others,child) is not { } free)
                    { EditHint.Text = "画布空间不足，无法取消组合"; return; }
                    child = free;
                }
                children[i] = child;
                others.Add(child);
            }
        }
        var layout = Tiles.SelectMany(t=>t.Id == group.Id ? children : new[] { t }).ToArray();
        _selection.Clear();
        _selection.UnionWith(children.Select(t=>t.Id));
        Render(layout);
        Checkpoint("取消组合");
        Board.Focus();
    }
}
