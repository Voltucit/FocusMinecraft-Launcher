using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Features.Downloads.Models;
using FocusMinecraftLauncher.Infrastructure.Runtime;
using FocusMinecraftLauncher.Preview;
using FocusMinecraftLauncher.Presentation;
namespace FocusMinecraftLauncher.Features.Home.ViewModels.Instances;

/// <summary>实例内的 Mod、资源包与光影包共用的文件列表；只从归档元数据展示版本，不根据文件名声明兼容性。</summary>
public sealed class InstanceContentViewModel : ObservableObject, IDisposable
{
    private readonly PreviewSession _session;
    private readonly InstanceContentKind _kind;
    private string _query="",_error="",_notice="",_updateSummary="";
    private bool _confirm,_busy,_editing,_reloadRequested,_forceReloadRequested,_disposed,_hasOpened;
    private Dictionary<string, CachedRow> _cachedRows = new(StringComparer.Ordinal);
    private ContentContext? _loadedContext;
    private readonly record struct ContentContext(string GameDirectory, string Version, string Loader);
    private readonly record struct FileStamp(long Length, DateTime LastWriteUtc, DateTime CreationUtc);
    private readonly record struct RowInput(FileStamp Stamp, string DisplayStyle, ResourceOrigin? Origin, string? OptiFineEdition);
    private sealed record CachedRow(RowInput Input, PreviewModRow Row);
    private CancellationTokenSource? _detailsLookup;
    private CancellationTokenSource? _iconLookup;
    private bool _openingDetails,_checking,_hasCheckedUpdates,_hasAvailableUpdates;
    private bool CanEdit=>!_busy&&!_editing&&!_session.IsApplyingIsolation&&!_session.Tasks.Any(t=>t.IsActive&&t.Root==Instance.Root&&(!Instance.UsesGameIsolation||t.InstanceId==Instance.Id));
    public PreviewInstance Instance { get; }
    /// <summary>当前页面管理的内容类型；决定目录、扩展名与可用的操作。</summary>
    public InstanceContentKind Kind=>_kind;
    public string Label=>_kind switch{InstanceContentKind.ResourcePack=>"资源包",InstanceContentKind.Shader=>"光影包",_=>"Mod"};
    private readonly BatchCollection<PreviewModRow> _items = [];
    public ObservableCollection<PreviewModRow> Items => _items;
    private int _selectedCount, _checkableCount;
    private bool _bulkSelection;
    public ICollectionView FilteredItems { get; }
    public bool SupportsMods=>Instance.SupportsMods;
    /// <summary>资源包与光影包不依赖加载器，任何游戏都能管理。</summary>
    public bool SupportsKind=>_kind!=InstanceContentKind.Mod||Instance.SupportsMods;
    /// <summary>只有 Mod 能通过改扩展名停用，Minecraft 的资源包与光影包没有这个约定。</summary>
    public bool SupportsToggle=>_kind==InstanceContentKind.Mod;
    public bool CanDownload=>SupportsToggle;
    private string FolderName=>_kind switch{InstanceContentKind.ResourcePack=>"resourcepacks",InstanceContentKind.Shader=>"shaderpacks",_=>"mods"};
    private string FileExtension=>SupportsToggle?".jar":".zip";
    private int ManualUpdateCheckThreshold => _kind == InstanceContentKind.Mod ? 50 : 10;
    private bool RequiresManualUpdateCheck =>
        _checkableCount >= ManualUpdateCheckThreshold;
    public bool IsLoading=>_busy;
    public bool ShowList=>!IsLoading&&!FilteredItems.IsEmpty;
    public bool HasSelection=>SelectedCount>0;
    public int SelectedCount => _selectedCount;
    public string SelectionText=>$"已选 {SelectedCount} 项";
    public string Notice {get=>_notice;private set=>Set(ref _notice,value); }
    /// <summary>提示拖放安装入口；管理员身份运行时 Windows 会拦截来自资源管理器的拖放。</summary>
    public string DropNotice=>!SupportsKind?"":RuntimeSupport.IsElevated?"管理员身份运行时系统会拦截拖放，请改用「从文件安装」。":"也可以把 "+FileExtension+" 文件直接拖到本页安装。";
    public string StateText=>!SupportsKind?"当前游戏未配置 Mod 加载器。":_busy?"正在读取 "+Label:_error.Length>0?_error:FilteredItems.IsEmpty?Items.Count==0?"尚未安装 "+Label:"没有匹配的 "+Label:"";
    public string Query
    {
        get => _query;
        set
        {
            if (!Set(ref _query, value)) return;
            FilteredItems.Refresh();
            Changed(nameof(ShowList)); Changed(nameof(StateText)); Changed(nameof(AllVisibleSelected));
        }
    }
    public bool AllVisibleSelected
    {
        get => HasSelection && !FilteredItems.IsEmpty && (SelectedCount == Items.Count ||
            FilteredItems.Cast<PreviewModRow>().All(item => item.IsSelected));
        set => SetSelection(FilteredItems.Cast<PreviewModRow>(), value);
    }

