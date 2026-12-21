using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Infrastructure.Configuration;
using FluentButton = Wpf.Ui.Controls.Button;

namespace FocusMinecraftLauncher.Features.Home.Views;

public partial class HomeTileLibrary : UserControl
{
    internal const string DragFormat = "FMLauncher.HomeTileKind";
    internal event Action<HomeTile>? AddRequested;
    private const string All = "全部组件", Recent = "最近使用", Favorites = "我的收藏";
    private readonly List<HomeTileKind> _recent = [];
    private readonly ObservableCollection<string> _colors = [];
    private Entry[]? _entries;
    private Point? _press;

    public HomeTileLibrary()
    {
        InitializeComponent();
        // 直接订阅，让编译器检查事件类型，避免加载 BAML 时按名称解析自定义控件的事件。
        Query.TextChanged += (_, _) => Filter();
        Category.SelectionChanged += (_, _) => Filter();
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is not true) return;
            EnsureEntries();
            Filter();
        };
    }

    private sealed record Group(string Title);

    private sealed class Entry(TileDefinition definition, bool favorite) : ObservableObject
    {
        public TileDefinition Definition => definition;
        public HomeTileKind Kind => definition.Kind;
        public string Title => definition.Title;
        public string Category => definition.Kind switch
        {
            HomeTileKind.Clock or HomeTileKind.Countdown or HomeTileKind.Calendar or HomeTileKind.Uptime => "时间日期",
            HomeTileKind.Cpu or HomeTileKind.Gpu or HomeTileKind.Network or HomeTileKind.Memory or HomeTileKind.Disk => "系统监控",
            HomeTileKind.Video or HomeTileKind.Music or HomeTileKind.Spectrum or HomeTileKind.Picture or
                HomeTileKind.Gif or HomeTileKind.Carousel or HomeTileKind.Wallpaper => "媒体",
            HomeTileKind.Divider or HomeTileKind.Container or HomeTileKind.Spacer => "布局",
            HomeTileKind.Weather => "时间日期",
            _ => definition.Category
        };
        public string Dimensions => $"{definition.Width} × {definition.Height}";
        public string AddName => "添加" + Title;
        public string FavoriteName => (Favorite ? "取消收藏" : "收藏") + Title;
        public bool Favorite { get; private set; } = favorite;
        public void Toggle()
        {
            Favorite = !Favorite;
            Changed(nameof(Favorite));
            Changed(nameof(FavoriteName));
        }

        public string Outline => HomeTileSketch.For(Kind).Outline;
        public string Detail => HomeTileSketch.For(Kind).Detail;
    }

    private static LauncherConfiguration? Configuration => (Application.Current as App)?.Configuration;

    // 偏好独立于当前布局，切换方案、分享或撤销不会把收藏和最近用色带给其他人。
    private void EnsureEntries()
    {
        if (_entries != null) return;
        var appearance = Configuration?.ReadLauncher()["appearance"] as JsonObject;
        var state = appearance?["homeEditor"] as JsonObject;
        IEnumerable<string> Read(string key) => (state?[key] as JsonArray ?? [])
            .Take(64).Select(n => LauncherConfiguration.Text(n)).Where(s => s.Length is > 0 and <= 32).Distinct();
        var starred = Read("favorites").ToHashSet(StringComparer.Ordinal);
        _entries = TileRegistry.All.Where(d => d.Kind != HomeTileKind.Unknown)
            .Select(d => new Entry(d, starred.Contains(d.Kind.ToString()))).ToArray();
        foreach (var id in Read("recent").Take(12))
            if (_entries.FirstOrDefault(e => e.Kind.ToString() == id) is { } entry) _recent.Add(entry.Kind);
        foreach (string hex in Read("colors").Where(CustomHomeView.ValidColor).Take(6))
            _colors.Add(hex);
    }

    private void Save()
    {
        if (_entries == null) return;
        Configuration?.ChangeLauncher(root =>
        {
            var editor = LauncherConfiguration.Object(LauncherConfiguration.Object(root, "appearance"), "homeEditor");
            editor["favorites"] = JsonSerializer.SerializeToNode(_entries.Where(e => e.Favorite).Select(e => e.Kind.ToString()).ToArray());
            editor["recent"] = JsonSerializer.SerializeToNode(_recent.Select(k => k.ToString()).ToArray());
            editor["colors"] = JsonSerializer.SerializeToNode(_colors.ToArray());
        });
    }

    internal void RecordUse(HomeTileKind kind)
    {
        EnsureEntries();
        if (kind == HomeTileKind.Unknown || _recent.IndexOf(kind) == 0) return;
        _recent.Remove(kind);
        _recent.Insert(0,kind);
        if (_recent.Count > 12) _recent.RemoveAt(12);
        Save();
        if (IsVisible && Category.SelectedItem is Group { Title: Recent }) Filter();
    }

    internal IEnumerable<string> RecentColors
    {
        get { EnsureEntries(); return _colors; }
    }

    internal void RecordColor(string hex)
    {
        if (!CustomHomeView.ValidColor(hex)) return;
        EnsureEntries();
        hex = (hex.Length == 7 ? "#FF" + hex[1..] : hex).ToUpperInvariant();
        if (_colors.IndexOf(hex) == 0) return;
        _colors.Remove(hex);
        _colors.Insert(0,hex);
        if (_colors.Count > 6) _colors.RemoveAt(6);
        Save();
    }

    private void Filter()
    {
        if (_entries == null || !IsVisible) return;
        if (Category.ItemsSource == null)
        {
            Category.ItemsSource = new[] { All, Recent, Favorites }.Concat(_entries.Select(e => e.Category).Distinct())
                .Select(title => new Group(title)).ToArray();
            Category.SelectedIndex = 0;
            return;
        }
        string category = (Category.SelectedItem as Group)?.Title ?? All;
        string[] words = Query.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        IEnumerable<Entry> list = category switch
        {
            Favorites => _entries.Where(e => e.Favorite),
            Recent => _entries.Where(e => _recent.Contains(e.Kind)).OrderBy(e => _recent.IndexOf(e.Kind)),
            All => _entries.AsEnumerable(),
            _ => _entries.Where(e => e.Category == category)
        };
        var matches = list.Where(e => words.All(w =>
            $"{e.Title} {e.Category} {e.Kind}".Contains(w,StringComparison.OrdinalIgnoreCase))).ToArray();
        Rows.ItemsSource = matches;
        Empty.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = words.Length > 0 ? "此分类没有匹配的组件" : category == Favorites ? "点击组件旁的星标即可收藏" : "添加的组件会显示在这里";
        Results.ScrollToTop();
    }

    private void ToggleFavorite(object sender,RoutedEventArgs e)
    {
        if (sender is not FluentButton { DataContext: Entry item }) return;
        item.Toggle();
        Save();
        if (Category.SelectedItem is Group { Title: Favorites }) Filter();
    }

    private void Choose(object sender,RoutedEventArgs e)
    {
        if (sender is FluentButton { DataContext: Entry item }) AddRequested?.Invoke(item.Definition.Create());
    }

    private void BeginPick(object sender,MouseButtonEventArgs e) => _press = e.GetPosition(this);
    private void EndPick(object sender,MouseEventArgs e) => _press = null;

    private void DragPick(object sender,MouseEventArgs e)
    {
        if (_press is not Point start || e.LeftButton != MouseButtonState.Pressed ||
            sender is not FluentButton { DataContext: Entry entry, IsMouseCaptured: true } button) return;
        Vector delta = e.GetPosition(this) - start;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _press = null;
        button.ReleaseMouseCapture();
        e.Handled = true;
        var data = new DataObject();
        data.SetData(DragFormat,entry.Kind.ToString(),false);
        DragDrop.DoDragDrop(button,data,DragDropEffects.Copy);
    }
}
