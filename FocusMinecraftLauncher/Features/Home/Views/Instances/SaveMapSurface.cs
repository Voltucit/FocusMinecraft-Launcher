using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FocusMinecraftLauncher.Infrastructure.Runtime.WorldMaps;

namespace FocusMinecraftLauncher.Features.Home.Views.Instances;

/// <summary>以游戏方块坐标为原点的地图视口。一个像素代表一个地表方块。</summary>
public sealed class SaveMapSurface : FrameworkElement
{
    private readonly Dictionary<WorldMapTileKey, BitmapSource> _images = [];
    private IReadOnlyList<WorldMapMarker> _markers = [];
    private WorldMapPoint? _playerPoint;
    private double _centerX;
    private double _centerZ;
    private double _scale = 1;
    private Point? _dragPoint;

    internal event Action? ViewChanged;
    internal event Action<WorldMapPoint>? PointChanged;
    internal event Action<WorldMapPoint>? MarkerRequested;
    internal double Scale => _scale;
    internal WorldMapPoint Center => ToWorldPoint(new(ActualWidth / 2, ActualHeight / 2));
    private double MinimumScale => Math.Max(0.125, Math.Max(ActualWidth, ActualHeight) / (WorldMapRegion.Size * 8));

    public SaveMapSurface()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = Cursors.Cross;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        SizeChanged += (_, _) =>
        {
            _scale = Math.Clamp(_scale, Math.Min(MinimumScale, 8), 8);
            RefreshView();
        };
    }

    internal void SetWorld(WorldMapPoint center, WorldMapPoint? playerPoint, IReadOnlyList<WorldMapMarker> markers)
    {
        if (IsMouseCaptured) ReleaseMouseCapture();
        _images.Clear();
        _playerPoint = playerPoint;
        _markers = markers;
        _scale = Math.Max(Math.Min(MinimumScale, 8), 1);
        CenterOn(center);
    }

    internal void ClearTerrain(WorldMapPoint? playerPoint)
    {
        _images.Clear();
        _playerPoint = playerPoint;
        InvalidateVisual();
    }

    internal void SetMarkers(IReadOnlyList<WorldMapMarker> markers)
    {
        _markers = markers;
        InvalidateVisual();
    }

    internal void CenterOn(WorldMapPoint point)
    {
        _centerX = point.X + 0.5;
        _centerZ = point.Z + 0.5;
        RefreshView();
        PointChanged?.Invoke(point);
    }

    internal void Zoom(double factor) => ZoomAt(new(ActualWidth / 2, ActualHeight / 2), factor);

    internal IEnumerable<WorldMapTileKey> VisibleTiles()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) yield break;
        var topLeft = WorldMapTileKey.FromBlock(ToWorldX(0), ToWorldZ(0));
        var bottomRight = WorldMapTileKey.FromBlock(ToWorldX(ActualWidth), ToWorldZ(ActualHeight));
        for (var z = topLeft.Z; z <= bottomRight.Z; z++)
            for (var x = topLeft.X; x <= bottomRight.X; x++)
                yield return new(x, z);
    }

    internal void SetTile(WorldMapTileKey tile, BitmapSource? image)
    {
        if (image is not null) _images[tile] = image;
        InvalidateVisual();
    }

    internal void RetainTiles(HashSet<WorldMapTileKey> retained)
    {
        foreach (var tile in _images.Keys.Where(tile => !retained.Contains(tile)).ToArray())
            _images.Remove(tile);
        InvalidateVisual();
    }

    private double ToWorldX(double x) => _centerX + (x - ActualWidth / 2) / _scale;
    private double ToWorldZ(double y) => _centerZ + (y - ActualHeight / 2) / _scale;
    private Point ToScreen(double x, double z) =>
        new((x - _centerX) * _scale + ActualWidth / 2, (z - _centerZ) * _scale + ActualHeight / 2);

    private WorldMapPoint ToWorldPoint(Point point) => new(
        (int)Math.Clamp(Math.Floor(ToWorldX(point.X)), -WorldMapRegion.CoordinateLimit, WorldMapRegion.CoordinateLimit),
        (int)Math.Clamp(Math.Floor(ToWorldZ(point.Y)), -WorldMapRegion.CoordinateLimit, WorldMapRegion.CoordinateLimit));

    private void ZoomAt(Point point, double factor)
    {
        var x = ToWorldX(point.X);
        var z = ToWorldZ(point.Y);
        _scale = Math.Clamp(_scale * factor, Math.Min(MinimumScale, 8), 8);
        _centerX = x - (point.X - ActualWidth / 2) / _scale;
        _centerZ = z - (point.Y - ActualHeight / 2) / _scale;
        RefreshView();
    }

    private void Pan(Vector movement)
    {
        _centerX += movement.X / _scale;
        _centerZ += movement.Y / _scale;
        RefreshView();
    }

    private void RefreshView()
    {
        _centerX = Math.Clamp(_centerX, -WorldMapRegion.CoordinateLimit, WorldMapRegion.CoordinateLimit);
        _centerZ = Math.Clamp(_centerZ, -WorldMapRegion.CoordinateLimit, WorldMapRegion.CoordinateLimit);
        InvalidateVisual();
        ViewChanged?.Invoke();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        var bounds = new Rect(RenderSize);
        drawing.DrawRectangle(Brushes.Transparent, null, bounds);
        foreach (var (tile, image) in _images)
        {
            var location = ToScreen(tile.BlockX, tile.BlockZ);
            var size = WorldMapTileKey.Size * _scale;
            var tileBounds = new Rect(location, new Size(size, size));
            if (bounds.IntersectsWith(tileBounds)) drawing.DrawImage(image, tileBounds);
        }

        if (_playerPoint is { } point) DrawPoint(drawing, bounds, point, "最后位置", Brushes.SkyBlue, diamond: true);
        foreach (var marker in _markers)
            DrawPoint(drawing, bounds, marker.Point, marker.Name, Brushes.Gold, diamond: false);

        if (IsKeyboardFocused && ActualWidth > 2 && ActualHeight > 2)
        {
            var focus = TryFindResource("PrimaryBackground") as Brush ?? Brushes.White;
            drawing.DrawRectangle(null, new Pen(focus, 1), new Rect(0.5, 0.5, ActualWidth - 1, ActualHeight - 1));
        }
    }

    private void DrawPoint(DrawingContext drawing, Rect bounds, WorldMapPoint position, string name, Brush color, bool diamond)
    {
        var point = ToScreen(position.X + 0.5, position.Z + 0.5);
        if (!bounds.Contains(point)) return;
        var outline = new Pen(Brushes.Black, 1.5);
        if (diamond)
        {
            var marker = new StreamGeometry();
            using (var geometry = marker.Open())
            {
                geometry.BeginFigure(new Point(point.X, point.Y - 7), true, true);
                geometry.LineTo(new Point(point.X + 7, point.Y), true, false);
                geometry.LineTo(new Point(point.X, point.Y + 7), true, false);
                geometry.LineTo(new Point(point.X - 7, point.Y), true, false);
            }
            drawing.DrawGeometry(color, outline, marker);
        }
        else drawing.DrawEllipse(color, outline, point, 5, 5);

        var text = new FormattedText(name, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface("Microsoft YaHei UI"), 12, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip)
        {
            MaxTextWidth = 180,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis
        };
        var left = Math.Clamp(point.X + 10, 3, Math.Max(3, ActualWidth - text.Width - 15));
        var top = Math.Clamp(point.Y - text.Height / 2 - 2, 3, Math.Max(3, ActualHeight - text.Height - 7));
        drawing.DrawRoundedRectangle(Brushes.Black, null, new Rect(left, top, text.Width + 12, text.Height + 4), 4, 4);
        drawing.DrawText(text, new Point(left + 6, top + 2));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        if (!CaptureMouse()) return;
        _dragPoint = e.GetPosition(this);
        Cursor = Cursors.Hand;
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var point = e.GetPosition(this);
        if (_dragPoint is { } previous && IsMouseCaptured)
        {
            Pan(previous - point);
            _dragPoint = point;
        }
        PointChanged?.Invoke(ToWorldPoint(point));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!IsMouseCaptured) return;
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _dragPoint = null;
        Cursor = Cursors.Cross;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        ZoomAt(e.GetPosition(this), Math.Pow(1.25, e.Delta / 120d));
        PointChanged?.Invoke(ToWorldPoint(e.GetPosition(this)));
        e.Handled = true;
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        MarkerRequested?.Invoke(ToWorldPoint(e.GetPosition(this)));
        e.Handled = true;
    }

    protected override void OnKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.Key)
        {
            case Key.Left: Pan(new(-80, 0)); break;
            case Key.Right: Pan(new(80, 0)); break;
            case Key.Up: Pan(new(0, -80)); break;
            case Key.Down: Pan(new(0, 80)); break;
            case Key.Add or Key.OemPlus: Zoom(1.25); break;
            case Key.Subtract or Key.OemMinus: Zoom(0.8); break;
            default: return;
        }
        PointChanged?.Invoke(Center);
        e.Handled = true;
    }

    protected override void OnIsKeyboardFocusedChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnIsKeyboardFocusedChanged(e);
        InvalidateVisual();
    }
}
