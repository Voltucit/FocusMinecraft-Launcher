using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Features.Home.Views;
using FocusMinecraftLauncher.Features.Settings.ViewModels;
using FocusMinecraftLauncher.Infrastructure.Configuration;
using FocusMinecraftLauncher.Infrastructure.Runtime;
using FocusMinecraftLauncher.Presentation;
using FocusMinecraftLauncher.Presentation.Dialogs;

namespace FocusMinecraftLauncher.Features.Settings.Views;

public partial class SkinLibraryPage : UserControl
{
    private sealed record SkinItem(string FileName, string Name, string Byline, string Description,
        DrawingImage? Thumbnail, string Issue = "", bool Favorite = false)
    {
        public string FullPath => Path.Combine(HomeLayoutFiles.Skin, FileName);
        public bool Valid => Thumbnail != null;
        public string FavoriteLabel => Favorite ? "取消收藏" : "收藏";
        public string AccessibleName => $"{Name} {Byline} {Description} {Issue}" + (Favorite ? " 已收藏" : "");
    }

    private readonly HashSet<string> _favorites = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _refresh = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(300) };
    private FileSystemWatcher? _watcher;
    private CancellationTokenSource? _reading;
    private string? _selectNext;
    private static LauncherConfiguration Configuration => ((App)Application.Current).Configuration;

    public SkinLibraryPage()
    {
        InitializeComponent();
        _refresh.Tick += (_, _) => { _refresh.Stop(); Reload(); };
        Loaded += (_, _) => SetActive(IsVisible);
        Unloaded += (_, _) => SetActive(false);
        IsVisibleChanged += (_, _) => SetActive(IsLoaded && IsVisible);
    }

    private void SetActive(bool active)
    {
        if (!active)
        {
            _refresh.Stop();
            _reading?.Cancel();
            _watcher?.Dispose();
            _watcher = null;
            return;
        }
        if (_watcher != null) return;
        _favorites.Clear();
        if (Configuration.ReadLauncher()["appearance"]?["favoriteSkins"] is JsonArray favorites)
            foreach (var item in favorites)
                if (LauncherConfiguration.Text(item) is { Length: > 0 } name) _favorites.Add(name);
        Reload();
    }

    private void Watch()
    {
        if (_watcher != null) return;
        Directory.CreateDirectory(HomeLayoutFiles.Skin);
        var watcher = new FileSystemWatcher(HomeLayoutFiles.Skin, "*.fmlskin")
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
        };
        watcher.Created += FileChanged;
        watcher.Deleted += FileChanged;
        watcher.Renamed += FileChanged;
        watcher.Changed += FileChanged;
        watcher.Error += FileChanged;
        try { watcher.EnableRaisingEvents = true; _watcher = watcher; }
        catch { watcher.Dispose(); throw; }
    }

    private void FileChanged(object sender, EventArgs args) => Dispatcher.InvokeAsync(() =>
    {
        if (!ReferenceEquals(sender, _watcher)) return;
        if (args is ErrorEventArgs)
        {
            _watcher?.Dispose();
            _watcher = null;
        }
        ScheduleReload();
    });

    private void ScheduleReload()
    {
        _refresh.Stop();
        if (IsLoaded && IsVisible) _refresh.Start();
    }

    private async void Reload()
    {
        if (!IsLoaded || !IsVisible) return;
        _reading?.Cancel();
        using var reading = new CancellationTokenSource();
        _reading = reading;
        try
        {
            Error.Text = "";
            Watch();
            Color ThemeColor(string key) => ((SolidColorBrush)FindResource(key)).Color;
            var palette = new Palette(ThemeColor("PrimaryBackground"), ThemeColor("MutedText"),
                DataContext is SettingsViewModel vm && vm.Session.IsSoftTheme ? UiTheme.SoftColorPresets :
                DataContext is SettingsViewModel flat && flat.Session.IsFlatTheme ? UiTheme.FlatColorPresets : UiTheme.GlassColorPresets);
            var items = await Task.Run(() => Scan(palette, reading.Token), reading.Token);
            if (reading.IsCancellationRequested) return;
            Display(items, _selectNext ?? Skins.SelectedValue as string);
            _selectNext = null;
        }
        catch (OperationCanceledException) when (reading.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (reading.IsCancellationRequested) return;
            Skins.ItemsSource = null;
            Empty.Visibility = Visibility.Collapsed;
            Error.Text = HomeSkinPackage.ImportError(error);
        }
        finally { if (_reading == reading) _reading = null; }
    }

    private static List<SkinItem> Scan(Palette palette, CancellationToken token)
    {
        var items = new List<SkinItem>();
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        foreach (string path in Directory.EnumerateFiles(HomeLayoutFiles.Skin, "*.fmlskin", options))
        {
            token.ThrowIfCancellationRequested();
            string file = Path.GetFileName(path);
            string stem = Path.GetFileNameWithoutExtension(file);
            try
            {
                var plan = HomeSkinPackage.Peek(path);
                var skin = plan.Skin;
                string title = skin?.Name is { Length: > 0 } name ? name : stem;
                var info = new List<string>();
                if (skin?.WallpaperEngineTitle is { } wallpaper) info.Add($"自动匹配 Wallpaper Engine《{wallpaper}》");
                if (skin?.Wallpaper != null) info.Add("含静态壁纸");
                if (skin?.Accent != null) info.Add("含主题色");
                if (new[] { plan, plan.Small, plan.Large }.Any(size => size != null &&
                    HomeTileLayout.Flatten(size.Tiles).Any(tile => tile.Flag("useSound")))) info.Add("含音效");
                if (skin?.Author is { Length: > 0 } author) info.Add(author);
                if (skin?.Version is { Length: > 0 } version) info.Add("版本 " + version);
                if (!title.Equals(stem, StringComparison.OrdinalIgnoreCase)) info.Add(file);
                items.Add(new(file, title, string.Join("    ", info), skin?.Description ?? "", Draw(plan, palette)));
            }
            catch (Exception ex)
            {
                string issue = ex switch
                {
                    LayoutFileException detail => detail.Message,
                    IOException => "皮肤包正在写入或被占用。",
                    UnauthorizedAccessException => "无法访问皮肤包，请检查文件权限。",
                    _ => "皮肤包格式无效或版本不受支持。"
                };
                items.Add(new(file, stem, "", "", null, issue));
            }
        }
        return items;
    }

    private void Display(IEnumerable<SkinItem> items, string? selected)
    {
        var ordered = items.Select(item => item with { Favorite = _favorites.Contains(item.FileName) })
            .OrderByDescending(item => item.Favorite).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.FileName, StringComparer.CurrentCultureIgnoreCase).ToArray();
        Skins.ItemsSource = ordered;
        Skins.SelectedValue = selected;
        if (Skins.SelectedIndex < 0 && ordered.Length > 0) Skins.SelectedIndex = 0;
        if (Skins.SelectedItem != null) Skins.ScrollIntoView(Skins.SelectedItem);
        Empty.Visibility = ordered.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = @"将 .fmlskin 文件放入 FMLauncher\skin，或导出当前主页。";
    }

    private sealed record Palette(Color Accent, Color Neutral, IReadOnlyList<ThemeColorPreset> Presets);

    // 仅使用清单坐标与组件库的矢量图标。缩略图不加载包内媒体，也不创建活动磁贴。
    private static DrawingImage Draw(HomeLayoutPlan plan, Palette palette)
    {
        var id = plan.Skin?.Accent;
        var preset = palette.Presets.Concat(UiTheme.SoftColorPresets).Concat(UiTheme.GlassColorPresets)
            .FirstOrDefault(p => p.Id == id);
        var accent = preset == null ? palette.Accent : TileResources.Color(preset.Color, palette.Accent);
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 180, 100));
            foreach (var tile in plan.Tiles.OrderBy(tile => tile.Int("layer")))
            {
                if (!tile.Flag("visible", true) || tile.Kind == HomeTileKind.Spacer) continue;
                double w = Math.Max(1, tile.W * 30 - 3), h = Math.Max(1, tile.H * 20 - 3);
                var box = new Rect(tile.X * 30 + 1.5, tile.Y * 20 + 1.5, w, h);
                var color = tile.Kind == HomeTileKind.Launch ? accent : palette.Neutral;
                if (tile.Get("bg") == "纯色") color = TileResources.Color(tile.Get("bgColor"), color);
                dc.DrawRoundedRectangle(new SolidColorBrush(color), null, box, 3, 3);
                if (w < 13 || h < 10) continue;
                var (outline, detail) = HomeTileSketch.For(tile.Kind);
                double scale = Math.Min(w / 64, h / 40);
                dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, box.X + w / 2 - 32 * scale, box.Y + h / 2 - 20 * scale));
                var ink = new SolidColorBrush(UiTheme.ContrastingInk(color));
                dc.DrawGeometry(null, new Pen(ink, 2.5), Geometry.Parse(outline + " " + detail));
                dc.Pop();
            }
        }
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    private void SaveFavorites()
    {
        var files = new JsonArray();
        foreach (string file in _favorites) files.Add(file);
        Configuration.ChangeLauncher(root => LauncherConfiguration.Object(root, "appearance")["favoriteSkins"] = files);
    }

    private void ShowResult(string message, bool error = false)
    {
        if (DataContext is SettingsViewModel vm) vm.Session.NotifyTask(message, error);
    }

    private void Favorite(object sender, RoutedEventArgs e)
    {
        if (Skins.SelectedItem is not SkinItem item) return;
        if (!_favorites.Remove(item.FileName)) _favorites.Add(item.FileName);
        SaveFavorites();
        Display(Skins.Items.Cast<SkinItem>(), item.FileName);
        ShowResult(_favorites.Contains(item.FileName) ? $"已收藏「{item.Name}」。" : $"已取消收藏「{item.Name}」。");
    }

    private async Task Run(Func<Task> action)
    {
        if (!Library.IsEnabled) return;
        Library.IsEnabled = false;
        Error.Text = "";
        try { await action(); }
        catch (Exception error) { Error.Text = HomeSkinPackage.ImportError(error); ShowResult(Error.Text, true); }
        finally { Library.IsEnabled = true; }
    }

    private async void OpenFolder(object sender, RoutedEventArgs e) => await Run(() =>
    {
        Directory.CreateDirectory(HomeLayoutFiles.Skin);
        RuntimeSupport.OpenFolder(HomeLayoutFiles.Skin);
        if (_watcher == null) ScheduleReload();
        return Task.CompletedTask;
    });

    private async void Duplicate(object sender, RoutedEventArgs e)
    {
        if (Skins.SelectedItem is not SkinItem item) return;
        await Run(async () =>
        {
            _selectNext = await Task.Run(() =>
            {
                var stem = Path.GetFileNameWithoutExtension(item.FileName);
                if (!HomeLayoutFiles.IsValidName(stem)) stem = "主页皮肤";
                using var input = File.OpenRead(item.FullPath);
                for (int index = 1; ; index++)
                {
                    string suffix = index == 1 ? " - 副本" : $" - 副本 {index}";
                    string name = stem[..Math.Min(stem.Length, 60 - suffix.Length)] + suffix;
                    string destination = HomeLayoutFiles.PathFor(name, ".fmlskin");
                    if (File.Exists(destination)) continue;
                    HomeLayoutFiles.Write(destination, false, input.CopyTo);
                    return Path.GetFileName(destination);
                }
            });
            ShowResult($"已创建皮肤副本「{_selectNext}」。");
            ScheduleReload();
        });
    }

    private async void Delete(object sender, RoutedEventArgs e)
    {
        if (Skins.SelectedItem is not SkinItem item ||
            !MessageDialog.Confirm("删除皮肤包", $"确定删除“{item.FileName}”？当前主页和共用资源将保留。", "删除", "取消")) return;
        await Run(async () =>
        {
            await Task.Run(() => File.Delete(item.FullPath));
            if (_favorites.Remove(item.FileName)) SaveFavorites();
            ShowResult($"已删除皮肤包「{item.Name}」。当前主页已保留。");
            ScheduleReload();
        });
    }

    private void ConfigureRules(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm)
            new HomeRulesDialog(vm.Session) { Owner = Window.GetWindow(this) }.ShowDialog();
    }

    private void Export(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow window) window.ExportHomeSkin();
    }

    private async void Apply(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow window && Skins.SelectedItem is SkinItem item)
            await Run(() => window.ApplyHomeSkinAsync(item.FullPath));
    }

    private async void Preview(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow window && Skins.SelectedItem is SkinItem item)
            await Run(() => window.PreviewHomeSkinAsync(item.FullPath));
    }

    private async void Restore(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow window) await Run(window.RestorePreviousSkinAsync);
    }
}
