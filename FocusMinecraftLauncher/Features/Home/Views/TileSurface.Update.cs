using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Effects;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Presentation.Controls;

namespace FocusMinecraftLauncher.Features.Home.Views;

internal sealed partial class TileSurface
{
    private IDisposable? _conditionClock;
    private long _minute;

    internal bool HasError => Faulted || _widget is TileWidget { Faulted: true } ||
        _widget is UniformGrid grid && grid.Children.OfType<TileSurface>().Any(c => c.HasError);

    // 复用已有表面。只更新发生变化的层，位置/尺寸交给外层画布和正常的 SizeChanged。
    internal bool TryUpdate(HomeTile next, bool preview)
    {
        var old = Tile;
        if (HasError || next.Id != old.Id || next.Kind != old.Kind || next.UnknownType != old.UnknownType) return false;
        bool mode = Context.Preview != preview;
        if (!mode && ReferenceEquals(next,old)) return true;

        try
        {
            var changes = old.Options.Keys.Union(next.Options.Keys)
                .Where(k => old.Options.GetValueOrDefault(k) != next.Options.GetValueOrDefault(k))
                .ToHashSet(StringComparer.Ordinal);
            bool Changed(string prefix) => changes.Any(k => k.StartsWith(prefix,StringComparison.Ordinal));
            if (mode || Changed("click") || Changed("double") || Changed("parallax") || Changed("spotlight") ||
                changes.Overlaps(["mouse","motion","hover","useSound","soundPath"]))
                CancelInput();

            var updated = new TileContext(next, Home, preview);
            Rebind(updated, mode && _images.Any(i => i.Image.Source == null));
            if (mode || changes.Overlaps(["mouse","tip","click","title","motion","useSound","soundPath"])) ConfigureInput();
            if (old.Transparency != next.Transparency || old.Radius != next.Radius ||
                changes.Overlaps(["visible","angle","opacity","padding","contentAlpha","corner","blur","stops","launchShape"]) ||
                Changed("bg") || Changed("round") || Changed("border") || Changed("shadow")) ApplySurface();

            bool replace = old.Value != next.Value || old.FontSize != next.FontSize || old.FitImage != next.FitImage ||
                old.Ink != next.Ink || changes.Overlaps(["showContent","density","showValue","showButtons","stack",
                    "alignX","alignY","motion"]) || Changed("body") || Changed("button") || Changed("value");
            bool widgetChange = TileRegistry.Get(next.Kind).Fields.Any(f => changes.Contains(f.Key)) ||
                changes.Contains("gameIdRoot");
            if (next.Kind == HomeTileKind.Container)
            {
                replace |= (old.Children.Length == 0) != (next.Children.Length == 0);
                if (!replace && _widget is UniformGrid grid &&
                    (mode || widgetChange || !ReferenceEquals(old.Children,next.Children))) UpdateChildren(grid);
            }
            else if (widgetChange && _widget is GameModelTile)
                replace |= changes.Overlaps(["skinMode","skin","model","cape","modelDrag"]);
            else if (widgetChange && _widget is MediaImageTile)
                replace |= changes.Overlaps(["slides","slideMode","slideSeconds","wallUrl","wallCache","wallCycle",
                    "gifPause","gifSpeed","gifLoop","petInteraction","petFrames","petAction","spriteFps"]);
            else replace |= widgetChange;

            if (!replace && _widget is TileWidget retained)
            {
                bool restart = mode && retained is MediaImageTile or MediaPlayerTile or MediaQuoteTile
                    or MediaSpectrumTile or GameServerTile or GameLaunchTile or SystemWeatherTile;
                retained.Rebind(updated, restart);
                if (retained is GameModelTile model && (mode || widgetChange)) model.RefreshView(old);
                if (retained is MediaImageTile image && widgetChange) image.RefreshView();
            }

            if (replace || changes.Overlaps(["showIcon","showTitle","showSubtitle","order","gapInner"]) ||
                Changed("icon") || Changed("title") || Changed("subtitle"))
                BuildParts(replace,changes);
            CheckState();
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("更新主页组件失败 {0}: {1}", next.Kind, ex.Message);
            return false;
        }
    }

    private void ApplySurface()
    {
        _rotation.Angle = Tile.Num("angle",0,-180,180);
        _layer.Opacity = Tile.Num("opacity",100,0,100) / 100 * (Tile.Flag("visible",true) ? 1 : .4);
        _content.Opacity = Tile.Num("contentAlpha",100,0,100) / 100;
        PaintPlate();
        // 完全不透明的自定义纯色底会遮住整个取样层，跳过对动态壁纸的额外绘制。
        var covered = Tile.Get("bg") == "纯色" && _plate.Opacity == 1 &&
            _plate.Background is SolidColorBrush { Color.A: 255, Opacity: 1 };
        double blur = SystemParameters.HighContrast || covered ? 0 : Tile.Num("blur",0,0,40);
        if (blur > 0)
        {
            if (_backdrop == null)
            {
                _backdrop = new Border { IsHitTestVisible = false, Effect = new BlurEffect() };
                _clip.Children.Insert(0,_backdrop);
                if (Active) WatchBackdrop();
            }
            if (_backdrop.Effect is BlurEffect effect && effect.Radius != blur) effect.Radius = blur;
        }
        else if (_backdrop != null)
        {
            UnwatchBackdrop();
            _clip.Children.Remove(_backdrop);
            _backdrop = null;
        }
        ClipCorners();
        FitPadding();
    }

