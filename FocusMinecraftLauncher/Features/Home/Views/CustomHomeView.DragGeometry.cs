using System.Windows;
using FocusMinecraftLauncher.Features.Home.Models;

namespace FocusMinecraftLauncher.Features.Home.Views;

public partial class CustomHomeView
{
    // HomeTile 的小数坐标、尺寸约束来自字符串选项。一次拖动期间只解析一次固定几何信息。
    private sealed class TileRects
    {
        public HomeTile[] Tiles { get; }
        public Rect[] Boxes { get; }
        public bool[] Collides { get; }

        public TileRects(HomeTile[] tiles) : this(tiles,
            Array.ConvertAll(tiles, t => new Rect(t.X, t.Y, t.W, t.H)),
            Array.ConvertAll(tiles, t => t.Collides)) { }

        private TileRects(HomeTile[] tiles, Rect[] boxes, bool[] collides)
        {
            Tiles = tiles;
            Boxes = boxes;
            Collides = collides;
        }

        public TileRects Copy() => new(Tiles, (Rect[])Boxes.Clone(), Collides);

        public Rect Envelope()
        {
            var bounds = Rect.Empty;
            foreach (var box in Boxes) bounds.Union(box);
            return bounds;
        }

        public bool Fits(TileRects others, bool allowSwap, out HomeTile? swap)
        {
            swap = null;
            if (Boxes.Length == 0) return false;
            static bool Crosses(Rect a, Rect b) =>
                a.Left < b.Right - .0001 && b.Left < a.Right - .0001 &&
                a.Top < b.Bottom - .0001 && b.Top < a.Bottom - .0001;
            for (int i = 0; i < Boxes.Length; i++)
            {
                if (!Collides[i]) continue;
                var box = Boxes[i];
                for (int j = 0; j < i; j++)
                    if (Collides[j] && Crosses(box, Boxes[j])) return false;
                for (int j = 0; j < others.Boxes.Length; j++)
                {
                    if (!others.Collides[j] || !Crosses(box, others.Boxes[j])) continue;
                    var other = others.Tiles[j];
                    if (!allowSwap || Boxes.Length != 1 || other.Flag("lockPosition") ||
                        other.Free || Tiles[i].Free || swap != null || box != others.Boxes[j]) return false;
                    swap = other;
                }
            }
            return true;
        }
    }

    private readonly record struct DragTarget(double Dx, double Dy, bool Aspect, bool Precise,
        double? GuideX, double? GuideY, double UnitX, double UnitY);

    private sealed class DragPreview
    {
        private readonly TileRects _initial;
        private DragSpace? _space;
        private HomeTile[]? _precise;
        public Grip Grip { get; }
        public bool SnapGrid { get; }
        public Rect Area { get; }
        public TileRects Obstacles { get; }
        public TileRects Current { get; private set; }
        public DragTarget? Last { get; set; }
        public Rect Bounds { get; private set; } = Rect.Empty;
        public bool Valid { get; private set; }
        public bool Swap { get; private set; }
        public bool Avoided { get; private set; }
        public bool ActionChanged { get; private set; }

        public DragPreview(HomeTile[] items, HomeTile[] obstacles, Grip grip)
        {
            _initial = new TileRects(items);
            Current = _initial.Copy();
            Obstacles = new TileRects(obstacles);
            Grip = grip;
            SnapGrid = !items.Any(t => t.Free);
            Area = _initial.Envelope();
        }

        private void Move(Vector offset)
        {
            for (int i = 0; i < Current.Boxes.Length; i++)
            {
                var box = _initial.Boxes[i];
                // 与 HomeTile.Place 保存的五位小数精度一致。
                box.X = Math.Round(box.X + offset.X, 5);
                box.Y = Math.Round(box.Y + offset.Y, 5);
                Current.Boxes[i] = box;
            }
        }

        public void Update(DragTarget target, bool allowSwap, bool avoidOccupied)
        {
            var previous = (Valid, Swap, Avoided);
            var desired = new Vector(target.Dx, target.Dy);
            if (Grip.Resize)
            {
                var items = _initial.Tiles;
                if (target.Precise)
                    items = _precise ??= items.Select(t => t.Precise ? t :
                        t.With("precise", "true").Place(t.X, t.Y, t.W, t.H)).ToArray();
                Current = new TileRects(TransformSelection(items, desired.X, desired.Y, Grip, target.Aspect));
            }
            else Move(desired);

            Valid = Current.Fits(Obstacles, allowSwap && !Grip.Resize, out var swap);
            Avoided = false;
            if (!Valid && !Grip.Resize && avoidOccupied)
            {
                _space ??= new DragSpace(Area, _initial, Obstacles);
                if (_space.Nearest(desired, target.UnitX, target.UnitY) is { } free)
                {
                    Move(free);
                    Valid = Avoided = Current.Fits(Obstacles, false, out swap);
                    if (!Valid) Move(desired);
                }
            }
            Swap = Valid && swap != null;
            ActionChanged = Bounds.IsEmpty || previous != (Valid, Swap, Avoided);
            Bounds = Current.Envelope();
        }

