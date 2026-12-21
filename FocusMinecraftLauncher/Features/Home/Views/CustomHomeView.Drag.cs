using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using FocusMinecraftLauncher.Features.Home.Models;

namespace FocusMinecraftLauncher.Features.Home.Views;

// 密度改变只重绘一个视觉对象，不为每个格子分配 WPF 控件。
public sealed class HomeGridLines : Control
{
    internal int Density { get; set; } = 1;
    public HomeGridLines()
    {
        Focusable = false;
        SetResourceReference(ForegroundProperty,"AppText");
    }
    protected override void OnRender(DrawingContext dc)
    {
        var pen = new Pen(Foreground,1) { DashStyle = DashStyles.Dash };
        for (int axis=0;axis<2;axis++)
        {
            int n = Density*(axis==0 ? HomeTileLayout.Columns : HomeTileLayout.Rows);
            for (int i=0;i<=n;i++)
            {
                dc.PushOpacity(i%Density==0 ? .29 : .13);
                var start = axis==0 ? new Point(ActualWidth*i/n,0) : new Point(0,ActualHeight*i/n);
                dc.DrawLine(pen,start,axis==0 ? new(start.X,ActualHeight) : new(ActualWidth,start.Y));
                dc.Pop();
            }
        }
    }
}

public partial class CustomHomeView
{
    private Thumb? _drag;
    private Point _origin;
    private DragPreview? _dragPreview;
    private bool _dragFramePending;
    private ModifierKeys _dragModifiers;
    private Action? _resumeSampling;
    private TilePulse? _hintPulse;
    private bool _dragMoved, _controlClick, _copyDrag;
    private bool _avoidOccupied = true;

    private readonly record struct Grip(int X,int Y)
    {
        public bool Resize => X != 0 || Y != 0;
        public static Grip From(object tag) => tag switch
        {
            "SizeNW" => new(-1,-1), "SizeN" => new(0,-1), "SizeNE" => new(1,-1),
            "SizeW" => new(-1,0), "SizeE" => new(1,0),
            "SizeSW" => new(-1,1), "SizeS" => new(0,1), "Size" => new(1,1),
            _ => default
        };
    }

    private static Rect Envelope(IEnumerable<HomeTile> tiles)
    {
        var bounds = Rect.Empty;
        foreach (var t in tiles) bounds.Union(new Rect(t.X,t.Y,t.W,t.H));
        return bounds;
    }

    private static HomeTile PlaceExact(HomeTile t,double x,double y,double w,double h)
    {
        if (!t.Precise && new[] { x,y,w,h }.Any(n=>Math.Abs(n*t.GridScale-Math.Round(n*t.GridScale))>.00001))
            t = t.With("precise","true");
        return t.Place(x,y,w,h);
    }

    private void StartDrag(object sender, DragStartedEventArgs e)
    {
        if (!IsEditing || _saving || sender is not Thumb { TemplatedParent:ContentControl frame } handle) return;
        var id = ((HomeTile)frame.Tag).Id;
        _controlClick = ControlHeld && !Grip.From(handle.Tag).Resize;
        _copyDrag = false;
        if (!_controlClick && !_selection.Contains(id)) SelectOnly(id);
        _drag = handle;
        _dragMoved = false;
        _origin = Mouse.GetPosition(Board);
        frame.BeginAnimation(OpacityProperty,null);
        frame.RenderTransform = Transform.Identity;
    }

