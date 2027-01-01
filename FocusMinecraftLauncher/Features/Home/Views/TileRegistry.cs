using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Features.Home.ViewModels;
using FocusMinecraftLauncher.Presentation.Controls;

namespace FocusMinecraftLauncher.Features.Home.Views;

internal enum FieldKind
{
    Text, Multiline, Toggle, Choice, Number, Slider, Color, File, Font, List, Gradient,
    Instance, Folder, Images, Adapter, Drive, Gpu, Zone
}

internal sealed record TileField(string Key, string Label, string Default = "", FieldKind Kind = FieldKind.Text,
    string Choices = "", double Min = 0, double Max = 100, string Group = "内容",
    Func<HomeTile, bool>? When = null, bool Private = false);

internal sealed record TileContext(HomeTile Tile, HomeViewModel Home, bool Preview);
internal sealed record TileDefinition(HomeTileKind Kind, string Title, string Category, string Icon,
    int Width, int Height, Func<TileContext, FrameworkElement> Factory, TileField[] Fields)
{
    public HomeTile Create() => new(Kind, 0, 0, Width, Height);
}

internal static partial class TileRegistry
{
    private static readonly Dictionary<HomeTileKind, TileDefinition> Definitions = [];
    public static IEnumerable<TileDefinition> All => Definitions.Values;
    public static TileDefinition Get(HomeTileKind kind) => Definitions.GetValueOrDefault(kind) ?? Definitions[HomeTileKind.Unknown];
    private static void Add(HomeTileKind kind, string title, string category, string icon, int width, int height,
        Func<TileContext, FrameworkElement> factory, params TileField[] fields) =>
        Definitions.Add(kind, new(kind, title, category, icon, width, height, factory, fields));

    static TileRegistry()
    {
        RegisterGame();
        RegisterSystem();
        RegisterMedia();
        Add(HomeTileKind.Text, "自定义文本", "装饰", "\uE8D2", 2, 1, c => new DynamicNote(c),
            new TileField("value", "文字", "", FieldKind.Multiline));
        Add(HomeTileKind.Divider, "分隔线", "装饰", "\uE738", 2, 1, TileSurface.Line,
            new("lineOrientation", "方向", "水平", FieldKind.Choice, "水平|垂直"),
            new("lineColor", "颜色", "#99FFFFFF", FieldKind.Color),
            new("lineSize", "粗细", "2", FieldKind.Slider, Min: 1, Max: 24),
            new("lineLength", "长度 (%)", "90", FieldKind.Slider, Min: 1),
            new("dashed", "虚线", "false", FieldKind.Toggle));
        Add(HomeTileKind.Spacer, "空白占位", "装饰", "\uE739", 1, 1, _ => new Border(),
            new TileField("collision", "占用布局空间", "true", FieldKind.Toggle));
        Add(HomeTileKind.Container, "自定义容器", "装饰", "\uECAA", 3, 2, TileSurface.Container,
            new("flow", "子组件排列", "横向", FieldKind.Choice, "横向|纵向|网格"),
            new("columns", "每行数量", "2", FieldKind.Number, Min: 1, Max: 8, When: t => t.Get("flow") == "网格"),
            new("gap", "子组件间距", "8", FieldKind.Slider, Max: 48));
        foreach (var kind in new[] { HomeTileKind.GameNews, HomeTileKind.LauncherNews })
        {
            Add(kind, new HomeTile(kind, 0, 0, 1, 1).Title, "启动器", "\uE8A5", 3, 2, c =>
                {
                    var host = new ContentControl { Content = c.Home, Focusable = false };
                    host.SetResourceReference(ContentControl.ContentTemplateProperty, c.Tile.Kind);
                    return host;
                });
        }
        Add(HomeTileKind.Unknown, "未知组件", "", "\uE9CE", 1, 1, c =>
            TileSurface.Message($"{c.Tile.Title}\n请编辑并重新选择组件"));
    }
}