        // 普通平移只在松手时写入选项字典，提交仍按此时画布上的实际组件复核。
        public HomeTile[] Materialize()
        {
            if (Grip.Resize) return Current.Tiles;
            var tiles = new HomeTile[Current.Boxes.Length];
            for (int i = 0; i < tiles.Length; i++)
            {
                var box = Current.Boxes[i];
                tiles[i] = PlaceExact(_initial.Tiles[i], box.X, box.Y, box.Width, box.Height);
            }
            return tiles;
        }
    }

    // 每对磁贴的相交条件对应一个禁止平移的开区间。以起点为原点，移动时可复用同一组区间。
    private sealed class DragSpace
    {
        private const double Epsilon = .0001;
        private readonly List<Rect> _excluded = [];
        private readonly double[] _columns;
        private readonly double _minY, _maxY;

        public DragSpace(Rect bounds, TileRects moving, TileRects others)
        {
            double minX = -bounds.Left, maxX = HomeTileLayout.Columns - bounds.Right;
            _minY = -bounds.Top;
            _maxY = HomeTileLayout.Rows - bounds.Bottom;
            var columns = new HashSet<double>();
            for (int i = 0; i < moving.Boxes.Length; i++)
            {
                if (!moving.Collides[i]) continue;
                var tile = moving.Boxes[i];
                for (int j = 0; j < others.Boxes.Length; j++)
                {
                    if (!others.Collides[j]) continue;
                    var obstacle = others.Boxes[j];
                    var range = new Rect(obstacle.Left - tile.Right, obstacle.Top - tile.Bottom,
                        tile.Width + obstacle.Width, tile.Height + obstacle.Height);
                    if (range.Left >= maxX || range.Right <= minX || range.Top >= _maxY || range.Bottom <= _minY) continue;
                    _excluded.Add(range);
                    if (range.Left >= minX) columns.Add(range.Left);
                    if (range.Right <= maxX) columns.Add(range.Right);
                }
            }
            _excluded.Sort((a, b) => a.Top.CompareTo(b.Top));
            _columns = columns.ToArray();
            Array.Sort(_columns);
        }

        public Vector? Nearest(Vector desired, double unitX, double unitY)
        {
            double best = double.PositiveInfinity;
            Vector offset = default;
            void Consider(double x)
            {
                double up = desired.Y, down = desired.Y;
                foreach (var r in _excluded)
                {
                    if (r.Top >= down - Epsilon) break;
                    if (x > r.Left + Epsilon && x < r.Right - Epsilon && r.Bottom > down + Epsilon) down = r.Bottom;
                }
                if (down > desired.Y)
                {
                    for (int i = _excluded.Count - 1; i >= 0; i--)
                    {
                        var r = _excluded[i];
                        if (x > r.Left + Epsilon && x < r.Right - Epsilon && r.Bottom > up + Epsilon && r.Top < up - Epsilon)
                            up = r.Top;
                    }
                }
                bool canUp = up >= _minY - Epsilon, canDown = down <= _maxY + Epsilon;
                if (!canUp && !canDown) return;
                double y = canUp && (!canDown || desired.Y - up < down - desired.Y) ? up : down;
                double distance = new Vector((x - desired.X) * unitX, (y - desired.Y) * unitY).LengthSquared;
                if (distance >= best) return;
                best = distance;
                offset = new Vector(x, y);
            }

            // 从指针向左右查找，已有更近落点时停止，不为每一帧重新排序。
            Consider(desired.X);
            int right = Array.BinarySearch(_columns, desired.X);
            if (right < 0) right = ~right;
            int left = right - 1;
            while (left >= 0 || right < _columns.Length)
            {
                double x = right == _columns.Length || left >= 0 && desired.X - _columns[left] <= _columns[right] - desired.X
                    ? _columns[left--] : _columns[right++];
                double horizontal = (x - desired.X) * unitX;
                if (horizontal * horizontal >= best) break;
                Consider(x);
            }
            return double.IsFinite(best) ? offset : null;
        }
    }
}
