using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Infrastructure.Runtime;
using FocusMinecraftLauncher.Presentation.Controls;
using FocusMinecraftLauncher.Preview;
using FluentButton = Wpf.Ui.Controls.Button;

namespace FocusMinecraftLauncher.Features.Home.Views;

public partial class HomeLayoutDialog : Window
{
    private readonly HomeLayoutPlan _current;
    private readonly bool _export;
    private readonly string _accent;
    private readonly BitmapSource? _wallpaper;
    private readonly string? _wallpaperEngineTitle;
    private readonly string? _wallpaperWorkshopId;
    private bool _delete;
    internal HomeLayoutPlan? SelectedPlan { get; private set; }
    internal string? ExportedFile { get; private set; }

    internal HomeLayoutDialog(HomeLayoutPlan current, bool export, PreviewSession session)
    {
        _current = current;
        _export = export;
        _accent = session.IsFlatTheme ? session.FlatColorPresetId :
            session.IsSoftTheme ? session.SoftColorPresetId : session.GlassColorPresetId;
        _wallpaper = export && session.ShowImageBackground ? session.CustomBackgroundImage : null;
        InitializeComponent();
        UiMotion.PrepareDialog(this);
        Title = export ? "导出主页皮肤包" : "主页方案";
        MaxHeight = SystemParameters.WorkArea.Height;
        MaxWidth = SystemParameters.WorkArea.Width;
        if (export)
        {
            Library.Visibility = SaveAs.Visibility = Visibility.Collapsed;
            ExportHeader.Visibility = Share.Visibility = Visibility.Visible;
            FileName.Tag = "皮肤名称";
            AutomationProperties.SetName(FileName, "皮肤名称");
            FileName.Text = current.Skin?.Name is { Length: > 0 } name && HomeLayoutFiles.IsValidName(name)
                ? name : $"FML-Home-{DateTime.Now:yyyyMMdd-HHmmss}";
            SkinAuthor.Text = current.Skin?.Author ?? "";
            SkinDescription.Text = current.Skin?.Description ?? "";
            if (current.Skin?.Version is { Length: > 0 } version) SkinVersion.Text = version;
            if (session.HasWallpaper)
            {
                _wallpaperEngineTitle = session.IsWallpaperLoading ? null : HomeSkinPackage.WallpaperTitle(session.WallpaperName);
                _wallpaperWorkshopId = WallpaperEngineService.WorkshopId(session.WallpaperProject);
                IncludeWallpaper.Content = _wallpaperWorkshopId == null ? "附带壁纸名称" : "附带壁纸名称和创意工坊编号";
                IncludeWallpaper.IsEnabled = _wallpaperEngineTitle != null;
                IncludeWallpaper.IsChecked = IncludeWallpaper.IsEnabled;
                WallpaperHint.Visibility = Visibility.Visible;
                WallpaperHint.Text = _wallpaperEngineTitle is { } title
                    ? $"导入时自动匹配本机的 Wallpaper Engine《{title}》，不打包壁纸文件。"
                    : "当前 Wallpaper Engine 壁纸名称不可用，导出时将忽略壁纸。";
            }
            else
            {
                IncludeWallpaper.IsEnabled = _wallpaper != null;
                IncludeWallpaper.ToolTip = _wallpaper != null ? session.BackgroundImageName : "请先在主题设置中使用静态背景图片";
            }
            IncludeSounds.IsEnabled = HasSound(current) || HasSound(current.Small) || HasSound(current.Large);
            IncludeSounds.ToolTip = IncludeSounds.IsEnabled ? "仅支持 PCM WAV" : "请先为组件启用本地 WAV 音效";
            Accept.Content = "导出";
            Accept.IsEnabled = Accept.IsDefault = true;
            Loaded += (_, _) => { FileName.Focus(); FileName.SelectAll(); };
        }
        else
        {
            foreach (string name in new[] { "极简", "仪表盘", "娱乐", "游戏中心" }) AddPreset(name);
            Loaded += async (_, _) => await Run(() => Reload(null));
        }
    }

