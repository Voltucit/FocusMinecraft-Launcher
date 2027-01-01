using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Features.Home.ViewModels;
using FocusMinecraftLauncher.Presentation.Controls;
using FocusMinecraftLauncher.Preview;
using FluentButton = Wpf.Ui.Controls.Button;

namespace FocusMinecraftLauncher.Features.Home.Views;

internal static partial class TileRegistry
{
    private static void RegisterGame()
    {
        const string png = "PNG 皮肤|*.png";
        var game = new TileField("gameId", "游戏实例", Kind: FieldKind.Instance);
        var icons = new TileField("gameIcons", "显示实例图标", "true", FieldKind.Toggle);
        var sort = new TileField("gameSort", "排序", "默认", FieldKind.Choice, "默认|名称|收藏优先|最近启动|游玩时长");
        Add(HomeTileKind.Launch, "游戏启动", "游戏", "\uE768", 3, 1, c => new GameLaunchTile(c),
            game, new TileField("launchLabel", "按钮文字", "开始游戏"),
            icons with { Default = "false" }, new TileField("showGameName", "显示实例名称", "true", FieldKind.Toggle),
            new TileField("launchMotion", "启动动画", "true", FieldKind.Toggle, Group: "动画", When: t => t.Flag("motion",true)),
            new TileField("launchEffect", "启动效果", "滑入", FieldKind.Choice, "滑入|淡入|缩放", Group: "动画",
                When: t => t.Flag("motion",true) && t.Flag("launchMotion", true)));
        Add(HomeTileKind.Versions, "版本选择", "游戏", "\uE8FD", 2, 1, c => new GameListTile(c),
            new TileField("gameView", "展示方式", "卡片", FieldKind.Choice, "卡片|下拉|列表"),
            sort, new TileField("gameFilter", "名称、版本或加载器"), new TileField("favorites", "只看收藏", "false", FieldKind.Toggle), icons);
        Add(HomeTileKind.Settings, "版本设置", "游戏", "\uE713", 1, 1, SettingsButton);
        Add(HomeTileKind.Account, "玩家信息", "游戏", "\uE77B", 2, 1, c => new GameAccountTile(c),
            new TileField("avatar", "显示头像", "true", FieldKind.Toggle),
            new TileField("playerName", "显示用户名", "true", FieldKind.Toggle),
            new TileField("accountKind", "显示账号类型", "true", FieldKind.Toggle),
            new TileField("accountSwitch", "允许切换账号", "true", FieldKind.Toggle));
        Add(HomeTileKind.PlayerModel, "3D 玩家模型", "游戏", "\uE7B8", 2, 3, c => new GameModelTile(c),
            new TileField("skinMode", "皮肤", "当前玩家", FieldKind.Choice, "当前玩家|自定义"),
            new TileField("skin", "皮肤 PNG", "", FieldKind.File, png, When: t => t.Get("skinMode") == "自定义", Private: true),
            new TileField("model", "模型", "自动", FieldKind.Choice, "自动|标准|纤细"),
            new TileField("cape", "显示玩家披风", "true", FieldKind.Toggle, When: t => t.Get("skinMode") != "自定义"),
            new TileField("pose", "动作", "行走", FieldKind.Choice, "静止|行走"),
            new TileField("spin", "自动旋转（度/秒）", "0", FieldKind.Slider, Min: -90, Max: 90),
            new TileField("yaw", "水平视角", "-25", FieldKind.Slider, Min: -180, Max: 180),
            new TileField("pitch", "俯仰视角", "10", FieldKind.Slider, Min: -60, Max: 60),
            new TileField("modelZoom", "缩放（%）", "100", FieldKind.Slider, Min: 40, Max: 240),
            new TileField("modelDrag", "允许拖动旋转", "true", FieldKind.Toggle, Group: "交互"));
        Add(HomeTileKind.Recent, "最近游玩", "游戏", "\uE81C", 3, 2, c => new GameListTile(c),
            new TileField("recentCount", "显示数量", "3", FieldKind.Number, Min: 1, Max: 20),
            sort with { Default = "最近启动", Choices = "最近启动|游玩时长|名称" }, icons,
            new TileField("showLastStart", "显示最近启动时间", "true", FieldKind.Toggle),
            new TileField("showPlayTime", "显示累计游玩时长", "true", FieldKind.Toggle));
        Add(HomeTileKind.Instance, "游戏实例", "游戏", "\uE7FC", 2, 1, c => new GameLaunchTile(c),
            game, new TileField("gameName", "自定义名称"), icons,
            new TileField("gameIcon", "替换实例图标", Kind: FieldKind.File, When: t => t.Flag("gameIcons", true), Private: true),
            new TileField("gameCover", "封面", Kind: FieldKind.File, Private: true),
            new TileField("showVersion", "显示版本信息", "true", FieldKind.Toggle));
        Add(HomeTileKind.Server, "服务器状态", "游戏", "\uE968", 3, 1, c => new GameServerTile(c),
            new TileField("server", "Java 版服务器地址", Private: true),
            new TileField("port", "端口", "25565", FieldKind.Number, Min: 1, Max: 65535),
            new TileField("serverIcon", "显示服务器图标", "true", FieldKind.Toggle),
            new TileField("motd", "显示 MOTD", "true", FieldKind.Toggle),
            new TileField("online", "显示在线人数", "true", FieldKind.Toggle),
            new TileField("ping", "显示延迟", "true", FieldKind.Toggle),
            new TileField("pingSeconds", "刷新间隔（秒）", "60", FieldKind.Number, Min: 15, Max: 3600));
        Add(HomeTileKind.Multiplayer, "好友联机", "游戏", "\uE716", 3, 1, c => new GameRoomTile(c),
            new TileField("roomCount", "显示成员人数", "true", FieldKind.Toggle));
    }

