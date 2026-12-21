using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FocusMinecraftLauncher.Presentation.Controls;

namespace FocusMinecraftLauncher.Features.Home.Views;

internal sealed partial class TileSurface
{
    private static readonly ConditionalWeakTable<Grid, BackdropGroup> Backdrops = new();
    private BackdropGroup? _group;

    private void WatchBackdrop()
    {
        if (_group != null || Window.GetWindow(this)?.Content is not Grid root) return;
        _group = Backdrops.GetValue(root, static host => new BackdropGroup(host));
        _group.Add(this);
    }

    private void UnwatchBackdrop()
    {
        _group?.Remove(this);
        _group = null;
        if (_backdrop != null) _backdrop.Background = null;
    }

    // 编辑拖动期间只断开磁贴对动态 Scene 的重复取样，壁纸本身继续播放。
    internal static Action? SuspendSceneSampling(FrameworkElement host)
    {
        if (Window.GetWindow(host)?.Content is not Grid root || !Backdrops.TryGetValue(root, out var group) ||
            !group.HasSurfaces || !root.Children.OfType<WallpaperBackground>().Any(w =>
                w.IsVisible && !w.StaticMode && string.Equals(w.Kind, "scene", StringComparison.OrdinalIgnoreCase)))
            return null;
        return group.Suspend();
    }

    // 每个窗口只监听一次布局变化。合并同一轮布局中的多次通知，复用实际壁纸和取样画刷。
    private sealed class BackdropGroup
    {
        private readonly Grid _root;
        private readonly HashSet<TileSurface> _surfaces = [];
        private bool _suspended;
        public bool HasSurfaces => _surfaces.Count > 0;
        private readonly TilePulse _pending;

        public BackdropGroup(Grid root)
        {
            _root = root;
            _pending = new TilePulse(33, Align);
        }

        public void Add(TileSurface surface)
        {
            if (!_surfaces.Add(surface)) return;
            if (_surfaces.Count == 1) _root.LayoutUpdated += Schedule;
            if (!_suspended) _pending.Start();
        }

        public void Remove(TileSurface surface)
        {
            if (!_surfaces.Remove(surface) || _surfaces.Count > 0) return;
            _root.LayoutUpdated -= Schedule;
            _pending.Stop();
        }

        public Action Suspend()
        {
            _suspended = true;
            _pending.Stop();
            foreach (var surface in _surfaces)
                if (surface._backdrop is { } target) target.Background = null;
            return () =>
            {
                _suspended = false;
                if (HasSurfaces) Align();
            };
        }

        private void Schedule(object? sender, EventArgs args)
        {
            if (!_suspended) _pending.Start();
        }

        private void Align()
        {
            _pending.Stop();
            if (_suspended) return;
            var source = _root.Children.OfType<FrameworkElement>()
                .FirstOrDefault(v => v is BlurImageBackground or WallpaperBackground && v.IsVisible && v.IsLoaded);
            foreach (var surface in _surfaces)
            {
                if (surface._backdrop is not { } target) continue;
                if (source == null || !target.IsVisible || target.ActualHeight <= 0 || target.ActualWidth <= 0)
                {
                    target.Background = null;
                    continue;
                }
                try
                {
                    var rect = target.TransformToVisual(source).TransformBounds(new Rect(target.RenderSize));
                    if (target.Background is VisualBrush existing && existing.Visual == source)
                    {
                        if (existing.Viewbox != rect) existing.Viewbox = rect;
                    }
                    else target.Background = new VisualBrush(source)
                    {
                        AutoLayoutContent = false, ViewboxUnits = BrushMappingMode.Absolute,
                        Viewbox = rect, Stretch = Stretch.Fill
                    };
                }
                catch (InvalidOperationException) { target.Background = null; }
            }
        }
    }
}
