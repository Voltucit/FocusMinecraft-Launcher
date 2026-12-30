using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Features.Downloads.Models;
using FocusMinecraftLauncher.Preview;

namespace FocusMinecraftLauncher.Features.Downloads.ViewModels;

public sealed class DependencyViewModel
{
    public ResourceProject Project { get; }
    public ResourceDependency Dependency { get; }
    public string Requirement => Dependency.Requirement;
    public string Kind => Dependency.Required ? "必需" : "可选";
    public string Compatibility => ResourceText.VersionSummary(Dependency.GameVersions) + (Dependency.Environment == null ? "" : " / " + Dependency.Environment);
    public UiCommand Open { get; }
    public DependencyViewModel(ResourceProject project, ResourceDependency dependency, Action<string, bool> open)
    { Project = project; Dependency = dependency; Open = new(_ => open(project.Id, false)); }
}

/// <summary>资源详情和列表共用文件选择，按实际加载器筛选及游戏版本系列展示，不改变精确兼容声明。</summary>
public sealed partial class ResourceDetailViewModel : ObservableObject, IDisposable
{
    private readonly Action<ResourceFileItem> _preview;
    private readonly Action<GalleryPreviewViewModel> _showImage;
    private ResourceProject _boundProject;
    private IReadOnlyList<ResourceFileItem> _boundFiles;
    private bool _loading;
    private double _loadingPercent;
    private string _notice = "";
    private bool _retryVisible;
    private int _tab;
    public ResourceEntryViewModel Entry { get; }
    public ResourceProject Project => Entry.Project;
    public DownloadScrollPosition FileScroll { get; } = new();
    public DownloadScrollPosition IntroScroll { get; } = new();
    public DownloadScrollPosition DependencyScroll { get; } = new();
    public ObservableCollection<DependencyViewModel> Dependencies => Entry.Dependencies;
    public GalleryPreviewViewModel? Gallery { get; private set; }
    public ResourceFileItem? SelectedFile
    {
        get => Entry.SelectedFile;
        set
        {
            // 下拉框在更换数据源时短暂清空选中项，不能当成用户选择。
            if (value != null && !_updatingVersions && !ReferenceEquals(value, Entry.SelectedFile))
                SelectFile(value);
        }
    }
    public int SelectedTab
    {
        get => _tab;
        set
        {
            if (!Set(ref _tab, value)) return;
            if (value == 1) EnsureGallery();
            if (value is 2 or 3 && !_versionsReady) RebuildVersions();
            else if (value == 3) _ = Entry.ResolveDependenciesAsync();
        }
    }
    public string Notice { get => _notice; private set => Set(ref _notice, value); }
    /// <summary>失败的提示旁边给一个重试按钮；加载中的提示不出按钮。</summary>
    public bool ShowRetry => _retryVisible;
    /// <summary>详情读取中或失败时把原因写在页面顶部，失败也不再打断导航。</summary>
    public void ShowNotice(string text, bool failed = false)
    {
        if (_retryVisible != failed) { _retryVisible = failed; Changed(nameof(ShowRetry)); }
        Notice = text;
    }
    public void ClearNotice()
    {
        if (Notice.Length > 0) Notice = "";
        if (_retryVisible) { _retryVisible = false; Changed(nameof(ShowRetry)); }
    }
    public bool IsLoading
    {
        get => _loading;
        private set
        {
            if (!Set(ref _loading, value)) return;
            Changed(nameof(CanRetryFiles));
            Changed(nameof(EmptyMessage));
            Changed(nameof(CanResetFilters));
        }
    }
    public double LoadingPercent { get => _loadingPercent; private set => Set(ref _loadingPercent, value); }
    public string LoadingText => IsLoading ? $"正在加载资源详情（{LoadingPercent:0}%）" : "";
    public void BeginLoading()
    {
        LoadingPercent = 0; IsLoading = true; Changed(nameof(LoadingText));
    }
    public void ReportLoading(double percent)
    {
        LoadingPercent = Math.Clamp(percent, 0, 100); Changed(nameof(LoadingText));
    }
    public void FinishLoading()
    {
        LoadingPercent = 100; IsLoading = false; Changed(nameof(LoadingText));
    }
    public void StopLoading()
    {
        IsLoading = false; Changed(nameof(LoadingText));
    }
    public IEnumerable<ResourceFileItem> AvailableFiles => HideTesting ? Project.Files.Where(file => !file.IsPrerelease) : Project.Files;
    public bool HasFiles => Project.Files.Count > 0;
    /// <summary>读取结束但没有任何文件时提供重新读取入口。</summary>
    public bool CanRetryFiles => !HasFiles && !IsLoading;
    public bool HasGallery => Gallery != null;
    public bool HasDependencies => Dependencies.Count > 0;
    public string DependencyStatus => Entry.DependencyStatus;
    public UiCommand Back { get; }
    public UiCommand CopyName { get; }
    /// <summary>重新读取本项目详情；读不到时页面里给一个重试入口，而不是弹红色提示条。</summary>
    public UiCommand Retry { get; }

