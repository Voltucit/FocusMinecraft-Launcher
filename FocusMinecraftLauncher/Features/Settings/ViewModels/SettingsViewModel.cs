using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.Win32;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Infrastructure.Configuration;
using FocusMinecraftLauncher.Infrastructure.Runtime;
using FocusMinecraftLauncher.Preview;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Presentation.ViewModels;
namespace FocusMinecraftLauncher.Features.Settings.ViewModels;

/// <summary>管理全局设置的编辑、校验与程序目录配置保存。</summary>
public sealed class SettingsViewModel : ObservableObject
{
    private string _java, _jvm, _authlib = "", _javaError = "", _notice = "";
    private string _assetsDirectory = "", _librariesDirectory = "";
    private string _gcMode = "Auto";
    private const int WallpaperPageSize = 12;
    private IReadOnlyList<WallpaperOption> _allWallpapers = [];
    private IReadOnlyList<WallpaperOption> _filteredWallpapers = [];
    private WallpaperChoiceViewModel? _selectedWallpaper;
    private string _wallpaperListStatus = "展开后读取本地壁纸", _wallpaperSearch = "", _wallpaperKindFilter = "全部";
    private bool _isWallpaperExpanded;
    private bool _isWallpaperPropertiesExpanded;
    private bool _suppressWallpaperApply;
    private bool _wallpapersLoaded;
    private bool _wallpapersLoading;
    private bool _saving, _importingBackground;
    private readonly HashSet<string> _pendingFields = [];
    private bool _initializing = true;
    public string BackgroundActionText => _importingBackground ? "正在读取…" : "选择图片";
    private bool _themeSettingsExpanded;
    public bool IsThemeSettingsExpanded { get => _themeSettingsExpanded; set => Set(ref _themeSettingsExpanded, value); }
    private bool _homeLayoutsExpanded;
    public bool IsHomeLayoutsExpanded { get => _homeLayoutsExpanded; set => Set(ref _homeLayoutsExpanded, value); }
    private int _selectedTab;
    public int SelectedTab { get => _selectedTab; set => Set(ref _selectedTab, value); }
    public PreviewSession Session { get; }
    public OtherSettingsViewModel Other { get; }
    public string[] Themes { get; } = [Presentation.UiTheme.GlassThemeName, Presentation.UiTheme.FlatThemeName, Presentation.UiTheme.SoftThemeName];
    public IReadOnlyList<StartupAnimationOption> StartupAnimationOptions { get; } =
    [
        new(StartupAnimationMode.Logo, "2D 图标拼合"),
        new(StartupAnimationMode.Classic, "LOGO 淡入"),
        new(StartupAnimationMode.Off, "关闭")
    ];
    public IReadOnlyList<BackgroundSizeOption> BackgroundSizeOptions { get; } =
    [
        new("Auto", "默认"), new("Fit", "完整显示"), new("Fill", "铺满窗口")
    ];
    public IReadOnlyList<HomeLayoutOption> HomeLayouts { get; } =
    [
        new(HomeLayout.Classic, "经典布局", "保留完整主页", true),
        new(HomeLayout.Minimal, "留白布局", "头像在左下，启动操作在右下"),
        new(HomeLayout.Centered, "居中启动", "头像与启动操作集中显示"),
        new(HomeLayout.Custom, "自定义布局", "自由排列磁贴、文字和图片")
    ];
    private VersionIsolationMode _isolation;
    public VersionIsolationMode VersionIsolation { get => _isolation; set { if (Set(ref _isolation, value)) QueueSave(); } }
    public IReadOnlyList<VersionIsolationOption> IsolationOptions { get; } =
    [new(VersionIsolationMode.All, "全部隔离"), new(VersionIsolationMode.ModdedOnly, "仅 Mod 版本隔离"), new(VersionIsolationMode.None, "不隔离")];
    public string JavaPath
    {
        get => _java;
        set
        {
            // “自动选择”仅为显示状态，存储仍沿用已有空路径约定。
            var path = string.IsNullOrWhiteSpace(value) || value.Trim() == "自动选择" ? "" : value;
            if (!Set(ref _java, path)) return;
            JavaError = ""; Notice = ""; Changed(nameof(IsJavaAutoSelected)); Changed(nameof(JavaDisplayText));
            JavaDetection.UpdateSelection(path);
            QueueSave();
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }
    public bool IsJavaAutoSelected => string.IsNullOrWhiteSpace(JavaPath);
    public string JavaDisplayText => IsJavaAutoSelected ? "自动选择" : JavaPath;
    public string AssetsDirectory { get => _assetsDirectory; set { if (Set(ref _assetsDirectory, value)) QueueSave(); } }
    public string LibrariesDirectory { get => _librariesDirectory; set { if (Set(ref _librariesDirectory, value)) QueueSave(); } }
    public UiCommand BrowseAssets { get; }
    public UiCommand ClearAssets { get; }
    public UiCommand BrowseLibraries { get; }
    public UiCommand ClearLibraries { get; }
    public MemoryAllocationViewModel MemoryAllocation { get; }
    public JavaDetectionViewModel JavaDetection { get; }
    public string JvmArguments { get => _jvm; set { if (Set(ref _jvm, value)) QueueSave(); } }
    public UiCommand RefreshWallpaper { get; }
    public UiCommand RefreshWallpaperList { get; }
    public UiCommand LoadMoreWallpapers { get; }
    public UiCommand SelectWallpaper { get; }
    public UiCommand ResetWallpaperProperties { get; }
    public ObservableCollection<WallpaperChoiceViewModel> VisibleWallpapers { get; } = [];
    public ObservableCollection<WallpaperRowViewModel> WallpaperRows { get; } = [];
    public ObservableCollection<WallpaperPropertyEditorViewModel> WallpaperProperties { get; } = [];
    public bool HasWallpaperProperties => WallpaperProperties.Count > 0 && !Session.WallpaperStaticMode;
    public WallpaperChoiceViewModel? SelectedWallpaper
    {
        get => _selectedWallpaper;
        set
        {
            if (!Set(ref _selectedWallpaper, value)) return;
            foreach (WallpaperChoiceViewModel item in VisibleWallpapers)
                item.IsSelected = ReferenceEquals(item, value);
            if (_suppressWallpaperApply || value is null) return;
            _ = ApplySelectedWallpaperAsync(value);
        }
    }
    public string WallpaperListStatus { get => _wallpaperListStatus; private set => Set(ref _wallpaperListStatus, value); }
    public string WallpaperSearch
    {
        get => _wallpaperSearch;
        set { if (Set(ref _wallpaperSearch, value)) ApplyWallpaperFilter(false); }
    }
    public string WallpaperKindFilter
    {
        get => _wallpaperKindFilter;
        set { if (Set(ref _wallpaperKindFilter, value)) ApplyWallpaperFilter(true); }
    }
    public IReadOnlyList<string> WallpaperKindFilters { get; } = ["全部", "视频", "场景", "Web", "图片"];
    public event Action? WallpaperFilterChanged;
    public bool IsWallpaperExpanded
    {
        get => _isWallpaperExpanded;
        set
        {
            if (!Set(ref _isWallpaperExpanded, value) || !value) return;
            _ = LoadWallpapersAsync();
        }
    }
    public bool IsWallpaperPropertiesExpanded { get => _isWallpaperPropertiesExpanded; set => Set(ref _isWallpaperPropertiesExpanded, value); }
    public bool HasMoreWallpapers => VisibleWallpapers.Count < _filteredWallpapers.Count;
    public IReadOnlyList<GcOption> GcChoices { get; } =
    [
        new("Auto", "自动"),
        new("G1GC", "G1GC"),
        new("ZGC", "ZGC"),
        new("None", "不添加")
    ];
    public string GcMode
    {
        get => _gcMode;
        set
        {
            var normalized = GcChoices.Any(choice => string.Equals(choice.Value, value, StringComparison.OrdinalIgnoreCase)) ? value : "Auto";
            if (Set(ref _gcMode, normalized)) QueueSave();
        }
    }
    /// <summary>外置账号使用的 authlib-injector；留空表示由启动器下载并维护。</summary>
    public string AuthlibInjectorPath { get => _authlib; set { if (Set(ref _authlib, value)) { QueueSave(); System.Windows.Input.CommandManager.InvalidateRequerySuggested(); } } }
    public string JavaError { get => _javaError; private set => Set(ref _javaError, value); }
    public string Notice { get => _notice; private set => Set(ref _notice, value); }
    public IReadOnlyList<Presentation.ThemeColorPreset> GlassColorPresets => Presentation.UiTheme.GlassColorPresets;
    public IReadOnlyList<Presentation.ThemeColorPreset> FlatColorPresets => Presentation.UiTheme.FlatColorPresets;
    public IReadOnlyList<Presentation.ThemeColorPreset> SoftColorPresets => Presentation.UiTheme.SoftColorPresets;
    public UiCommand BrowseJava { get; }
    public UiCommand ClearJava { get; }
    public UiCommand BrowseAuthlibInjector { get; }
    public UiCommand ClearAuthlibInjector { get; }
    public UiCommand BrowseBackground { get; }
    public UiCommand ResetBackground { get; }
    public UiCommand ResetBackgroundSize { get; }
    public UiCommand EditHomeLayout { get; }
    public SettingsViewModel(PreviewSession session, Action editHomeLayout, JavaDetectionViewModel javaDetection)
    {
        EditHomeLayout = new(_ => editHomeLayout(), _ => session.HomeLayout == HomeLayout.Custom);
        JavaDetection = javaDetection;
        Session = session;
        MemoryAllocation = new(session.NotifyTask);
        Other = new(session);
        _assetsDirectory = session.ResourceAssetsDirectory;
        _librariesDirectory = session.ResourceLibrariesDirectory;
        _isolation = session.SavedSettings.VersionIsolation;
        _java = string.IsNullOrWhiteSpace(session.SavedSettings.JavaPath) || session.SavedSettings.JavaPath.Trim() == "自动选择" ? "" : session.SavedSettings.JavaPath;
        _authlib = session.SavedSettings.AuthlibInjectorPath;
        MemoryAllocation.LoadMemoryMb(session.SavedSettings.MemoryMb);
        MemoryAllocation.IsAutomatic = session.SavedSettings.AutomaticMemory; MemoryAllocation.OptimizeBeforeLaunch = session.SavedSettings.OptimizeMemory; _jvm = session.SavedSettings.JvmArguments;
        GcMode = session.SavedSettings.GcMode;
        MemoryAllocation.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MemoryAllocationViewModel.AllocatedMemoryGb) or nameof(MemoryAllocationViewModel.IsAutomatic) or nameof(MemoryAllocationViewModel.OptimizeBeforeLaunch)) QueueSave(nameof(MemoryAllocation));
        };
        JavaDetection.UpdateSelection(JavaPath);
        BrowseJava = new(_ => { var dialog = new OpenFileDialog { Filter = "Java|java.exe;javaw.exe" }; if (dialog.ShowDialog() == true) JavaPath = dialog.FileName; });
        ClearJava = new(_ => JavaPath = "", _ => !IsJavaAutoSelected);
        BrowseAssets = new(_ => { var dialog = new OpenFolderDialog { Title = "选择 assets 目录" }; if (dialog.ShowDialog() == true) AssetsDirectory = dialog.FolderName; });
        ClearAssets = new(_ => AssetsDirectory = "", _ => AssetsDirectory.Length > 0);
        BrowseLibraries = new(_ => { var dialog = new OpenFolderDialog { Title = "选择 libraries 目录" }; if (dialog.ShowDialog() == true) LibrariesDirectory = dialog.FolderName; });
        ClearLibraries = new(_ => LibrariesDirectory = "", _ => LibrariesDirectory.Length > 0);
        BrowseAuthlibInjector = new(_ => { var dialog = new OpenFileDialog { Filter = "authlib-injector|*.jar", Title = "选择 authlib-injector" }; if (dialog.ShowDialog() == true) AuthlibInjectorPath = dialog.FileName; });
        ClearAuthlibInjector = new(_ => AuthlibInjectorPath = "", _ => AuthlibInjectorPath.Length > 0);
        BrowseBackground = new(async _ =>
        {
            var dialog = new OpenFileDialog { Title = "选择背景图片", Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp", CheckFileExists = true, Multiselect = false };
            if (dialog.ShowDialog(System.Windows.Application.Current.MainWindow) != true) return;
            await ChangeBackgroundAsync(dialog.FileName);
        }, _ => !_importingBackground);
        ResetBackground = new(async _ => await ChangeBackgroundAsync(null), _ => !_importingBackground && session.CanResetBackground);
        ResetBackgroundSize = new(_ =>
        {
            Session.BackgroundImageMode = "Auto";
            Session.BackgroundImageZoom = 100;
            Session.NotifyTask("已恢复默认背景尺寸。", false);
        });
        RefreshWallpaper = new(async _ => await Session.RefreshWallpaperAsync());
        RefreshWallpaperList = new(async _ => await LoadWallpapersAsync(true));
        LoadMoreWallpapers = new(_ => LoadMoreWallpapersCore(), _ => HasMoreWallpapers);
        SelectWallpaper = new(parameter =>
        {
            if (parameter is WallpaperChoiceViewModel choice) SelectedWallpaper = choice;
        });
        ResetWallpaperProperties = new(_ =>
        {
            foreach (WallpaperPropertyEditorViewModel editor in WallpaperProperties) editor.Reset();
            Session.NotifyTask("已重置壁纸参数。", false);
        });
        Session.PropertyChanged += OnSessionPropertyChanged;
        _initializing = false;
    }

    /// <summary>串行保存；写入期间的修改合并到下一轮，不丢失最后一次编辑。</summary>
    private void QueueSave([CallerMemberName] string property = "")
    {
        if (_initializing) return;
        _pendingFields.Add(property);
        if (!_saving) _ = SavePendingAsync();
    }
    private async Task SavePendingAsync()
    {
        _saving = true;
        try
        {
            while (_pendingFields.Count > 0)
            {
                var property = _pendingFields.First();
                _pendingFields.Remove(property);
                await SaveEditedAsync(property);
            }
        }
        finally { _saving = false; }
    }
    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PreviewSession.WallpaperStaticMode))
            Changed(nameof(HasWallpaperProperties));
        if (e.PropertyName is nameof(PreviewSession.WallpaperProject))
        {
            if (!Session.IsWallpaperLoading && !_wallpapersLoading) SyncWallpaperSelection();
            LoadWallpaperProperties();
        }
        if (e.PropertyName is nameof(PreviewSession.SelectedRoot))
        {
            _initializing = true;
            try
            {
                AssetsDirectory = Session.ResourceAssetsDirectory;
                LibrariesDirectory = Session.ResourceLibrariesDirectory;
            }
            finally { _initializing = false; }
        }
    }
    private async Task ApplySelectedWallpaperAsync(WallpaperChoiceViewModel wallpaper)
    {
        await Session.UseWallpaperAsync(wallpaper.Option.ProjectPath);
        LoadWallpaperProperties();
    }
    private void LoadWallpaperProperties()
    {
        WallpaperProperties.Clear();
        foreach (WallpaperProperty property in Session.WallpaperProperties)
        {
            var editor = new WallpaperPropertyEditorViewModel(property, Session.GetWallpaperPropertyValue(property.Key));
            editor.ValueChanged += (key, value) => Session.SetWallpaperProperty(key, value);
            WallpaperProperties.Add(editor);
        }
        Changed(nameof(HasWallpaperProperties));
    }
    private async Task LoadWallpapersAsync(bool force = false)
    {
        if (_wallpapersLoading || (_wallpapersLoaded && !force)) return;
        _wallpapersLoading = true;
        WallpaperListStatus = "正在读取本地壁纸…";
        try
        {
            IReadOnlyList<WallpaperOption> wallpapers = await Task.Run(() => WallpaperEngineService.GetLocalWallpapers(force));
            if (force) await Session.RetrySkinWallpaperAsync(wallpapers);
            _allWallpapers = wallpapers;
            _wallpapersLoaded = true;
            ApplyWallpaperFilter(false);
            LoadWallpaperProperties();
            UpdateWallpaperStatus();
            if (force) Session.NotifyTask($"已刷新壁纸列表，共 {wallpapers.Count} 张。", false);
        }
        catch (Exception error)
        {
            _allWallpapers = [];
            _filteredWallpapers = [];
            VisibleWallpapers.Clear();
            WallpaperRows.Clear();
            SelectedWallpaper = null;
            Changed(nameof(HasMoreWallpapers));
            WallpaperListStatus = "读取本地壁纸失败：" + Infrastructure.Runtime.RuntimeSupport.Error(error);
            if (force) Session.NotifyTask(WallpaperListStatus, true);
        }
        finally
        {
            _wallpapersLoading = false;
        }
    }
    private void LoadMoreWallpapersCore()
    {
        if (!HasMoreWallpapers) return;
        AddNextWallpapers();
        UpdateWallpaperStatus();
    }
    private void AddNextWallpapers()
    {
        int start = VisibleWallpapers.Count;
        foreach (WallpaperOption option in _filteredWallpapers.Skip(start).Take(WallpaperPageSize))
            VisibleWallpapers.Add(new WallpaperChoiceViewModel(option));
        for (int index = start; index < VisibleWallpapers.Count; index += 3)
            WallpaperRows.Add(new WallpaperRowViewModel(VisibleWallpapers.Skip(index).Take(3).ToArray()));
        SyncWallpaperSelection();
        Changed(nameof(HasMoreWallpapers));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }
    private void SyncWallpaperSelection()
    {
        // 皮肤切换和列表分页只同步选中态，不重新加载已经在播放的壁纸。
        _suppressWallpaperApply = true;
        try
        {
            SelectedWallpaper = VisibleWallpapers.FirstOrDefault(item =>
                string.Equals(item.Option.ProjectPath, Session.WallpaperProject, StringComparison.OrdinalIgnoreCase));
        }
        finally { _suppressWallpaperApply = false; }
    }
    private void ApplyWallpaperFilter(bool animate)
    {
        if (!_wallpapersLoaded) return;
        WallpaperKind? kind = WallpaperKindFilter switch
        {
            "视频" => WallpaperKind.Video,
            "场景" => WallpaperKind.Scene,
            "Web" => WallpaperKind.Web,
            "图片" => WallpaperKind.Image,
            _ => null
        };
        string query = WallpaperSearch.Trim();
        _filteredWallpapers = _allWallpapers
            .Where(option => (kind is null || option.Kind == kind)
                && (query.Length == 0 || option.Title.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        VisibleWallpapers.Clear();
        WallpaperRows.Clear();
        AddNextWallpapers();
        UpdateWallpaperStatus();
        if (animate) WallpaperFilterChanged?.Invoke();
    }
    private void UpdateWallpaperStatus()
    {
        WallpaperListStatus = _allWallpapers.Count == 0
            ? "未找到本地 Wallpaper Engine 壁纸"
            : _filteredWallpapers.Count == 0
                ? "没有匹配的壁纸"
                : _filteredWallpapers.Count == _allWallpapers.Count
                    ? $"已找到 {_allWallpapers.Count} 个壁纸，显示 {VisibleWallpapers.Count} 个"
                    : $"已找到 {_allWallpapers.Count} 个壁纸，筛选后 {_filteredWallpapers.Count} 个，显示 {VisibleWallpapers.Count} 个";
    }
    /// <summary>通过原生文件选择器导入图片；操作期间避免重复导入与清理。</summary>
    private async Task ChangeBackgroundAsync(string? path)
    {
        _importingBackground = true; Changed(nameof(BackgroundActionText));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        try
        {
            if (path != null) await Session.SetCustomBackgroundAsync(path, notify: true);
            else
            {
                await Session.ResetBackgroundAsync();
                if (Session.BackgroundError.Length > 0) Session.NotifyTask(Session.BackgroundError, true);
                else Session.NotifyTask("已恢复默认背景。", false);
            }
        }
        finally
        {
            _importingBackground = false; Changed(nameof(BackgroundActionText));
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }
    /// <summary>只检查路径格式；Java 是否可用留到启动时解析，避免 Java 未安装时无法保存设置。</summary>
    private async Task SaveEditedAsync(string property)
    {
        Notice = "";
        try
        {
            // 只提交本次改动，避免覆盖 Java 安装引导等其他入口刚更新的设置。
            var edited = Session.SavedSettings.Copy();
            if (property == nameof(JavaPath))
            {
                JavaError = !string.IsNullOrWhiteSpace(JavaPath) && !Path.IsPathFullyQualified(JavaPath.Trim()) ? "请输入完整路径，也可以留空。" : "";
                if (JavaError.Length > 0) { Notice = "尚未保存，请修正 Java 路径。"; return; }
                edited.JavaPath = JavaPath.Trim();
            }
            if (property == nameof(AuthlibInjectorPath))
            {
                if (AuthlibInjectorPath.Trim().Length > 0 && !File.Exists(AuthlibInjectorPath.Trim()))
                { Notice = "authlib-injector 文件不存在，请重新选择或留空自动下载。"; return; }
                edited.AuthlibInjectorPath = AuthlibInjectorPath.Trim();
            }
            if (property == nameof(MemoryAllocation))
            {
                if (!MemoryAllocation.IsAutomatic) edited.MemoryMb = MemoryAllocation.MemoryMb;
                edited.AutomaticMemory = MemoryAllocation.IsAutomatic;
                edited.OptimizeMemory = MemoryAllocation.OptimizeBeforeLaunch;
            }
            if (property == nameof(VersionIsolation)) edited.VersionIsolation = VersionIsolation;
            if (property == nameof(JvmArguments)) edited.JvmArguments = JvmArguments;
            if (property == nameof(GcMode)) edited.GcMode = GcMode;
            if (property is nameof(AssetsDirectory) or nameof(LibrariesDirectory))
            {
                var assets = property == nameof(AssetsDirectory) ? AssetsDirectory : Session.ResourceAssetsDirectory;
                var libraries = property == nameof(LibrariesDirectory) ? LibrariesDirectory : Session.ResourceLibrariesDirectory;
                await Session.SaveResourceDirectoriesAsync(assets, libraries);
                Notice = "已自动保存。"; return;
            }
            var saved = await Session.SaveGlobalSettingsAsync(edited);
            Notice = !saved ? "设置未能自动保存，请检查程序目录的写入权限。" : "已自动保存。";
            if (!saved) Session.NotifyTask(Notice, true);
        }
        catch(Exception error){Notice=Session.NotifyResult(Infrastructure.Runtime.RuntimeSupport.Error(error), true);}
    }
}

public sealed record StartupAnimationOption(StartupAnimationMode Value, string Label);
public sealed record BackgroundSizeOption(string Value, string Label);
public sealed record GcOption(string Value, string Label);