// 一个实例只持有一份活动租约。暂停先使旧异步操作失效，然后释放该实例的订阅和播放资源。
internal abstract class TileWidget : Grid, IDisposable, ISampleFaultTarget
{
    private static readonly DependencyProperty ViewportActiveProperty = DependencyProperty.RegisterAttached(
        "ViewportActive", typeof(bool), typeof(TileWidget),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.Inherits));

    internal static void SetViewportActive(DependencyObject frame, bool visible)
    {
        if ((bool)frame.GetValue(ViewportActiveProperty) != visible)
            frame.SetValue(ViewportActiveProperty, visible);
    }

    protected bool InViewport => (bool)GetValue(ViewportActiveProperty);
    protected TileContext Context { get; private set; }
    protected HomeTile Tile => Context.Tile;
    protected HomeViewModel Home => Context.Home;
    protected bool Active => _lifetime != null;
    private CancellationTokenSource? _lifetime;
    private bool _disposed;
    internal bool Faulted { get; private set; }
    internal bool Running => Active;

    protected TileWidget(TileContext context)
    {
        Context = context;
        Loaded += LoadedWidget;
        Unloaded += UnloadedWidget;
        IsVisibleChanged += VisibilityChanged;
    }

    // 先停止旧活动，再切换上下文，避免退订时错误使用新的预览状态。
    internal void Rebind(TileContext next, bool restart = false)
    {
        if (_disposed) return;
        if (restart) Stop();
        Context = next;
        if (restart) Sync();
    }

    private void LoadedWidget(object sender, RoutedEventArgs args)
    {
        if (_disposed) return;
        Home.Session.PropertyChanged -= SessionChanged;
        Home.Session.PropertyChanged += SessionChanged;
        RefreshState(true);
    }

    private void UnloadedWidget(object sender, RoutedEventArgs args)
    {
        Home.Session.PropertyChanged -= SessionChanged;
        Stop();
    }

    private void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs args) => Sync();
    private void SessionChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!InViewport) return;
        if (args.PropertyName is nameof(Home.Session.GameRunning) or nameof(Home.Session.LowPowerMode))
            RefreshState(true);
        else if (args.PropertyName is nameof(Home.Session.Accounts) or nameof(Home.Session.DisplayInstance))
            RefreshState(false);
    }

    private void RefreshState(bool sync)
    {
        if (_disposed) return;
        try
        {
            CheckState();
            if (sync) Sync();
        }
        catch (Exception error) { Fail(error); }
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (!_disposed && IsLoaded && (e.Property == ThemeVisuals.WindowActiveProperty || e.Property == ViewportActiveProperty))
            RefreshState(true);
        if (!_disposed && Active && e.Property == ThemeVisuals.MotionAllowedProperty &&
            this is MediaImageTile && Tile.Kind is HomeTileKind.Gif or HomeTileKind.Pet or HomeTileKind.Picture)
        {
            Stop();
            Sync();
        }
    }

    // 游戏运行规则可能刚切入新的主页。保留时钟、低频监控和静态界面，暂停播放器和后台请求。
    private bool PauseForGame => this is not (TileSurface or SystemMonitorTile or SystemTimeWidget)
        && Tile.Kind is not (HomeTileKind.Launch or HomeTileKind.Instance or HomeTileKind.Multiplayer or
            HomeTileKind.Account or HomeTileKind.Versions or HomeTileKind.Settings or HomeTileKind.Recent or
            HomeTileKind.Text or HomeTileKind.Container)
        && !(this is MediaImageTile && Tile.Kind is HomeTileKind.Picture or HomeTileKind.Gif or HomeTileKind.Pet
            && TileResources.Local(Tile.Value.Trim()));

    private void Sync()
    {
        if (_disposed || !IsLoaded || !IsVisible || !InViewport || !ThemeVisuals.GetWindowActive(this) ||
            Home.Session.LaunchTask?.IsRunningGame == true && PauseForGame)
        {
            Stop();
            return;
        }
        if (this is MediaImageTile image && image.UpdatePlaying(Home.Session.LaunchTask?.IsRunningGame == true))
            Stop();
        if (Active) return;
        _lifetime = new();
        try { Resume(_lifetime.Token); }
        catch (Exception ex) { Fail(ex); }
    }

    void ISampleFaultTarget.Fail(Exception error) => Fail(error);

    // 只终止出错的实例。占位保留在原位置，下一次编辑或重新载入时可以重建。
    internal void Fail(Exception error)
    {
        if (_disposed) return;
        Faulted = true;
        System.Diagnostics.Trace.TraceWarning("主页组件 {0} 刷新失败 {1}", Tile.Kind, error.Message);
        Dispose();
        Unavailable("无法显示" + Tile.Title + "，请编辑或恢复默认设置");
    }

    private void Stop()
    {
        if (_lifetime is not { } lifetime)
        {
            // 游戏运行时已暂停的图片仍可作为静态画面显示，之后离开主页才释放它。
            if (this is MediaImageTile image) image.ClearHiddenImage();
            return;
        }
        _lifetime = null;
        try { lifetime.Cancel(); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("{0}", ex.Message); }
        try { Pause(); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("{0}", ex.Message); }
        lifetime.Dispose();
    }

    protected virtual void CheckState() { }
    protected virtual void Resume(CancellationToken token) { }
    protected virtual void Pause() { }
    protected virtual void Release() { }
    protected void Unavailable(string message)
    {
        Children.Clear();
        var note = TileSurface.Message(message);
        SetColumnSpan(note, Math.Max(ColumnDefinitions.Count, 1));
        SetRowSpan(note, Math.Max(RowDefinitions.Count, 1));
        Children.Add(note);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Home.Session.PropertyChanged -= SessionChanged;
        Stop();
        try { Release(); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("{0}", ex.Message); }
        GC.SuppressFinalize(this);
    }
}