    private static bool HasSound(HomeLayoutPlan? plan) => plan != null &&
        HomeTileLayout.Flatten(plan.Tiles).Any(tile => tile.Flag("mouse", true) && tile.Flag("useSound") &&
            TileResources.Local(tile.Get("soundPath").Trim()));

    private void ChangeFormat(object sender, RoutedEventArgs args)
    {
        bool json = OnlyJson.IsChecked == true;
        Title = json ? "导出主页布局" : "导出主页皮肤包";
        PackageFields.Visibility = json ? Visibility.Collapsed : Visibility.Visible;
        NameLabel.Text = json ? "文件名" : "皮肤名称（用作文件名）";
        FileName.Tag = json ? "文件名" : "皮肤名称";
        AutomationProperties.SetName(FileName, NameLabel.Text);
        Status.Text = "";
    }

    private void MoveDialog(object sender, MouseButtonEventArgs args)
    {
        if (args.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void AddPreset(string name)
    {
        var plan = HomeLayoutPlan.Preset(name);
        var preview = new Grid { Height = 54, Width = 86, IsHitTestVisible = false };
        for (int i = 0; i < HomeTileLayout.Columns; i++) preview.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < HomeTileLayout.Rows; i++) preview.RowDefinitions.Add(new RowDefinition());
        foreach (var tile in plan.Tiles)
        {
            var block = new Border { Margin = new Thickness(1) };
            bool launch = tile.Kind == HomeTileKind.Launch;
            block.SetResourceReference(Border.BackgroundProperty, launch ? "PrimaryBackground" : "MutedText");
            block.SetResourceReference(Border.CornerRadiusProperty, "Radius2");
            block.Opacity = launch ? 1 : .55;
            Grid.SetColumn(block, tile.Column);
            Grid.SetColumnSpan(block, tile.Width);
            Grid.SetRow(block, tile.Row);
            Grid.SetRowSpan(block, tile.Height);
            preview.Children.Add(block);
        }
        var label = new TextBlock { Text = name, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0,6,0,0) };
        var button = new FluentButton
        {
            Margin = new Thickness(3), Padding = new Thickness(4,10,4,8),
            Content = new StackPanel { Children = { preview, label } },
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(button, "应用" + name + "预设");
        button.Click += (_, _) => Choose(plan);
        Presets.Children.Add(button);
    }

    private async Task Run(Func<Task> work)
    {
        Body.IsEnabled = Actions.IsEnabled = false;
        Status.SetResourceReference(TextBlock.ForegroundProperty, "MutedText");
        Status.Text = "";
        try { await work(); }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("处理主页方案失败：{0}", ex);
            Status.SetResourceReference(TextBlock.ForegroundProperty, "ErrorText");
            Status.Text = ex switch
            {
                LayoutFileException error => error.Message,
                UnauthorizedAccessException => "无法写入启动器目录，请检查文件夹权限。",
                IOException => "文件被占用、已存在或无法写入，请检查后重试。",
                _ => (_export ? "导出失败。" : "无法处理方案。") + RuntimeSupport.Error(ex)
            };
            ResultNotice.ShowResult(Status.Text, true);
        }
        finally { Body.IsEnabled = Actions.IsEnabled = true; }
    }

    private async Task Reload(string? selected)
    {
        var names = await Task.Run(HomeLayoutFiles.ListProfiles);
        if (!IsLoaded) return;
        Profiles.ItemsSource = names;
        Empty.Visibility = names.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Profiles.SelectedItem = selected;
        if (selected != null) Profiles.ScrollIntoView(selected);
    }

    private void SelectProfile(object sender, SelectionChangedEventArgs args) =>
        Accept.IsEnabled = Replace.IsEnabled = Delete.IsEnabled = Profiles.SelectedItem is string;

    private void Choose(HomeLayoutPlan plan)
    {
        if (!IsLoaded) return;
        SelectedPlan = plan;
        DialogResult = true;
    }