    private static FrameworkElement SettingsButton(TileContext context)
    {
        var icon = new System.Windows.Shapes.Path { Data = Geometry.Parse("M2,5 H7 M11,5 H18 M7,2 V8 M2,15 H12 M16,15 H18 M12,12 V18") };
        icon.SetResourceReference(FrameworkElement.StyleProperty, "ActionIcon");
        var label = new GameLabel(context.Tile, icon);
        label.Update(context.Tile, "版本设置", "");
        var button = new FluentButton { Content = label, Command = context.Home.OpenInstanceSettings, Padding = new Thickness(4,2,4,2) };
        button.SetResourceReference(FrameworkElement.StyleProperty, "TileAction");
        button.SetBinding(FrameworkElement.ToolTipProperty, new Binding(nameof(context.Home.InstanceSettingsHint)) { Source = context.Home });
        ToolTipService.SetShowOnDisabled(button, true);
        AutomationProperties.SetName(button, "版本设置");
        return button;
    }

    internal static bool SelectInstance(HomeViewModel home, string id, bool launch)
    {
        if (!home.CanChangeIdentity) return false;
        var session = home.Session;
        if (!string.IsNullOrEmpty(id))
        {
            var target = session.Instances.FirstOrDefault(i => i.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (target == null) return false;
            var changed = session.CurrentInstance != target;
            session.CurrentInstance = target;
            if (session.CurrentInstance != target) return false;
            if (!launch && changed) session.NotifyInstanceSwitched(target);
        }
        if (!launch) return session.CurrentInstance != null;
        if (!home.Primary.CanExecute(null)) return false;
        home.Primary.Execute(null);
        return true;
    }
}

// 宽度不足时先把图标移到上方，再隐藏次要行。使用实际可用尺寸排版，不缩放整张卡片。
internal sealed class GameLabel : Grid
{
    internal TextBlock NameLine { get; } = new() { FontWeight = FontWeights.SemiBold };
    internal TextBlock Detail { get; } = new() { FontSize = 12, Opacity = .85 };
    private readonly FrameworkElement? _icon;
    private readonly TextBlock _fallback = new()
    {
        FontFamily = new FontFamily("Segoe MDL2 Assets"), Visibility = Visibility.Collapsed,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly StackPanel _words = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly bool _play;

    internal GameLabel(HomeTile tile, FrameworkElement? icon, bool play = false)
    {
        _play = play;
        _icon = icon;
        ClipToBounds = true;
        ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        ColumnDefinitions.Add(new());
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new());
        foreach (var text in new[] { NameLine, Detail })
        {
            text.TextAlignment = TextAlignment.Center;
            text.TextTrimming = TextTrimming.CharacterEllipsis;
            if (play) text.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryForeground");
            _words.Children.Add(text);
        }
        if (tile.Flag("valueFirst"))
        {
            _words.Children.Remove(Detail);
            _words.Children.Insert(0,Detail);
        }
        TileTypography.Apply(NameLine, tile, "button");
        TileTypography.Apply(Detail, tile, "value");
        if (icon != null) Children.Add(icon);
        _fallback.Text = TileRegistry.Get(tile.Kind).Icon;
        if (play) _fallback.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryForeground");
        SetColumn(_fallback, 1);
        SetRow(_fallback, 1);
        Children.Add(_fallback);
        Children.Add(_words);
        SetColumn(_words, 1);
        SetRow(_words, 1);
        SizeChanged += (_, _) => Fit(tile);
    }