    private void FitPadding()
    {
        double limit = Math.Max(0,(Math.Min(_clip.ActualWidth,_clip.ActualHeight) - 24) / 2);
        var inset = new Thickness(Math.Min(limit, Tile.Num("padding",TileRegistry.DefaultPadding(Tile.Kind),0,64)));
        if (_content.Margin != inset) _content.Margin = inset;
    }

    private void BuildParts(bool replace, HashSet<string>? changes = null)
    {
        var t = Tile;
        if (replace)
        {
            ReleaseWidget();
            if (t.Flag("showContent",true))
            {
                _widget = TileRegistry.Get(t.Kind).Factory(Context);
                if (TileTypography.Family(t.Get("bodyFont")) is { } font) TextElement.SetFontFamily(_widget,font);
                if (t.Num("bodySize") > 0) TextElement.SetFontSize(_widget,t.Num("bodySize",16,12,128));
                if (t.Get("bodyColor").Length > 0 && !SystemParameters.HighContrast)
                    TextElement.SetForeground(_widget,new SolidColorBrush(TileResources.Color(t.Get("bodyColor"),Colors.White)));
            }
        }

        var existing = _parts.ToDictionary(x => x.Name,x => x.Element);
        _parts.Clear();
        foreach (var part in t.Get("order").Split('\n',StringSplitOptions.TrimEntries).Concat(["图标","标题","副标题","内容"]).Distinct())
        {
            bool refresh = part switch
            {
                "图标" => changes == null || changes.Contains("showIcon") || changes.Any(k => k.StartsWith("icon",StringComparison.Ordinal)),
                "标题" => changes == null || changes.Contains("showTitle") || changes.Any(k => k.StartsWith("title",StringComparison.Ordinal)),
                "副标题" => changes == null || changes.Contains("showSubtitle") || changes.Any(k => k.StartsWith("subtitle",StringComparison.Ordinal)),
                "内容" => replace,
                _ => false
            };
            refresh |= part is "标题" or "副标题" && changes?.Overlaps(["alignX","alignY"]) == true;
            if (!refresh && existing.Remove(part,out var current))
            {
                _parts.Add((part,current));
                continue;
            }
            if (part == "图标") _images.RemoveAll(item => item.Image.Parent is Grid);
            FrameworkElement? element = part switch
            {
                "图标" when t.Flag("showIcon") => Icon(),
                "标题" when t.Flag("showTitle") => TileTypography.Label(t,"title",string.IsNullOrWhiteSpace(t.Get("title")) ? t.Title : t.Get("title")),
                "副标题" when t.Flag("showSubtitle") => TileTypography.Label(t,"subtitle",t.Get("subtitle")),
                "内容" => _widget,
                _ => null
            };
            if (element == null) continue;
            var wrapper = new Grid { Children = { element }, ClipToBounds = true };
            _parts.Add((part,wrapper));
            _content.Children.Add(wrapper);
        }
        foreach (var obsolete in existing.Values) _content.Children.Remove(obsolete);
        _arranged = null;
        ArrangeParts();
    }

    private void UpdateChildren(UniformGrid grid)
    {
        var previous = grid.Children.OfType<TileSurface>().ToDictionary(x => x.Tile.Id);
        grid.Columns = Tile.Get("flow") switch { "纵向" => 1, "网格" => Tile.Int("columns",2,1,8), _ => Tile.Children.Length };
        int index = 0;
        foreach (var child in Tile.Children)
        {
            FrameworkElement element;
            if (previous.TryGetValue(child.Id,out var found) && found.TryUpdate(child,Context.Preview))
                element = found;
            else element = Create(new(child,Home,Context.Preview));
            element.Margin = new Thickness(Tile.Num("gap",8,0,48)/2);
            int current = grid.Children.IndexOf(element);
            if (current != index)
            {
                if (current >= 0) grid.Children.RemoveAt(current);
                grid.Children.Insert(index,element);
            }
            index++;
        }
        while (grid.Children.Count > index)
        {
            if (grid.Children[index] is IDisposable old) old.Dispose();
            grid.Children.RemoveAt(index);
        }
    }

    protected override void CheckState()
    {
        // 账号和游戏状态由会话事件驱动，只有按时间显示的组件需要时钟。
        bool conditional = !Context.Preview && Tile.Flag("visible", true) && Tile.Flag("whenClock");
        if (conditional && InViewport && IsLoaded && ThemeVisuals.GetWindowActive(this))
        {
            _conditionClock ??= SystemSampler.Subscribe(1,_ =>
            {
                long minute = DateTime.Now.Ticks / TimeSpan.TicksPerMinute;
                if (_minute == minute) return;
                _minute = minute;
                UpdateVisibility();
            });
        }
        else StopConditionClock();
        UpdateVisibility();
    }

    private void UpdateVisibility()
    {
        var visible = Context.Preview || Tile.Flag("visible",true) &&
            (!TileCondition.Enabled(Tile) || TileCondition.Matches(Context));
        var state = visible ? Visibility.Visible : Visibility.Collapsed;
        if (Visibility != state) Visibility = state;
    }

    private void StopConditionClock()
    {
        _conditionClock?.Dispose();
        _conditionClock = null;
    }
}