    private void SetSelection(IEnumerable<PreviewModRow> rows, bool selected)
    {
        _bulkSelection = true;
        try { foreach (var row in rows) row.IsSelected = selected; }
        finally { _bulkSelection = false; SelectionChanged(); }
    }

    private void SelectionChanged()
    {
        ConfirmRemove = false;
        Changed(nameof(HasSelection)); Changed(nameof(SelectedCount)); Changed(nameof(SelectionText));
        Changed(nameof(AllVisibleSelected));
        CommandManager.InvalidateRequerySuggested();
    }

    private bool MatchesFilter(object value) => value is PreviewModRow row &&
        (_query.Length == 0 || row.Name.Contains(_query, StringComparison.OrdinalIgnoreCase)
        || row.FileName.Contains(_query, StringComparison.OrdinalIgnoreCase)
        || row.Tags.Contains(_query, StringComparison.OrdinalIgnoreCase)
        || row.Description.Contains(_query, StringComparison.OrdinalIgnoreCase));

    private bool IsCurrentRow(PreviewModRow row) =>
        _cachedRows.TryGetValue(row.FullPath, out var cached) && ReferenceEquals(cached.Row, row);
    public bool ConfirmRemove {get=>_confirm;set=>Set(ref _confirm,value);}
    public UiCommand EnableSelected {get;}
    public UiCommand DisableSelected {get;}
    public UiCommand ClearSelection {get;}
    public UiCommand RequestRemove {get;}
    public UiCommand CancelRemove {get;}
    public UiCommand RemoveSelected {get;}
    public UiCommand OpenFolder {get;}
    public UiCommand InstallFiles {get;}
    public UiCommand DownloadMods {get;}
    public UiCommand OpenModDetails {get;}
    public bool IsOpeningDetails
    {get=>_openingDetails;private set{if(Set(ref _openingDetails,value))CommandManager.InvalidateRequerySuggested();}}
    public UiCommand Reload {get;}
    public UiCommand CheckUpdates {get;}
    public UiCommand UpdateSelected {get;}
    public bool IsCheckingUpdates
    {
        get => _checking;
        private set
        {
            if (!Set(ref _checking, value)) return;
            Changed(nameof(IsIdle));
            Changed(nameof(UpdateSummary));
            CommandManager.InvalidateRequerySuggested();
        }
    }
    public bool IsIdle=>!_busy&&!_checking;
    /// <summary>沿用检查结果区域，在大列表尚未检查时显示手动检查提示。</summary>
    public string UpdateSummary
    {
        get => _updateSummary.Length == 0 && !IsLoading && !IsCheckingUpdates && _error.Length == 0 && RequiresManualUpdateCheck
            ? $"{Label}较多，点击「检查更新」后开始，可能需要较长时间。"
            : _updateSummary;
        private set => Set(ref _updateSummary, value);
    }
    public bool HasAvailableUpdates { get => _hasAvailableUpdates; private set => Set(ref _hasAvailableUpdates, value); }
    public InstanceContentViewModel(PreviewSession session,PreviewInstance instance,InstanceContentKind kind)
    {
        _session=session;Instance=instance;_kind=kind;FilteredItems=new ListCollectionView(Items);
        FilteredItems.Filter = MatchesFilter;
        EnableSelected=new(async _=>await ChangeAsync(true),_=>CanEdit&&HasSelection);
        DisableSelected=new(async _=>await ChangeAsync(false),_=>CanEdit&&HasSelection);
        ClearSelection = new(_ => SetSelection(Items, false));
        RequestRemove=new(_=>ConfirmRemove=true,_=>CanEdit&&HasSelection);CancelRemove=new(_=>ConfirmRemove=false);
        RemoveSelected=new(async _=>await RemoveAsync(),_=>CanEdit&&HasSelection&&ConfirmRemove);
        OpenFolder=new(_=>{try {var directory=Path.Combine(instance.GameDirectory,FolderName);Directory.CreateDirectory(directory);RuntimeSupport.OpenFolder(directory);}catch(Exception error){Notice=_session.NotifyResult(RuntimeSupport.Error(error), true);}},_=>SupportsKind);
        InstallFiles=new(async _=>await InstallAsync(),_=>CanEdit&&SupportsKind);
        OpenModDetails=new(async value=>{if(value is PreviewModRow row)await OpenDetailsAsync(row);},
            value=>!_disposed&&!_busy&&!_editing&&!IsOpeningDetails&&value is PreviewModRow row&&IsCurrentRow(row));

        // 带上本实例的游戏版本与加载器，下载页据此自动筛选：直接把“找 Mod”落在兼容范围内。
        DownloadMods=new(_=>{
            session.PendingResourceFilter=new(instance.Version,LoaderKey(instance.Loader));
            session.DownloadTab=2;session.Navigate(Navigation.MainPage.Downloads);
        },_=>CanDownload&&SupportsMods);
        Reload=new(async _=>await LoadAsync(forceReload: true),_=>!_busy);
        CheckUpdates=new(async _=>await CheckUpdatesAsync(manual: true),_=>SupportsKind&&IsIdle&&Items.Any(item=>item.CanCheckUpdate));
        UpdateSelected=new(async _=>await UpdateAsync(),_=>SupportsKind&&IsIdle&&HasSelection&&Items.Any(item=>item.IsSelected&&item.Update?.HasUpdate==true));
        session.InstanceContentChanged += ContentChanged;
    }
    /// <summary>按已记录来源或文件内容查找项目，在现有下载页打开详情。只有“下载新 Mod”会带入当前实例的筛选条件。</summary>
    private async Task OpenDetailsAsync(PreviewModRow row)
    {
        using var lookup=new CancellationTokenSource();_detailsLookup=lookup;IsOpeningDetails=true;
        Notice="正在查找 "+row.Name+" 的资源详情…";
        try
        {
            var projectId=row.ProjectId.Length>0?row.ProjectId:row.Update?.ProjectId;
            if(string.IsNullOrWhiteSpace(projectId))projectId=await ModUpdateService.FindProjectAsync(row.FullPath,lookup.Token);
            lookup.Token.ThrowIfCancellationRequested();
            if(_disposed||!IsCurrentRow(row))return;
            if(string.IsNullOrWhiteSpace(projectId)){Notice=_session.NotifyResult("未找到这个 "+Label+" 的在线资源记录，无法打开详情。", true);return;}
            row.ProjectId=projectId;Notice="";
            _session.PendingResourceDetail=new(projectId,row.Name);
            _session.Navigate(Navigation.MainPage.Downloads);
        }
        catch(OperationCanceledException)when(lookup.IsCancellationRequested){}
        catch(Exception error){if(!_disposed){Notice=_session.NotifyResult("无法打开资源详情："+ResourceError(error), true);_session.Log("查找资源项目失败 ["+CommunitySource.Current.Name+"; UA="+CommunitySource.UserAgent+"]："+RuntimeSupport.SafeText(error.ToString()));}}
        finally{if(ReferenceEquals(_detailsLookup,lookup))_detailsLookup=null;IsOpeningDetails=false;}
    }
    /// <summary>离开本页时取消来源查询，防止请求完成后抢回导航。</summary>
    public void CancelOpenDetails(){_detailsLookup?.Cancel();if(IsOpeningDetails)Notice="";}
    public async Task LoadAsync(bool forceReload = false)
    {
        if (!SupportsKind || _disposed) return;
        _hasOpened = true;
        if (_busy)
        {
            _reloadRequested = true;
            _forceReloadRequested |= forceReload;
            return;
        }

        CancelOpenDetails();
        _busy = true;
        _error = "";
        NotifyLoadState();
        try
        {
            var configuration = ((App)System.Windows.Application.Current).Configuration;
            var initialOptions = Instance.Options;
            var context = GetContentContext();
            var cachedRows = _cachedRows;
            var kind = _kind;
            var folder = FolderName;
            var extension = FileExtension;
            var (options, rows) = await Task.Run(() =>
            {
                var options = InstanceStore.Read(Instance);
                var directory = Path.Combine(context.GameDirectory, folder);
                var rows = new Dictionary<string, CachedRow>(StringComparer.Ordinal);
                if (!Directory.Exists(directory)) return (options, rows);

                var displayStyle = kind == InstanceContentKind.Mod
                    ? configuration.ReadText("downloads", "modManagementStyle")
                    : "";
                var origins = options.ResourcesFor(Instance);
                foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
                {
                    var enabled = !file.Name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
                    var archiveName = enabled ? file.Name : file.Name[..^9];
                    if ((!enabled && kind != InstanceContentKind.Mod)
                        || !archiveName.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
                        || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        continue;

                    var stamp = new FileStamp(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
                    ResourceOrigin? origin = null;
                    if (kind == InstanceContentKind.Mod)
                    {
                        origin = origins.GetValueOrDefault("mods/" + file.Name);
                        if (!enabled && origin is null) origin = origins.GetValueOrDefault("mods/" + archiveName);
                    }
                    var optiFine = options.OptiFineMod is { } component && component.FileName == archiveName
                        ? component.Edition
                        : null;
                    var input = new RowInput(stamp, displayStyle, origin, optiFine);
                    var row = !forceReload && cachedRows.TryGetValue(file.FullName, out var cached)
                        && cached.Input == input && cached.Row.ReadError.Length == 0
                        ? cached
                        : new CachedRow(input, ReadRow(file.FullName, enabled, input, kind));
                    rows.Add(file.FullName, row);
                }
                return (options, rows);
            });
            if (_disposed) return;
            if (context != GetContentContext())
            {
                _reloadRequested = true;
                _forceReloadRequested |= forceReload;
                return;
            }

            var keepUpdates = !forceReload && _loadedContext == context;
            var changed = ApplyRows(rows, keepUpdates);
            _cachedRows = rows;
            if (!keepUpdates && _loadedContext is not null)
            {
                foreach (var row in Items)
                {
                    row.Update = null;
                    row.UpdateText = "";
                }
            }
            _loadedContext = context;

            if ((changed || !keepUpdates) && !_checking && (!_editing || HasAvailableUpdates))
            {
                var available = Items.Count(row => row.Update?.HasUpdate == true);
                HasAvailableUpdates = available > 0;
                UpdateSummary = available > 0 ? AvailableUpdateSummary(available) : "";
            }
            if (ReferenceEquals(Instance.Options, initialOptions)) Instance.Options = options;
            Instance.RefreshOptiFineState();
            _session.SignalInstances();
            if (changed)
            {
                _iconLookup?.Cancel();
                _ = LoadIconsAsync();
            }
        }
        catch (Exception error) { _error = RuntimeSupport.Error(error); }
        finally
        {
            _busy = false;
            NotifyLoadState();
            Changed(nameof(SelectedCount)); Changed(nameof(HasSelection)); Changed(nameof(SelectionText));
            Changed(nameof(AllVisibleSelected));
            if (_reloadRequested && !_disposed)
            {
                var force = _forceReloadRequested;
                _reloadRequested = _forceReloadRequested = false;
                _ = LoadAsync(force);
            }
            else if (SupportsKind && !_hasCheckedUpdates && !_disposed && _error.Length == 0 &&
                !RequiresManualUpdateCheck && Items.Any(item => item.CanCheckUpdate))
                _ = CheckUpdatesAsync();
        }
    }

    private ContentContext GetContentContext() => new(Instance.GameDirectory, Instance.Version, Instance.Loader);

    private void NotifyLoadState()
    {
        Changed(nameof(IsLoading)); Changed(nameof(IsIdle)); Changed(nameof(StateText));
        Changed(nameof(ShowList)); Changed(nameof(UpdateSummary));
        Changed(nameof(SupportsMods)); Changed(nameof(SupportsKind)); Changed(nameof(DropNotice));
        CommandManager.InvalidateRequerySuggested();
    }

    private bool ApplyRows(Dictionary<string, CachedRow> rows, bool keepUpdates)
    {
        var selectedNames = HasSelection ? Items.Where(item => item.IsSelected).Select(item => item.FileName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        var next = new List<PreviewModRow>(rows.Count);
        var addedOrReplaced = 0;
        var firstDifference = -1;
        _checkableCount = _selectedCount = 0;
        foreach (var cached in rows.Values)
        {
            var row = cached.Row;
            _cachedRows.TryGetValue(row.FullPath, out var previous);
            if (!ReferenceEquals(previous?.Row, row))
            {
                addedOrReplaced++;
                row.IsSelected = previous?.Row.IsSelected ?? (selectedNames?.Contains(row.FileName) == true);
                if (keepUpdates && previous != null && previous.Input.Stamp == cached.Input.Stamp)
                {
                    row.Update = previous.Row.Update;
                    row.UpdateText = previous.Row.UpdateText;
                }
                row.PropertyChanged += RowChanged;
            }
            if (row.Enabled && row.CanCheckUpdate) _checkableCount++;
            if (row.IsSelected) _selectedCount++;
            if (firstDifference < 0 && next.Count < Items.Count && !ReferenceEquals(row, Items[next.Count]))
                firstDifference = next.Count;
            next.Add(row);
        }
        if (firstDifference < 0 && next.Count == Items.Count) return false;
        var removed = 0;
        foreach (var old in Items)
        {
            if (!rows.TryGetValue(old.FullPath, out var current)) removed++;
            if (!ReferenceEquals(old, current?.Row)) old.PropertyChanged -= RowChanged;
        }

        // 首次加载和大批变更只通知一次。少量增删保留列表容器、滚动位置和键盘焦点。
        if (Items.Count == 0 || addedOrReplaced + removed > 32)
            _items.Replace(next);
        else
        {
            for (var i = Items.Count - 1; i >= 0; i--)
                if (!rows.ContainsKey(Items[i].FullPath)) Items.RemoveAt(i);
            var moves = 0;
            for (var i = 0; i < next.Count; i++)
            {
                var row = next[i];
                if (!_cachedRows.TryGetValue(row.FullPath, out var previous)) Items.Insert(i, row);
                else
                {
                    if (!ReferenceEquals(Items[i], previous.Row))
                    {
                        if (++moves > 32) { _items.Replace(next); break; }
                        Items.Move(Items.IndexOf(previous.Row), i);
                    }
                    if (!ReferenceEquals(Items[i], row)) Items[i] = row;
                }
            }
        }
        return true;
    }
    private static PreviewModRow ReadRow(string path, bool enabled, RowInput input, InstanceContentKind kind)
    {
        var file = Path.GetFileName(path);
        if (kind != InstanceContentKind.Mod)
        {
            // 资源包与光影包没有统一元数据，展示压缩包名和包内的 pack.png。
            return new(Path.GetFileNameWithoutExtension(file), file, "", "", "")
            { FullPath = path, Enabled = enabled, Version = "", Loader = "", CanOpenDetails = false, Icon = ReadPackIcon(path) };
        }
        var metadata = LocalModMetadata.Read(path);
        var name = input.OptiFineEdition is null ? metadata.Name : "OptiFine";
        var resource = input.Origin;
        var display = input.DisplayStyle switch
        {
            "仅显示文件名" => file,
            "标题显示原名，详情显示文件名" => name,
            _ => resource?.Name ?? name
        };
        var source = resource == null ? "来源未记录"
            : resource.ProjectId.StartsWith("cf-", StringComparison.Ordinal) ? "CurseForge" : "Modrinth";
        return new(display, file, metadata.Description, "", source)
        {
            FullPath = path,
            Enabled = enabled,
            Version = input.OptiFineEdition ?? metadata.Version,
            Loader = input.OptiFineEdition is null ? metadata.Loader : "Forge",
            Icon = metadata.Icon,
            ReadError = metadata.Error,
            ProjectId = resource?.ProjectId ?? ""
        };
    }
    /// <summary>读取压缩包内的 pack.png。封面不可用时保留资源包条目，沿用占位图。</summary>
    private static ImageSource? ReadPackIcon(string path)
    {
        const int maximumIconBytes = 8 * 1024 * 1024;
        try
        {
            using var archive = ZipFile.OpenRead(path);
            var entry = archive.Entries.FirstOrDefault(entry => entry.FullName.Equals("pack.png", StringComparison.OrdinalIgnoreCase));
            if (entry is not { Length: > 0 and <= maximumIconBytes }) return null;

            // ZIP 解压流通常不可寻址。先读入可寻址的缓冲区，确保 WPF 在返回前完成解码。
            var bytes = new byte[(int)entry.Length];
            using (var source = entry.Open()) source.ReadExactly(bytes);
            using var buffer = new MemoryStream(bytes, writable: false);

            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 64;
            image.StreamSource = buffer;
            image.EndInit();
            if (!image.CanFreeze) return null;
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or NotSupportedException
            or UnauthorizedAccessException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }
    private async Task ChangeAsync(bool enabled)
    {
        if(!SupportsToggle){Notice=_session.NotifyResult("只有 Mod 支持启用/禁用。", true);return;}
        _editing=true;Instance.IsEditingContent=true;CommandManager.InvalidateRequerySuggested();
        try
        {
            ModpackArchive.EnsureGameDirectoryWritePath(Instance); _ = ModpackArchive.SafePath(Instance.GameDirectory,"mods");
            foreach(var row in Items.Where(i=>i.IsSelected&&i.Enabled!=enabled).ToArray())
            {
                var target=enabled?row.FullPath[..^9]:row.FullPath+".disabled";
                if(File.Exists(target))throw new IOException("目标文件已存在："+Path.GetFileName(target));
                File.Move(row.FullPath,target);
                var options=InstanceStore.Read(Instance);var old="mods/"+row.FileName;
                if(options.ResourcesFor(Instance).Remove(old,out var origin))options.ResourcesFor(Instance)["mods/"+Path.GetFileName(target)]=origin;
                await InstanceStore.SaveAsync(Instance,options);
            }
            await LoadAsync();Notice=_session.NotifyResult(enabled?"已启用所选 Mod。":"已禁用所选 Mod。");
        }
        catch(Exception error){Notice=_session.NotifyResult(RuntimeSupport.Error(error), true);await LoadAsync();}
        finally{_editing=false;Instance.IsEditingContent=false;CommandManager.InvalidateRequerySuggested();}
    }
    /// <summary>拖拽进来的文件：按当前内容类型校验扩展名，其余忽略。</summary>
    public async Task InstallDroppedAsync(IEnumerable<string> paths)
    {
        if(!SupportsKind){Notice=_session.NotifyResult("当前游戏未配置 Mod 加载器。", true);return;}
        if(!CanEdit){Notice=_session.NotifyResult("当前有正在进行的任务，稍后再安装。", true);return;}
        var extension=FileExtension;
        var files=paths.Where(path=>path.EndsWith(extension,StringComparison.OrdinalIgnoreCase)&&File.Exists(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if(files.Length==0){Notice=_session.NotifyResult("只支持拖入 "+extension+" 格式的"+Label+"文件。", true);return;}
        await InstallAsync(files);
    }
    private async Task InstallAsync(string[]? dropped=null)
    {
        var files=dropped;
        if(files==null)
        {
            var filter=SupportsToggle?"Java Mod|*.jar":"压缩包|*.zip";
            var dialog=new OpenFileDialog{Title="选择"+Label+"文件",Filter=filter,Multiselect=true};if(dialog.ShowDialog()!=true)return;files=dialog.FileNames;
        }
        _editing=true;Instance.IsEditingContent=true;CommandManager.InvalidateRequerySuggested();
        try
        {
            ModpackArchive.EnsureGameDirectoryWritePath(Instance);
            var directory=ModpackArchive.SafePath(Instance.GameDirectory,FolderName);Directory.CreateDirectory(directory);
            foreach(var file in files)
            {using(var archive=ZipFile.OpenRead(file)){if(archive.Entries.Count==0)throw new InvalidDataException(Label+" 文件为空。");}File.Copy(file,ModpackArchive.SafePath(directory,Path.GetFileName(file)),false);}
            await LoadAsync();
            Notice=_session.NotifyResult(dropped==null?"文件已复制，请根据元数据确认游戏和加载器兼容性。":$"已安装 {files.Length} 个{Label}文件，请确认与当前游戏版本兼容。");
        }
        catch(Exception error){Notice=_session.NotifyResult(RuntimeSupport.Error(error), true);await LoadAsync();}
        finally{_editing=false;Instance.IsEditingContent=false;CommandManager.InvalidateRequerySuggested();}
    }
    private async Task RemoveAsync()
    {
        _editing=true;Instance.IsEditingContent=true;CommandManager.InvalidateRequerySuggested();
        try
        {
            ModpackArchive.EnsureGameDirectoryWritePath(Instance); _ = ModpackArchive.SafePath(Instance.GameDirectory,FolderName);
            var options=InstanceStore.Read(Instance);
            foreach(var row in Items.Where(i=>i.IsSelected).ToArray())
            {Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(row.FullPath,Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);if(SupportsToggle){options.ResourcesFor(Instance).Remove("mods/"+row.FileName);if(options.OptiFineMod?.FileName==row.FileName||options.OptiFineMod?.FileName+".disabled"==row.FileName)options.OptiFineMod=null;}}
            await InstanceStore.SaveAsync(Instance,options);ConfirmRemove=false;await LoadAsync();Notice=_session.NotifyResult("所选文件已移入回收站。");
        }
        catch(Exception error){Notice=_session.NotifyResult(RuntimeSupport.Error(error), true);await LoadAsync();}
        finally{_editing=false;Instance.IsEditingContent=false;CommandManager.InvalidateRequerySuggested();}
    }
    /// <summary>压缩包内没有预览图时（光影包基本都没有），按文件内容去 Modrinth 找项目图标；结果按文件版本缓存。</summary>
    private async Task LoadIconsAsync()
    {
        var pending = Items.Where(item => item.Icon is null && item.FullPath.Length > 0).ToArray();
        if (pending.Length == 0) return;
        var lookup = new CancellationTokenSource();
        _iconLookup = lookup;
        try
        {
            var missing = new List<string>();
            foreach (var item in pending)
            {
                var stamp = _cachedRows[item.FullPath].Input.Stamp;
                if (DecodedImages.Get<BitmapSource>(ImageArea.PackIcon, (item.FullPath, stamp.LastWriteUtc.Ticks, stamp.Length)) is { } cached)
                    item.Icon = cached;
                else missing.Add(item.FullPath);
            }
            if (missing.Count == 0) return;

            var addresses = await ModUpdateService.FindIconsAsync(missing, lookup.Token);
            lookup.Token.ThrowIfCancellationRequested();
            foreach (var item in pending)
            {
                if (_disposed || !IsCurrentRow(item) || item.Icon is not null) continue;
                if (!addresses.TryGetValue(item.FileName, out var address)) continue;
                var image = await RemoteArtwork.LoadAsync(address, 64, lookup.Token);
                lookup.Token.ThrowIfCancellationRequested();
                if (image is null || _disposed || !IsCurrentRow(item)) continue;
                var stamp = _cachedRows[item.FullPath].Input.Stamp;
                if (image is BitmapSource bitmap)
                    DecodedImages.Put(ImageArea.PackIcon, (item.FullPath, stamp.LastWriteUtc.Ticks, stamp.Length), bitmap);
                item.Icon = image;
            }
        }
        catch (OperationCanceledException) when (lookup.IsCancellationRequested) { }
        catch (Exception error) { _session.Log("读取资源封面失败：" + RuntimeSupport.Error(error)); }
        finally
        {
            if (ReferenceEquals(_iconLookup, lookup)) _iconLookup = null;
            lookup.Dispose();
        }
    }
    private void RowChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 图标与更新信息由行绑定直接处理，不触发页面重算。
        if (e.PropertyName != nameof(PreviewModRow.IsSelected) || sender is not PreviewModRow row) return;
        _selectedCount += row.IsSelected ? 1 : -1;
        if (!_bulkSelection) SelectionChanged();
    }
    /// <summary>把实例的加载器名映射成下载页筛选用的键；原版等未知加载器返回空串（不筛加载器）。</summary>
    private static string LoaderKey(string loader)=>loader switch{"Fabric"=>"fabric","Forge"=>"forge","NeoForge"=>"neoforge","Quilt"=>"quilt",_=>""};
    private void ContentChanged(string root,string id)
    {
        if (_hasOpened && string.Equals(InstanceStore.Key(root,id),InstanceStore.Key(Instance.Root,Instance.Id),StringComparison.OrdinalIgnoreCase))
            _ = LoadAsync();
    }
    /// <summary>把本地文件映射到 Modrinth 项目，再查同一项目在当前游戏版本下有没有更新。</summary>
    private async Task CheckUpdatesAsync(bool manual = false)
    {
        if (_checking || _disposed || !SupportsKind) return;
        var context = GetContentContext();
        var checkedRows = _cachedRows;
        var mayTakeLong = RequiresManualUpdateCheck;
        const string durationHint = "检查可能耗时较长。";
        _hasCheckedUpdates = true;
        HasAvailableUpdates = false;
        IsCheckingUpdates = true;
        Notice = "";
        UpdateSummary = mayTakeLong ? "正在检查更新，可能需要较长时间…" : "";
        foreach(var row in Items){row.Update=null;row.UpdateText="";}
        try
        {
            var progress = new Progress<string>(text =>
            {
                if (IsCheckingUpdates)
                    UpdateSummary = mayTakeLong ? text.TrimEnd('。') + "。" + durationHint : text;
            });
            var updates=await ModUpdateService.CheckAsync(Instance,FolderName,FileExtension,Label,progress,CancellationToken.None);
            if (_disposed) return;
            if (context != GetContentContext())
            {
                UpdateSummary = "";
                return;
            }
            var map=updates.GroupBy(update=>update.FileName,StringComparer.OrdinalIgnoreCase).ToDictionary(group=>group.Key,group=>group.First(),StringComparer.OrdinalIgnoreCase);
            var available=0;
            var matched=0;
            foreach(var row in Items)
            {
                if (!checkedRows.TryGetValue(row.FullPath, out var checkedRow)
                    || !_cachedRows.TryGetValue(row.FullPath, out var currentRow)
                    || currentRow.Input.Stamp != checkedRow.Input.Stamp
                    || !map.TryGetValue(row.FileName, out var update))
                    continue;
                matched++;
                row.Update=update;
                if(!update.HasUpdate)
                {row.UpdateText=update.HasPublicationDates||update.LatestVersionId==update.InstalledVersionId?"未发现较新兼容版本":"缺少发布时间，暂时无法确认更新。";continue;}
                row.UpdateText=$"可更新 {row.Version} → {update.LatestVersion}";available++;
            }
            UpdateSummary=matched==0
                ?"未匹配到可查询的在线资源记录。"
                :available==0
                    ?"未发现已确认的兼容更新。"
                    :AvailableUpdateSummary(available);
            HasAvailableUpdates = available > 0;
            if (manual && !_disposed) _session.NotifyTask(UpdateSummary, false);
        }
        catch(OperationCanceledException){UpdateSummary="已取消检查更新。";}
        catch(Exception error){UpdateSummary="检查更新未完成："+ResourceError(error);if (manual && !_disposed) _session.NotifyTask(UpdateSummary, true); _session.Log("检查资源更新失败 ["+CommunitySource.Current.Name+"; UA="+CommunitySource.UserAgent+"]："+RuntimeSupport.SafeText(error.ToString()));}
        finally{IsCheckingUpdates=false;CommandManager.InvalidateRequerySuggested();}
    }
    private string AvailableUpdateSummary(int count) => $"{count} 个{Label}有更新：勾选后点「更新所选」直接替换。";

    private static string ResourceError(Exception error)=>error.GetBaseException() is System.Net.Http.HttpRequestException{StatusCode:System.Net.HttpStatusCode.Forbidden}
        ?"资源服务拒绝了请求，请稍后重试。":RuntimeSupport.Error(error);
    /// <summary>下载并替换所选文件的旧版本，完成后重新读取列表。</summary>
    private async Task UpdateAsync()
    {
        var updates=Items.Where(item=>item.IsSelected&&item.Update?.HasUpdate==true).Select(item=>item.Update!).ToArray();
        if(updates.Length==0)return;
        HasAvailableUpdates = false;
        _editing=true;Instance.IsEditingContent=true;CommandManager.InvalidateRequerySuggested();
        try
        {
            ModpackArchive.EnsureGameDirectoryWritePath(Instance);
            var progress=new Progress<string>(text=>UpdateSummary=text);
            var applied=await ModUpdateService.ApplyAsync(Instance,FolderName,updates,progress,CancellationToken.None);
            await LoadAsync();
            UpdateSummary=_session.NotifyResult($"已更新 {applied} 个{Label}。");
        }
        catch(Exception error){UpdateSummary=_session.NotifyResult(RuntimeSupport.Error(error), true);await LoadAsync();}
        finally{_editing=false;Instance.IsEditingContent=false;CommandManager.InvalidateRequerySuggested();}
    }
    public void Dispose(){_disposed=true;CancelOpenDetails();_iconLookup?.Cancel();_session.InstanceContentChanged-=ContentChanged;foreach(var item in Items)item.PropertyChanged-=RowChanged;}
}
/// <summary>实例内可管理的内容类型；目录、扩展名与操作范围都由它决定。</summary>
public enum InstanceContentKind{Mod,ResourcePack,Shader}

public sealed class PreviewModRow(string name,string file,string description,string tags,string origin):ObservableObject
{
    private bool _selected,_enabled=true;
    public string Name {get;}=name;
    public string FileName {get;}=file;
    public bool ShowFileName=>Name!=FileName;
    public string FullPath {get;init;}="";
    public string Description {get;}=description;
    public string Tags {get;}=tags;
    public string Origin {get;}=origin;
    public bool CanOpenDetails {get;init;}=true;
    /// <summary>是否参与在线来源匹配；资源包与光影包也能查更新，只是不提供详情入口。</summary>
    public bool CanCheckUpdate {get;init;}=true;
    public string ProjectId {get;set;}="";
    public string Version {get;init;}="版本未提供";
    public string Loader {get;init;}="元数据未提供";
    private System.Windows.Media.ImageSource? _icon;
    /// <summary>界面图标；压缩包里没有预览图时，会退回到它在 Modrinth 上的项目图标。</summary>
    public System.Windows.Media.ImageSource? Icon {get=>_icon;set=>Set(ref _icon,value);}
    public string ReadError {get;init;}="";
    public bool IsSelected {get=>_selected;set=>Set(ref _selected,value);}
    public bool Enabled {get=>_enabled;set {if(Set(ref _enabled,value))Changed(nameof(StateText));}}
    public string StateText=>ReadError.Length>0?ReadError:Enabled?"已启用":"已禁用";
    private string _updateText="";
    private ModUpdateService.ModUpdate? _update;
    /// <summary>检查更新后的一句话结论，空串表示还没检查或未匹配到。</summary>
    public string UpdateText {get=>_updateText;set=>Set(ref _updateText,value);}
    /// <summary>检查到的更新信息，勾选本行后可直接下载替换。</summary>
    public ModUpdateService.ModUpdate? Update {get=>_update;set=>Set(ref _update,value);}
}