    internal void Update(HomeTile tile, string name, string detail)
    {
        NameLine.Text = name;
        Detail.Text = tile.Flag("showValue", true) ? detail : "";
        Fit(tile);
    }

    private void Fit(HomeTile tile)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        bool settings = tile.Kind == HomeTileKind.Settings;
        bool mini = width < (settings ? 60 : 54) || height < 19;
        bool useIcon = mini && _icon != null && _icon is not Image { Source: null };
        _words.Visibility = mini ? Visibility.Collapsed : Visibility.Visible;
        _fallback.Visibility = mini && !useIcon ? Visibility.Visible : Visibility.Collapsed;
        if (mini) _fallback.FontSize = Math.Clamp(Math.Min(width,height) - 3, 12, 22);
        bool stack = !mini && (settings ? height >= 46 : height >= 78 &&
            (tile.Get("stack") == "垂直" || width < 133 && tile.Get("stack") != "水平"));
        if (_icon is { } icon)
        {
            bool hasText = !mini && (NameLine.Text.Length != 0 || Detail.Text.Length != 0);
            var size = Math.Clamp(Math.Min(width / (stack || !hasText ? 1.5 : 4), height * (stack ? .44 : .78)), 0, settings ? 20 : 44);
            icon.Width = icon.Height = size;
            icon.Margin = stack ? new Thickness(0, 0, 0, 3) : new Thickness(0, 0, hasText ? 8 : 0, 0);
            icon.Visibility = (mini ? useIcon : !hasText || size >= 16 && (stack || width >= 100)) ? Visibility.Visible : Visibility.Collapsed;
            icon.HorizontalAlignment = HorizontalAlignment.Center;
            icon.VerticalAlignment = VerticalAlignment.Center;
            SetRow(icon, stack ? 0 : 1);
            SetColumn(icon, stack || !hasText ? 1 : 0);
            if (stack && icon.Visibility == Visibility.Visible) height -= size + 3;
        }
        if (tile.Get("buttonSize") == "")
            NameLine.FontSize = _play && width > 154 && height >= 48 ? 22 : width < 94 || height < 32 ? 12 : 15;
        NameLine.Visibility = NameLine.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Detail.Visibility = Detail.Text.Length > 0 && (NameLine.Text.Length == 0 || height >= (NameLine.FontSize + Detail.FontSize) * 1.42)
            ? Visibility.Visible : Visibility.Collapsed;
    }
}

internal abstract class GameWidget(TileContext context) : TileWidget(context)
{
    protected bool Interactive => Active && !Context.Preview && Tile.Flag("showButtons", true);

    protected FluentButton ButtonFor(FrameworkElement content, string title, Action click)
    {
        var button = new FluentButton { Content = content, Padding = new Thickness(6, 3, 6, 3), ToolTip = title };
        button.SetResourceReference(StyleProperty, "TileAction");
        AutomationProperties.SetName(button, title);
        button.Click += (_, _) => { if (Interactive) click(); };
        return button;
    }

    protected void Mount(FrameworkElement content, string title, Action click)
    {
        if (Tile.Flag("showButtons", true)) Children.Add(ButtonFor(content, title, click));
        else Children.Add(content);
    }
}

internal sealed class GameAccountTile : GameWidget
{
    private readonly GameLabel _label;
    private readonly bool _allowSwitch;
    private Popup? _popup;