    private string? ReadName()
    {
        string name = FileName.Text.Trim();
        if (HomeLayoutFiles.IsValidName(name)) return name;
        Status.SetResourceReference(TextBlock.ForegroundProperty, "ErrorText");
        Status.Text = "请输入有效的名称，最多 60 个字符，不能包含路径或文件名保留字符。";
        FileName.Focus();
        return null;
    }

    private async void SaveNew(object sender, RoutedEventArgs args)
    {
        if (ReadName() is not { } name) return;
        await Run(async () =>
        {
            await Task.Run(() => HomeLayoutFiles.Save(name, _current, false));
            FileName.Clear();
            await Reload(name);
            Status.Text = ResultNotice.ShowResult($"已保存本机方案“{name}”");
        });
    }

    private async void ApplyOrExport(object sender, RoutedEventArgs args)
    {
        if (_export)
        {
            if (ReadName() is not { } name) return;
            SkinDetails? skin = OnlyJson.IsChecked == true ? null : new(name, SkinAuthor.Text, SkinVersion.Text,
                SkinDescription.Text, null, IncludeAccent.IsChecked == true ? _accent : null,
                IncludeWallpaper.IsChecked == true ? _wallpaperEngineTitle : null,
                IncludeWallpaper.IsChecked == true ? _wallpaperWorkshopId : null);
            var options = new HomeSkinPackage.ExportOptions(skin, IncludeWallpaper.IsChecked == true ? _wallpaper : null,
                IncludeImages.IsChecked == true, IncludeFonts.IsChecked == true,
                IncludeAnimations.IsChecked == true, IncludeSounds.IsChecked == true);
            await Run(async () =>
            {
                Status.Text = "正在导出…";
                ExportedFile = await Task.Run(() => HomeSkinPackage.Export(_current, name, options));
                if (IsLoaded) DialogResult = true;
            });
        }
        else if (Profiles.SelectedItem is string profile)
            await Run(async () => Choose(await Task.Run(() => HomeLayoutFiles.Load(profile))));
    }

    private void DeleteProfile(object sender, RoutedEventArgs args) => Ask(true);
    private void ReplaceProfile(object sender, RoutedEventArgs args) => Ask(false);

    private void Ask(bool delete)
    {
        if (Profiles.SelectedItem is not string name) return;
        _delete = delete;
        Body.IsEnabled = false;
        Actions.Visibility = Visibility.Collapsed;
        Confirmation.Visibility = Visibility.Visible;
        Confirm.Content = delete ? "删除方案" : "覆盖方案";
        Status.SetResourceReference(TextBlock.ForegroundProperty, "AppText");
        Status.Text = delete ? $"删除本机方案“{name}”？当前主页将保留。" : $"用当前布局覆盖本机方案“{name}”？";
        Abort.Focus();
    }

    private void CancelConfirmation(object sender, RoutedEventArgs args)
    {
        Body.IsEnabled = true;
        Actions.Visibility = Visibility.Visible;
        Confirmation.Visibility = Visibility.Collapsed;
        Status.Text = "";
    }

    private async void ConfirmAction(object sender, RoutedEventArgs args)
    {
        if (Profiles.SelectedItem is not string name) return;
        CancelConfirmation(sender, args);
        await Run(async () =>
        {
            await Task.Run(() =>
            {
                if (_delete) HomeLayoutFiles.Delete(name);
                else HomeLayoutFiles.Save(name, _current, true);
            });
            await Reload(_delete ? null : name);
            Status.Text = ResultNotice.ShowResult(_delete ? $"已删除“{name}”" : $"已更新“{name}”");
        });
    }

    private async void OpenSkinFolder(object sender, RoutedEventArgs args) => await Run(() => Task.Run(() =>
    {
        Directory.CreateDirectory(HomeLayoutFiles.Skin);
        RuntimeSupport.OpenFolder(HomeLayoutFiles.Skin);
    }));

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Confirmation.IsVisible)
        {
            CancelConfirmation(this, e);
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }
}