    private void PreviewDrag(object sender, DragDeltaEventArgs e)
    {
        if (_drag?.TemplatedParent is not ContentControl frame || UnitX <= 0 || UnitY <= 0) return;
        if (!_dragMoved)
        {
            var delta = Mouse.GetPosition(Board) - _origin;
            var grip = Grip.From(_drag.Tag);
            if (Math.Abs(delta.X)*CanvasScale.ScaleX < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(delta.Y)*CanvasScale.ScaleY < SystemParameters.MinimumVerticalDragDistance) return;
            _dragMoved = true;
            // 在拖动结束前保留属性栏占用的宽度，避免鼠标坐标系突变。
            bool hadInspector = Editor.IsVisible;
            if (!FinishEditor()) { _drag.CancelDrag(); return; }
            if (hadInspector) Editor.Visibility = Visibility.Hidden;
            var id = ((HomeTile)frame.Tag).Id;
            if (!_selection.Contains(id)) SelectOnly(id);
            var moving = Selected.Select(t=>t.OnGrid(_density)).ToArray();
            _copyDrag = !grip.Resize && (_controlClick || ControlHeld);
            if (moving.Length == 0 || moving.Any(t=>t.Flag(grip.Resize ? "lockSize" : "lockPosition") ||
                grip.Resize && (moving.Length > 1 || grip.X < 0 || grip.Y < 0) && t.Flag("lockPosition")))
            {
                _drag.CancelDrag();
                EditHint.Text = "所选组件已锁定";
                return;
            }
            if (_copyDrag)
            {
                if (HomeTileLayout.Flatten(Tiles).Count()+HomeTileLayout.Flatten(moving).Count() > HomeTileLayout.Limit)
                {
                    _drag.CancelDrag();
                    EditHint.Text = "已达到组件数量上限";
                    return;
                }
                moving = moving.Select(t=>t.Duplicate()).ToArray();
            }
            var obstacles = _copyDrag ? Tiles : Tiles.Where(t => !_selection.Contains(t.Id)).ToArray();
            _dragPreview = new DragPreview(moving, obstacles, grip);
            _resumeSampling = TileSurface.SuspendSceneSampling(Board);
            SetGridActive(true);
            if (grip.Resize) frame.Opacity=.65;
        }
        _dragModifiers = Keyboard.Modifiers;
        QueueDragFrame();
    }

    private void QueueDragFrame()
    {
        if (_dragFramePending) return;
        _dragFramePending = true;
        CompositionTarget.Rendering += RenderDragFrame;
    }

    private void CancelDragFrame()
    {
        if (!_dragFramePending) return;
        _dragFramePending = false;
        CompositionTarget.Rendering -= RenderDragFrame;
    }

    private void RenderDragFrame(object? sender, EventArgs e)
    {
        CancelDragFrame();
        if (_drag?.TemplatedParent is ContentControl frame && _dragPreview is { } preview)
            UpdateDrag(frame, preview, draw: true);
        else if (_boxStart.HasValue && Board.IsMouseCaptured)
            UpdateBox(Mouse.GetPosition(Board), draw: true);
    }

    private void UpdateDrag(ContentControl frame, DragPreview preview, bool draw)
    {
        double ux = UnitX, uy = UnitY;
        if (ux <= 0 || uy <= 0) return;
        var delta = Mouse.GetPosition(Board) - _origin;
        var grip = preview.Grip;
        var area = preview.Area;
        var obstacles = preview.Obstacles.Boxes;
        bool alt = (_dragModifiers & ModifierKeys.Alt) != 0;
        bool aspect = grip.Resize && (_dragModifiers & ModifierKeys.Shift) != 0;
        double dx = delta.X / ux, dy = delta.Y / uy;
        double? guideX = null, guideY = null;
        if (!alt)
        {
            if (!grip.Resize || grip.X != 0)
                dx = SnapAxis(area.Left, area.Width, dx, grip.X, true, obstacles, preview.SnapGrid, out guideX);
            if (!grip.Resize || grip.Y != 0)
                dy = SnapAxis(area.Top, area.Height, dy, grip.Y, false, obstacles, preview.SnapGrid, out guideY);
        }
        if (!grip.Resize)
        {
            dx = Math.Clamp(dx, -area.Left, Math.Max(0, HomeTileLayout.Columns - area.Right));
            dy = Math.Clamp(dy, -area.Top, Math.Max(0, HomeTileLayout.Rows - area.Bottom));
            if (draw)
            {
                // 虚影连续跟手，即使吸附后的选框没有变化。
                delta.X = Math.Clamp(delta.X, -area.Left * ux, Math.Max(0, Board.ActualWidth - area.Right * ux));
                delta.Y = Math.Clamp(delta.Y, -area.Top * uy, Math.Max(0, Board.ActualHeight - area.Bottom * uy));
                FollowPointer(frame, delta);
            }
        }
        else
        {
            if (grip.X == 0) dx = 0;
            if (grip.Y == 0) dy = 0;
        }

        var target = new DragTarget(dx, dy, aspect, alt && grip.Resize, guideX, guideY, ux, uy);
        if (preview.Last == target) return;
        preview.Last = target;
        preview.Update(target, !_copyDrag, _avoidOccupied);
        if (!draw) return;
        Guides.Draw(preview.Current.Boxes, preview.Valid, ux, uy,
            preview.Avoided ? null : guideX, preview.Avoided ? null : guideY);

        // 状态文字更新会引发 TextBlock 重新测量，单独合并，保留最后一次坐标。
        if (preview.ActionChanged) UpdateDragHint();
        else (_hintPulse ??= new TilePulse(50, UpdateDragHint)).Start();
    }