    internal GameAccountTile(TileContext context) : base(context)
    {
        var head = new PlayerHead();
        head.SetBinding(PlayerHead.SourceProperty, new Binding("Session.CurrentAccount.HeadImage") { Source = Home });
        _label = new GameLabel(Tile, Tile.Flag("avatar", true) ? head : null);
        _allowSwitch = Tile.Flag("accountSwitch", true);
        Mount(_label, _allowSwitch ? "皮肤披风、账号资料、账号切换" : "皮肤披风、账号资料", ToggleActions);
        if (!_allowSwitch && Children[0] is FluentButton button)
            button.SetBinding(IsEnabledProperty, new Binding(nameof(Home.HasCurrentAccount)) { Source = Home });
    }

    private void ToggleActions()
    {
        _popup ??= CreatePopup();
        _popup.IsOpen = !_popup.IsOpen;
    }

    // 不在磁贴内部展开，避免小尺寸、圆角裁剪或相邻磁贴遮挡账号操作。
    private Popup CreatePopup()
    {
        var actions = new AccountActionsView { DataContext = Home, ShowSwitch = _allowSwitch, IsOpen = true };
        var panel = new Border { Child = actions, Padding = new Thickness(6) };
        panel.SetResourceReference(Border.BackgroundProperty, "PopupSurface");
        panel.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        panel.SetResourceReference(Border.BorderThicknessProperty, "OutlineThickness");
        panel.SetResourceReference(Border.CornerRadiusProperty, "Radius16");
        var popup = new Popup
        {
            PlacementTarget = this, Placement = PlacementMode.Bottom, VerticalOffset = 4,
            StaysOpen = false, AllowsTransparency = true, Child = panel
        };
        actions.AttachPopup(popup);
        popup.Opened += (_, _) => actions.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        popup.Closed += (_, _) => actions.CloseMenus();
        actions.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            popup.IsOpen = false;
            e.Handled = true;
            if (Children[0] is FluentButton button) button.Focus();
        };
        return popup;
    }

    private void Refresh(object? sender, PropertyChangedEventArgs e)
    {
        if (sender == Home && e.PropertyName is not (null or "" or nameof(Home.PlayerName))) return;
        string name = Tile.Flag("playerName", true) ? Home.PlayerName : "";
        string detail = Tile.Flag("accountKind", true) ? Home.Session.CurrentAccount?.Kind ?? "" : "";
        if (Home.AccountState.Length > 0) detail = Home.AccountState;
        _label.Update(Tile, name, detail);
    }
    protected override void Resume(CancellationToken token)
    {
        Home.PropertyChanged += Refresh;
        Refresh(null, new(null));
    }
    protected override void Pause()
    {
        Home.PropertyChanged -= Refresh;
        if (_popup != null) _popup.IsOpen = false;
    }
}

internal sealed class GameLaunchTile : GameWidget
{
    private readonly Image _icon = new();
    private readonly GameLabel _label;
    private readonly bool _play;
    private PreviewInstance? _observed;
    private ImageSource? _customIcon;
    private bool _wasStarting;

    internal GameLaunchTile(TileContext context) : base(context)
    {
        _play = Tile.Kind == HomeTileKind.Launch;
        _label = new GameLabel(Tile, Tile.Flag("gameIcons", !_play) ? _icon : null, _play);
        if (_play && Tile.Get("density") == "详细") _label.Detail.FontWeight = FontWeights.SemiBold;
        Mount(_label, "启动游戏", () =>
        {
            if (Missing || !TileRegistry.SelectInstance(Home, Tile.Get("gameId"), true))
                Home.Session.NotifyTask(Missing ? "找不到绑定的游戏，请重新选择实例。" : "当前暂时无法启动游戏。", true);
        });
    }

    private PreviewInstance? Target
    {
        get
        {
            var id = Tile.Get("gameId");
            if (id.Length == 0) return _play ? Home.DisplayInstance : null;
            var root = Tile.Get("gameIdRoot");
            return Home.Session.DisplayInstances.FirstOrDefault(i => i.Id.Equals(id, StringComparison.OrdinalIgnoreCase) &&
                (root.Length == 0 || root.Equals(i.Root, StringComparison.OrdinalIgnoreCase)));
        }
    }

    private bool Missing => Target == null && (!_play || Tile.Get("gameId") != "");

