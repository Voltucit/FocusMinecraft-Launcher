using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Preview;
using FluentButton = Wpf.Ui.Controls.Button;

namespace FocusMinecraftLauncher.Features.Home.Views;

/// <summary>只在实例列表或启动记录变动后重排。任务进度通知不触发列表重建。</summary>
internal sealed class GameListTile : GameWidget
{
    private readonly bool _recent;
    private readonly string _mode;
    private readonly GameList _list;
    private readonly GameLabel _current;
    private readonly Image _icon = new();
    private readonly ContextMenu _popup = new();
    private DispatcherOperation? _pending;
    private PlayedGame[] _options = [];
    private PreviewInstance? _selected;

    internal GameListTile(TileContext context) : base(context)
    {
        _recent = Tile.Kind == HomeTileKind.Recent;
        _mode = _recent ? "列表" : Tile.Get("gameView", "卡片");
        _icon.SetBinding(Image.SourceProperty, new Binding("DisplayInstance.DisplayIcon") { Source = Home });
        _current = new GameLabel(Tile, Tile.Flag("gameIcons", true) ? _icon : null);
        _list = new GameList(this);
        if (_mode == "列表") return;
        if (!Tile.Flag("showButtons", true)) { Children.Add(_current); return; }
        var button = ButtonFor(_current, _mode == "下拉" ? "展开选择版本" : "选择游戏版本", Open);
        button.SetBinding(IsEnabledProperty, new Binding(nameof(Home.CanBrowseInstances)) { Source = Home });
        Children.Add(button);
        _popup.SetResourceReference(StyleProperty, "AccountMenu");
        _popup.PlacementTarget = button;
        _popup.Placement = PlacementMode.Bottom;
        _popup.MaxHeight = 340;
        _popup.MaxWidth = 400;
    }

    private void Open()
    {
        if (!Home.CanBrowseInstances) return;
        if (Home.Session.IsLoading) { Home.OpenInstances.Execute(null); return; }
        if (_mode != "下拉" && Tile.Get("gameFilter").Length == 0 && !Tile.Flag("favorites") &&
            Tile.Get("gameSort", "默认") == "默认")
        {
            Home.OpenInstances.Execute(null);
            return;
        }
        _popup.Items.Clear();
        foreach (var row in _options)
        {
            var game = row.Instance;
            var item = new MenuItem { Header = game.Name, IsChecked = game == Home.Session.CurrentInstance };
            item.SetResourceReference(StyleProperty, "AccountMenuItem");
            if (Tile.Flag("gameIcons", true))
                item.Header = new DockPanel
                {
                    Children =
                    {
                        new Image { Source = game.DisplayIcon, Width = 20, Height = 20, Margin = new Thickness(0, 0, 8, 0) },
                        new TextBlock { Text = game.Name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center }
                    }
                };
            item.Click += (_, _) => Choose(game);
            _popup.Items.Add(item);
        }
        if (_options.Length > 0)
        {
            var separator = new Separator();
            separator.SetResourceReference(StyleProperty, "MenuSeparator");
            _popup.Items.Add(separator);
        }
        var manage = new MenuItem { Header = "全部版本", Command = Home.OpenInstances };
        manage.SetResourceReference(StyleProperty, "AccountMenuItem");
        _popup.Items.Add(manage);
        _popup.IsOpen = true;
    }

    protected override void Resume(CancellationToken token)
    {
        Home.Session.Instances.CollectionChanged += InstancesChanged;
        Home.Session.LaunchTimingsChanged += Schedule;
        Home.Session.PropertyChanged += SelectionChanged;
        Rebuild();
    }

    protected override void Pause()
    {
        _popup.IsOpen = false;
        _popup.Items.Clear();
        _list.ItemsSource = null;
        _options = [];
        _selected = null;
        Home.Session.Instances.CollectionChanged -= InstancesChanged;
        Home.Session.LaunchTimingsChanged -= Schedule;
        Home.Session.PropertyChanged -= SelectionChanged;
        _pending?.Abort();
        _pending = null;
    }

    private void InstancesChanged(object? sender, NotifyCollectionChangedEventArgs e) => Schedule();

    private void Schedule()
    {
        _pending ??= Dispatcher.InvokeAsync(() =>
        {
            _pending = null;
            if (Active) Rebuild();
        }, DispatcherPriority.Background);
    }