    private void UpdateDragHint()
    {
        _hintPulse?.Stop();
        if (_dragPreview is not { } preview) return;
        var box = preview.Bounds;
        string action = !preview.Valid ? "位置已占用" : preview.Swap ? "松开交换" : preview.Grip.Resize ? "调整尺寸" : _copyDrag ? "复制" : "移动";
        if (preview.Avoided) action += "（已避让）";
        EditHint.Text = $"{action}    X {box.X*UnitX:0}   Y {box.Y*UnitY:0}    {box.Width*UnitX:0} × {box.Height*UnitY:0} px" +
                        $"    {box.Width*_density:0.##} × {box.Height*_density:0.##} 格" + Distances(box,preview.Obstacles.Boxes);
    }

    private double SnapAxis(double start, double length, double delta, int direction, bool horizontal,
        Rect[] obstacles, bool snapGrid, out double? guide)
    {
        double units = horizontal ? UnitX : UnitY;
        double max = horizontal ? HomeTileLayout.Columns : HomeTileLayout.Rows;
        double tolerance = 5 / (units * CanvasScale.ScaleX);
        double edge = direction > 0 ? start + length : start;
        double? nearest = null;
        double snapped = delta;
        void Check(double boundary)
        {
            for (int i = 0; i <= (direction == 0 ? 2 : 0); i++)
            {
                double candidate = boundary - (edge + i * length * .5);
                double gap = Math.Abs(candidate - delta);
                if (gap > tolerance) continue;
                snapped = candidate;
                tolerance = gap;
                nearest = boundary;
            }
        }
        Check(0); Check(max / 2); Check(max);
        foreach (var t in obstacles)
        {
            double a = horizontal ? t.X : t.Y, d = horizontal ? t.Width : t.Height;
            Check(a); Check(a + d / 2); Check(a + d);
        }
        guide = nearest;
        if (guide != null || !snapGrid) return snapped;
        if (Math.Abs(delta) * units < 2) return 0;
        return Math.Round((edge + delta) * _density) / _density - edge;
    }

    private string Distances(Rect area,Rect[] others)
    {
        double x=double.PositiveInfinity,y=double.PositiveInfinity;
        foreach(var t in others)
        {
            double a=Math.Max(area.Left-t.Right,t.X-area.Right);
            double b=Math.Max(area.Top-t.Bottom,t.Y-area.Bottom);
            if (a>=0 && b<0) x=Math.Min(x,a*UnitX);
            if (b>=0 && a<0) y=Math.Min(y,b*UnitY);
        }
        return (double.IsFinite(x) ? $"    横距 {x:0} px" : "") + (double.IsFinite(y) ? $"    纵距 {y:0} px" : "");
    }

    private static HomeTile[] TransformSelection(HomeTile[] items,double dx,double dy,Grip grip,bool keepAspect = false)
    {
        if (items.Length == 0 || items.Any(t=>t.Flag(grip.Resize ? "lockSize" : "lockPosition"))) return [];
        var area = Envelope(items);
        if (!grip.Resize)
        {
            dx=Math.Clamp(dx,-area.Left,Math.Max(0,HomeTileLayout.Columns-area.Right));
            dy=Math.Clamp(dy,-area.Top,Math.Max(0,HomeTileLayout.Rows-area.Bottom));
            return items.Select(t=>PlaceExact(t,t.X+dx,t.Y+dy,t.W,t.H)).ToArray();
        }
        bool locked = items.Any(t=>t.Flag("lockPosition"));
        if (locked && (items.Length>1 || grip.X<0 || grip.Y<0)) return [];

        // 固定对侧角。拖动单边并保持比例时，另一轴以中心为锚点，位置锁定时保留左上角。
        double Anchor(int direction) => direction < 0 ? 1 : direction > 0 || locked ? 0 : .5;
        double ax = area.Left+area.Width*Anchor(grip.X), ay = area.Top+area.Height*Anchor(grip.Y);
        static double Limit(double low,double high,double pivot,double extent) =>
            Math.Min(pivot>low ? pivot/(pivot-low) : double.PositiveInfinity,
                     pivot<high ? (extent-pivot)/(high-pivot) : double.PositiveInfinity);
        double minX=items.Max(t=>t.MinWidth/t.W), minY=items.Max(t=>t.MinHeight/t.H);
        double maxX=Math.Min(items.Min(t=>t.MaxWidth/t.W),Limit(area.Left,area.Right,ax,HomeTileLayout.Columns));
        double maxY=Math.Min(items.Min(t=>t.MaxHeight/t.H),Limit(area.Top,area.Bottom,ay,HomeTileLayout.Rows));
        double sx=1+dx*grip.X/area.Width, sy=1+dy*grip.Y/area.Height;
        if (keepAspect || items.Any(t=>t.Flag("aspect")))
        {
            double lower = Math.Max(minX,minY);
            double scale = Math.Abs(sx-1) >= Math.Abs(sy-1) ? sx : sy;
            sx=sy=Math.Clamp(scale,lower,Math.Max(lower,Math.Min(maxX,maxY)));
        }
        else
        {
            sx=Math.Clamp(sx,minX,Math.Max(minX,maxX));
            sy=Math.Clamp(sy,minY,Math.Max(minY,maxY));
        }
        return items.Select(t=>PlaceExact(t,ax+(t.X-ax)*sx,ay+(t.Y-ay)*sy,t.W*sx,t.H*sy)).ToArray();
    }