    protected override void Resume(CancellationToken token)
    {
        Home.PropertyChanged += Refresh;
        Refresh(null, new(null));
        if (!_play && Tile.Get("gameCover") is { Length: > 0 } cover) Load(cover, true, token);
        if (!_play && Tile.Flag("gameIcons", true) && Tile.Get("gameIcon") is { Length: > 0 } icon) Load(icon, false, token);
    }

    private async void Load(string source, bool cover, CancellationToken token)
    {
        try
        {
            if (Context.Preview && !TileResources.Local(source)) return;
            var image = await TileResources.ImageAsync(source, token, edge: cover ? TileResources.EdgeFor(this) : 256);
            if (token.IsCancellationRequested) return;
            if (cover) Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill, Opacity = .6 };
            else _icon.Source = _customIcon = image;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { if (!token.IsCancellationRequested) ToolTip = cover ? "封面不可用" : "实例图标不可用"; }
    }

    private void Observe(PreviewInstance? instance)
    {
        if (ReferenceEquals(instance, _observed)) return;
        if (_observed != null) _observed.PropertyChanged -= Refresh;
        _observed = instance;
        if (_observed != null) _observed.PropertyChanged += Refresh;
    }

    private System.Windows.Threading.DispatcherOperation? _refresh;
    private void Refresh(object? sender, PropertyChangedEventArgs e)
    {
        if (sender == Home && e.PropertyName is not (null or "" or nameof(Home.PrimaryText) or nameof(Home.LaunchHint))) return;
        if (sender == null) RefreshButton();
        else _refresh ??= Dispatcher.InvokeAsync(RefreshButton, System.Windows.Threading.DispatcherPriority.Render);
    }

    private void RefreshButton()
    {
        _refresh = null;
        if (!Active) return;
        var game = Target;
        bool missing = game == null && (!_play || Tile.Get("gameId") != "");
        Observe(game);
        _icon.Source = _customIcon ?? game?.DisplayIcon;
        bool starting = Home.ShowTask && ReferenceEquals(game, Home.Session.CurrentInstance);
        var title = Tile.Get("launchLabel", "开始游戏");
        if (starting || !Home.HasCurrentAccount || Home.NeedsLogin || game == null || title.Length == 0) title = Home.PrimaryText;
        var info = Tile.Flag("showGameName", true) ? game?.Name ?? Home.LaunchSubtitle : "";
        if (!_play && game != null)
        {
            title = starting ? Home.PrimaryText : Tile.Get("gameName") is { Length: > 0 } custom ? custom : game.Name;
            info = Tile.Flag("showVersion", true) ? (game.VersionText + " " + game.ComponentsText).Trim() : "";
        }
        if (missing)
        {
            title = Home.Session.IsLoading ? "正在读取实例" : "请重新选择实例";
            info = Tile.Get("gameId");
        }
        _label.Update(Tile, title, info);
        if (Children[0] is FluentButton button)
        {
            string hint = missing || game == null ? title : title + "  " + game.Name;
            button.ToolTip = hint;
            AutomationProperties.SetName(button, hint);
            button.IsEnabled = !missing && Home.CanChangeIdentity && (Home.Primary.CanExecute(null) || !Home.HasInstance);
        }
        if (!Context.Preview && starting && !_wasStarting && _play && Tile.Flag("motion",true) && Tile.Flag("launchMotion", true) && UiMotion.Allowed(this))
            AnimateStart();
        _wasStarting = starting;
    }

    private void AnimateStart()
    {
        switch (Tile.Get("launchEffect"))
        {
            case "淡入":
                _label.BeginAnimation(OpacityProperty, UiMotion.Tween(.45, 1, UiMotion.Enter));
                break;
            case "缩放":
                var scale = new ScaleTransform();
                _label.RenderTransformOrigin = new(.5, .5);
                _label.RenderTransform = scale;
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, UiMotion.Tween(.92, 1, UiMotion.Enter));
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, UiMotion.Tween(.92, 1, UiMotion.Enter));
                break;
            default:
                UiMotion.Arrive(_label);
                break;
        }
    }

    protected override void Pause()
    {
        _refresh?.Abort();
        _refresh = null;
        Observe(null);
        Home.PropertyChanged -= Refresh;
        _icon.Source = _customIcon = null;
        Background = null;
    }
}