    public ResourceDetailViewModel(PreviewSession session, ResourceEntryViewModel entry, Action back, Action<ResourceFileItem> preview, Action<GalleryPreviewViewModel> showImage, ResourceFilter? filter = null, Action? retry = null)
    {
        Entry = entry; _preview = preview; _boundProject = Project; _boundFiles = Project.Files;
        Back = new(_ => back());
        ResetFilters = new(_ =>
        {
            Set(ref _hideTesting, false, nameof(HideTesting));
            ApplyFilter(null);
        });
        _showImage = showImage;
        Retry = new(_ => retry?.Invoke(), _ => retry is not null);
        CopyName = new(_ =>
        {
            try { Clipboard.SetText(Project.Name); Notice = session.NotifyResult("名称已复制"); }
            catch (ExternalException) { Notice = session.NotifyResult("剪贴板正被占用，请重试。", true); }
        });
        entry.PropertyChanged += EntryChanged;
        ApplyFilter(filter);
        RefreshDependencies();
    }
    private void EntryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName))
        {
            // 两个平台分批到达时，即使文件数量不变，也可能已经替换了文件对象。
            if (!ReferenceEquals(_boundProject, Project) || !ReferenceEquals(_boundFiles, Project.Files))
            {
                _boundProject = Project;
                _boundFiles = Project.Files;
                if (SelectedTab == 1) EnsureGallery();
                if (_versionsReady) RebuildVersions(resetScroll: false);
                else Changed(nameof(AvailableFiles));
                Changed(nameof(HasFiles));
                Changed(nameof(CanRetryFiles));
            }
            Changed(nameof(Project));
        }
        if (e.PropertyName is nameof(ResourceEntryViewModel.HasDependencies) or nameof(ResourceEntryViewModel.DependencyStatus))
            RefreshDependencies();
        if (e.PropertyName != nameof(ResourceEntryViewModel.SelectedFile) || _updatingVersions
            || !ReferenceEquals(_boundProject, Project) || !ReferenceEquals(_boundFiles, Project.Files)) return;

        if (_versionsReady && VisibleFiles.Count == 0 && SelectedFile != null)
        {
            Entry.SelectedFile = null;
            return;
        }
        Changed(nameof(SelectedFile));
        RefreshDependencies();
        foreach (var row in VisibleFiles) row.Refresh();
        if (SelectedTab == 3 && !Entry.IsExpanded) _ = Entry.ResolveDependenciesAsync();
    }
    // 只在查看图片时加载图库。补齐版本列表不重复创建图片或发起请求。
    private void EnsureGallery()
    {
        if (Gallery == null ? Project.Gallery.Length == 0 : Gallery.Items.Select(item => item.Source).SequenceEqual(Project.Gallery)) return;
        Gallery?.Dispose();
        Gallery = Project.Gallery.Length == 0 ? null : new(Project.TitleText, Project.Gallery, _showImage);
        Changed(nameof(Gallery));
        Changed(nameof(HasGallery));
    }
    private void RefreshDependencies()
    {
        Changed(nameof(DependencyStatus));
        Changed(nameof(HasDependencies));
        if (SelectedFile is { } selected)
            VisibleFiles.FirstOrDefault(row => ReferenceEquals(row.File, selected))?.Refresh();
    }
    public void Dispose()
    {
        Entry.PropertyChanged -= EntryChanged;
        Gallery?.Dispose();
    }
}