    private void SelectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PreviewSession.DisplayInstances)) Schedule();
        else if (e.PropertyName == nameof(PreviewSession.CurrentInstance)) UpdateSelection();
    }

    private void UpdateSelection()
    {
        _selected = Home.DisplayInstance;
        if (_mode == "列表")
        {
            _list.SelectedItem = _options.FirstOrDefault(r => r.Instance == _selected);
            return;
        }
        string detail = _options.Length == 0 ? "没有匹配的版本"
            : _mode == "下拉" ? _selected?.Name ?? "未选择版本" : Home.TargetVersion;
        _current.Update(Tile, _mode == "下拉" ? "切换版本" : "版本选择", detail);
    }

    private void Rebuild()
    {
        var sort = Tile.Get("gameSort", _recent ? "最近启动" : "默认");
        var query = Tile.Get("gameFilter").Trim();
        IEnumerable<PlayedGame> rows = _recent || sort is "最近启动" or "游玩时长"
            ? Home.Session.GetPlayHistory()
            : Home.Session.DisplayInstances.Select(i => new PlayedGame(i, null, null));
        if (_recent) rows = rows.Where(r => r.LastStart != null || r.PlayTime != null);
        if (Tile.Flag("favorites")) rows = rows.Where(r => r.Instance.IsFavorite);
        if (query.Length > 0) rows = rows.Where(r =>
            $"{r.Instance.Name} {r.Instance.Version} {r.Instance.ComponentsText}".Contains(query, StringComparison.OrdinalIgnoreCase));
        rows = sort switch
        {
            "最近启动" => rows.OrderByDescending(r => r.LastStart),
            "游玩时长" => rows.OrderByDescending(r => r.PlayTime),
            "名称" => rows.OrderBy(r => r.Instance.Name, StringComparer.CurrentCultureIgnoreCase),
            "收藏优先" => rows.OrderByDescending(r => r.Instance.IsFavorite),
            _ => rows
        };
        _options = (_recent ? rows.Take(Tile.Int("recentCount", 3, 1, 20)) : rows).ToArray();
        if (_mode == "列表")
        {
            Children.Clear();
            _list.ItemsSource = _options;
            if (_options.Length == 0) Unavailable(_recent ? "暂无游玩记录" : "没有匹配的版本");
            else Children.Add(_list);
        }
        UpdateSelection();
    }

    private void Choose(PreviewInstance game)
    {
        if (!Interactive || !Home.Session.Instances.Contains(game)) return;
        if (!TileRegistry.SelectInstance(Home, game.Id, _recent))
            Home.Session.NotifyTask(_recent ? "当前暂时无法启动游戏。" : "当前暂时无法切换版本。", true);
    }

    private FrameworkElement Card(PlayedGame row)
    {
        var game = row.Instance;
        var info = new List<string>();
        if (!_recent) info.Add((game.VersionText + " " + game.ComponentsText).Trim());
        else
        {
            if (Tile.Flag("showLastStart", true))
                info.Add(row.LastStart?.ToString("MM-dd HH:mm") ?? "暂无启动记录");
            if (Tile.Flag("showPlayTime", true))
                info.Add(row.PlayTime is { } elapsed ? elapsed.TotalHours >= 1
                    ? $"{(int)elapsed.TotalHours} 小时 {elapsed.Minutes} 分"
                    : $"{elapsed.Minutes} 分 {elapsed.Seconds} 秒" : "时长暂无记录");
        }
        var icon = new Image();
        icon.SetBinding(Image.SourceProperty, new Binding(nameof(game.DisplayIcon)) { Source = game });
        var card = new GameLabel(Tile, Tile.Flag("gameIcons", true) ? icon : null) { Height = 48 };
        card.Update(Tile, game.Name, string.Join("  ", info));
        if (!Tile.Flag("showButtons", true)) return card;
        return ButtonFor(card, (_recent ? "启动 " : "选择 ") + game.Name + "\n" + card.Detail.Text, () => Choose(game));
    }

    // 只构造滚动视口内的实例图标和交互控件。
    private sealed class GameList : ListBox
    {
        private readonly GameListTile _owner;
        public GameList(GameListTile owner)
        {
            _owner = owner;
            Background = Brushes.Transparent;
            BorderThickness = new(0);
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            ScrollViewer.SetHorizontalScrollBarVisibility(this, ScrollBarVisibility.Disabled);
            VirtualizingPanel.SetIsVirtualizing(this, true);
            VirtualizingPanel.SetVirtualizationMode(this, VirtualizationMode.Recycling);
        }

        protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
        {
            base.PrepareContainerForItemOverride(element, item);
            if (element is ListBoxItem container && item is PlayedGame row)
            {
                container.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                container.Padding = new(0);
                container.Content = _owner.Card(row);
            }
        }
    }
}