    private bool ValidateGroup(HomeTile[] proposed, out HomeTile? swap, HomeTile[]? others = null, bool allowSwap = true)
    {
        others ??= Tiles.Where(t => !_selection.Contains(t.Id)).ToArray();
        if (!new TileRects(proposed).Fits(new TileRects(others), allowSwap, out swap)) return false;
        if (swap == null) return true;
        var old = Selected[0];
        if (old.W != proposed[0].W || old.H != proposed[0].H) return false;
        swap = PlaceExact(swap, old.X, old.Y, old.W, old.H);
        return true;
    }

    private void CommitGroup(HomeTile[] proposed,string? action = null,bool allowSwap = true)
    {
        if (!ValidateGroup(proposed,out var swap,allowSwap:allowSwap)) { EditHint.Text="位置已占用或组件已锁定"; return; }
        var changes=proposed.ToDictionary(t=>t.Id);
        if (swap!=null) changes.Add(swap.Id,swap);
        foreach (var frame in Frames)
        {
            var old=(HomeTile)frame.Tag;
            if (!changes.TryGetValue(old.Id,out var tile) || old.X==tile.X && old.Y==tile.Y && old.W==tile.W && old.H==tile.H) continue;
            UpdateFrame(frame,tile);
            if (_ghost==null || tile==swap) Settle(frame,old,tile);
        }
        Checkpoint(swap != null ? "交换位置" : action);
    }

    private void CancelCanvasDrag()
    {
        _drag?.CancelDrag();
        // 卸载或替换模板时，拖动把手可能已离开可视树。
        if (_drag != null) ReleaseDragPreview();
        EndBox();
    }

    private void ReleaseDragPreview()
    {
        CancelDragFrame();
        if (_dragMoved) SetGridActive(false);
        if (Editor.Visibility == Visibility.Hidden) Editor.Visibility = Visibility.Collapsed;
        _hintPulse?.Stop();
        _dragPreview = null;
        _drag = null;
        Guides.Clear();
        RemoveGhost();
        var resume = _resumeSampling;
        _resumeSampling = null;
        resume?.Invoke();
    }

    private void EndDrag(object sender, DragCompletedEventArgs e)
    {
        if (!ReferenceEquals(sender, _drag)) return;
        CancelDragFrame();
        if (sender is not Thumb { TemplatedParent: ContentControl frame } handle)
        {
            ReleaseDragPreview();
            return;
        }
        bool resize = Grip.From(handle.Tag).Resize;
        bool click = !_dragMoved && !resize && !e.Canceled;
        var original = (HomeTile)frame.Tag;
        frame.Opacity = 1;
        try
        {
            if (!e.Canceled && _dragPreview is { } preview)
            {
                // 鼠标松开可能先于下一次渲染。立即计算最后落点，不再创建一帧虚影。
                UpdateDrag(frame, preview, draw: false);
                if (preview.Last != null)
                {
                    var proposal = preview.Materialize();
                    if (!_copyDrag) CommitGroup(proposal, allowSwap: !resize);
                    else if (ValidateGroup(proposal, out _, Tiles, allowSwap: false)) AddCopies(proposal);
                    else EditHint.Text = "没有足够的空位容纳副本";
                }
            }
            if (_ghost != null && !_copyDrag)
                Settle(frame, original, (HomeTile)frame.Tag, new Vector(_offset.X, _offset.Y), _tilt.Angle);
        }
        finally
        {
            ReleaseDragPreview();
        }
        if (click && _controlClick)
        {
            if (FinishEditor()) ToggleSelected(original.Id);
        }
        else if (click) InspectAfterClick(frame);
        else if (_dragMoved && e.Canceled) RefreshSelection();
    }
}
