using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using FocusMinecraftLauncher.Common;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Infrastructure.Runtime;
using FocusMinecraftLauncher.Preview;
namespace FocusMinecraftLauncher.Features.Home.ViewModels.Instances;

/// <summary>实际 mrpack 导出与三态文件选择；目标位置在开始导出后由系统对话框确定。</summary>
public sealed class InstanceExportViewModel : ObservableObject, IDisposable
{
    private const string MrpackFormat="Modrinth (.mrpack)";
    private const string PclZipFormat="PCL 兼容 (.zip)";
    private bool IsPclZip=>_format==PclZipFormat;
    private readonly PreviewSession _session;
    private PreviewTask? _exportTask;
    private string _name,_version="1.0.0",_author="",_description="",_destinationPath="",_includes="",_excludes="",_notice="",_nameError="",_versionError="",_includesError="",_excludesError="",_state="",_format=MrpackFormat;
    private bool _onlyModrinth,_busy,_advanced,_bundle,_completed,_loading;
    private string[] _allFiles=[];
    private bool _reloadRequested, _disposed;
    private string _listedDirectory = "";
    public PreviewInstance Instance { get; }
    public ObservableCollection<ExportSelectionNode> Content { get; }=[];
    public ObservableCollection<string> SourceConflicts { get; }=[];
    public string[] Formats { get; }=[MrpackFormat,PclZipFormat];
    public string SelectedFormat { get=>_format;set {Set(ref _format,value);Changed(nameof(FormatHint));} }
    public string FormatHint=>IsPclZip?"导出为 zip 压缩包，PCL2 可直接识别并导入。":"导出为 .mrpack，Modrinth 与 PCL2 均可识别。";
    public string Name { get=>_name;set {Set(ref _name,value);NameError="";} }
    public string Version { get=>_version;set {Set(ref _version,value);VersionError="";} }
    public string Author { get=>_author;set=>Set(ref _author,value); }
    public string Description { get=>_description;set=>Set(ref _description,value); }
    public string DestinationPath { get=>_destinationPath;private set=>Set(ref _destinationPath,value); }
    public string Includes { get=>_includes;set {Set(ref _includes,value);IncludesError="";RulesChanged();} }
    public string Excludes { get=>_excludes;set {Set(ref _excludes,value);ExcludesError="";RulesChanged();} }
    public bool OnlyModrinth { get=>_onlyModrinth;set {Set(ref _onlyModrinth,value);UpdateConflicts();} }
    public bool BundleResources { get=>_bundle;set=>Set(ref _bundle,value); }
    public bool AdvancedExpanded { get=>_advanced;set=>Set(ref _advanced,value); }
    public bool IsBusy { get=>_busy;private set=>Set(ref _busy,value); }
    public bool HasConflicts=>SourceConflicts.Count>0;
    public bool HasResult=>_completed;
    public double ProgressPercent=>_exportTask?.Percent??0;
    public bool IsProgressIndeterminate=>_exportTask?.IsIndeterminate??true;
    public string ProgressText=>_exportTask?.DownloadLabel??"";
    public string Notice { get=>_notice;private set=>Set(ref _notice,value); }
    public string Stage { get=>_state;private set=>Set(ref _state,value); }
    public string NameError { get=>_nameError;private set=>Set(ref _nameError,value); }
    public string VersionError { get=>_versionError;private set=>Set(ref _versionError,value); }
    public string IncludesError { get=>_includesError;private set=>Set(ref _includesError,value); }
    public string ExcludesError { get=>_excludesError;private set=>Set(ref _excludesError,value); }
    public string RulesError=>IncludesError+ExcludesError;
    public string SelectionText=>$"已选择 {ResolveSelection().Length} 个文件";
    public string PrivacyWarning=>ResolveSelection().Any(p=>p.StartsWith("saves/",StringComparison.OrdinalIgnoreCase)||p.Equals("servers.dat",StringComparison.OrdinalIgnoreCase))?"包含存档或服务器记录，请确认分享范围。":"";
    public UiCommand SelectAll { get; }
    public UiCommand SelectNone { get; }
    public UiCommand StartPreview { get; }
    public UiCommand Cancel { get; }
    public UiCommand OpenResult { get; }
    public UiCommand LoadConfiguration { get; }
    public UiCommand SaveConfiguration { get; }
    public UiCommand Guide { get; }
    public InstanceExportViewModel(PreviewSession session,PreviewInstance instance)
    {
        _session=session;Instance=instance;_name=instance.Name;
        SelectAll=new(_=>{foreach(var node in Content)node.IsChecked=true;},_=>!IsBusy&&!_loading);
        SelectNone=new(_=>{foreach(var node in Content)node.IsChecked=false;},_=>!IsBusy&&!_loading);
        StartPreview=new(async _=>await ExportAsync(),_=>!IsBusy&&!_loading&&!session.IsBusy);
        Cancel=new(_=> { if(_exportTask!=null)_session.CancelTask.Execute(_exportTask); },_=>IsBusy);
        OpenResult=new(_=>RuntimeSupport.OpenFolder(Path.GetDirectoryName(DestinationPath)!),_=>HasResult);
        LoadConfiguration=new(async _=>await ConfigurationAsync(false),_=>!IsBusy&&!_loading);
        SaveConfiguration=new(async _=>await ConfigurationAsync(true),_=>!IsBusy&&!_loading);
        Guide=new(_=>System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://support.modrinth.com/en/articles/8802351-modrinth-modpack-format-mrpack"){UseShellExecute=true}));
    }
    public Task RefreshFilesAsync()
    {
        if (IsBusy || _disposed) return Task.CompletedTask;
        if (_loading) { _reloadRequested = true; return Task.CompletedTask; }
        return ReadFilesAsync();
    }
    private async Task ReadFilesAsync()
    {
        var gameDirectory = Instance.GameDirectory;
        var isolated = Instance.UsesGameIsolation;
        var previous = Content.Where(_ => _listedDirectory.Equals(gameDirectory, StringComparison.OrdinalIgnoreCase)).SelectMany(node=>node.Walk()).Where(node=>node.Children.Count==0&&node.CanToggle)
            .ToDictionary(node=>node.Key,node=>node.IsChecked,StringComparer.OrdinalIgnoreCase);
        var expanded = Content.SelectMany(node=>node.Walk()).ToDictionary(node=>node.Key,node=>node.IsExpanded,StringComparer.OrdinalIgnoreCase);
        _loading=true;CommandManager.InvalidateRequerySuggested();
        try
        {
            Stage = "扫描游戏文件";
            var initialOptions = Instance.Options;
            var (options, files, content) = await Task.Run(() =>
            {
                var options = InstanceStore.Read(Instance);
                var files = ModpackArchive.Files(gameDirectory, !isolated)
                    .Select(file => Path.GetRelativePath(gameDirectory, file).Replace('\\', '/'))
                    .Where(path => !ModpackArchive.Private(path) && path != InstanceStore.FileName &&
                        path != Instance.Id + ".json" && path != Instance.Id + ".jar" &&
                        !path.StartsWith("natives/") && !path.StartsWith(".fmcore"))
                    .Order(StringComparer.OrdinalIgnoreCase).ToArray();
                return (options, files, BuildContent(files, previous, expanded));
            });
            if (_disposed) return;
            if (!gameDirectory.Equals(Instance.GameDirectory, StringComparison.OrdinalIgnoreCase))
            {
                _reloadRequested = true;
                return;
            }

            if (ReferenceEquals(Instance.Options, initialOptions)) Instance.Options = options;
            _allFiles = files;
            _listedDirectory = gameDirectory;
            foreach (var old in Content.SelectMany(node => node.Walk())) old.PropertyChanged -= NodeChanged;
            Content.Clear();
            foreach (var group in content)
            {
                foreach (var node in group.Walk()) node.PropertyChanged += NodeChanged;
                Content.Add(group);
            }
            Stage = "";
            UpdateConflicts();
            Refresh();
        }
        catch(Exception error){Stage=RuntimeSupport.Error(error);}
        finally{_loading=false;CommandManager.InvalidateRequerySuggested();if(_reloadRequested&&!_disposed){_reloadRequested=false;_ = ReadFilesAsync();}}
    }

    private static List<ExportSelectionNode> BuildContent(string[] files,
        IReadOnlyDictionary<string, bool?> previous, IReadOnlyDictionary<string, bool> expanded)
    {
        var content = new List<ExportSelectionNode>
        {
            new("manifest", "游戏版本与加载器信息", true, "仅声明版本，不复制游戏本体。", false)
        };
        var assigned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = new Dictionary<(ExportSelectionNode Parent, string Key), ExportSelectionNode>();
        ExportSelectionNode Group(string key, string title) => new(key, title) { IsExpanded = expanded.GetValueOrDefault(key, false) };

        static bool ShaderConfig(string path) => path is "optionsshaders.txt" or "optionsof.txt" or "config/iris.properties" or "config/oculus.properties"
            || path.StartsWith("config/iris/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("config/oculus/", StringComparison.OrdinalIgnoreCase);

        void AddFiles(ExportSelectionNode parent, IEnumerable<string> paths, string prefix, bool selected)
        {
            foreach (var path in paths)
            {
                assigned.Add(path);
                var local = path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? path[prefix.Length..] : path;
                var parts = local.Split('/');
                var folder = parent;
                var relative = prefix.TrimEnd('/');
                for (var index = 0; index < parts.Length - 1; index++)
                {
                    relative += (relative.Length > 0 ? "/" : "") + parts[index];
                    var key = "folder:" + relative;
                    if (!folders.TryGetValue((folder, key), out var child))
                    {
                        child = Group(key, parts[index]);
                        folder.AppendChild(child);
                        folders.Add((folder, key), child);
                    }
                    folder = child;
                }
                folder.AppendChild(new(path, parts[^1], previous.TryGetValue(path, out var wasSelected) ? wasSelected == true : selected, path,
                    sensitive: path.StartsWith("saves/", StringComparison.OrdinalIgnoreCase) || path.Equals("servers.dat", StringComparison.OrdinalIgnoreCase)));
            }
        }

        void AddGroup(ExportSelectionNode group)
        {
            if (group.Children.Count == 0) return;
            group.InitializeSelection();
            content.Add(group);
        }

        var game = Group("section:game", "游戏设置");
        AddFiles(game, files.Where(path => path.Equals("options.txt", StringComparison.OrdinalIgnoreCase)), "", true);
        AddGroup(game);

        var mods = Group("section:mods", "Mod");
        AddFiles(mods, files.Where(path => path.StartsWith("mods/", StringComparison.OrdinalIgnoreCase)), "mods/", true);
        var modConfig = Group("section:mod-config", "Mod 配置");
        AddFiles(modConfig, files.Where(path => path.StartsWith("config/", StringComparison.OrdinalIgnoreCase) && !ShaderConfig(path)), "config/", true);
        if (modConfig.Children.Count > 0) mods.AppendChild(modConfig);
        AddGroup(mods);

        var resources = Group("section:resourcepacks", "资源包");
        AddFiles(resources, files.Where(path => path.StartsWith("resourcepacks/", StringComparison.OrdinalIgnoreCase)), "resourcepacks/", true);
        AddGroup(resources);

        var shaders = Group("section:shaderpacks", "光影包");
        AddFiles(shaders, files.Where(path => path.StartsWith("shaderpacks/", StringComparison.OrdinalIgnoreCase)), "shaderpacks/", false);
        var shaderConfig = Group("section:shader-config", "光影配置");
        AddFiles(shaderConfig, files.Where(ShaderConfig), "", false);
        if (shaderConfig.Children.Count > 0) shaders.AppendChild(shaderConfig);
        AddGroup(shaders);

        var saves = Group("section:saves", "单人存档");
        AddFiles(saves, files.Where(path => path.StartsWith("saves/", StringComparison.OrdinalIgnoreCase)), "saves/", false);
        AddGroup(saves);

        var other = Group("section:other", "其他游戏文件");
        AddFiles(other, files.Where(path => !assigned.Contains(path)), "", false);
        AddGroup(other);
        return content;
    }

    private IEnumerable<string> SelectedFiles()=>Content.SelectMany(n=>n.Walk()).Where(n=>n.Children.Count==0&&n.CanToggle&&n.IsChecked==true).Select(n=>n.Key);
    private static bool InvalidRule(string text)=>text.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries).Any(line=>Path.IsPathRooted(line.Trim())||line.Replace('\\','/').Split('/').Contains("..")||line.Contains(':'));
    private static bool Match(string path,string pattern)
    {
        pattern=pattern.Trim().Replace('\\','/');
        if(path==pattern||path.StartsWith(pattern.TrimEnd('/')+"/",StringComparison.OrdinalIgnoreCase))return true;
        return Regex.IsMatch(path,"^"+Regex.Escape(pattern).Replace("\\*\\*",".*").Replace("\\*","[^/]*").Replace("\\?","[^/]")+"$",RegexOptions.IgnoreCase);
    }
    private string[] ResolveSelection()
    {
        var includes=Includes.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries);var excludes=Excludes.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries);
        return SelectedFiles().Concat(_allFiles.Where(p=>includes.Any(rule=>Match(p,rule)))).Distinct(StringComparer.OrdinalIgnoreCase).Where(p=>!excludes.Any(rule=>Match(p,rule))).ToArray();
    }
    private void UpdateConflicts()
    {
        SourceConflicts.Clear();
        if(OnlyModrinth)
            foreach(var path in ResolveSelection().Where(p=>p.Split('/')[0] is "mods" or "resourcepacks" or "shaderpacks"))
                if(!Instance.Options.ResourcesFor(Instance).TryGetValue(path,out var origin)||!Uri.TryCreate(origin.Url,UriKind.Absolute,out var uri)||uri.Host!="cdn.modrinth.com")SourceConflicts.Add(path);
        Changed(nameof(HasConflicts));
    }
    private void NodeChanged(object? sender,PropertyChangedEventArgs e){if(e.PropertyName==nameof(ExportSelectionNode.IsChecked)){Changed(nameof(SelectionText));Changed(nameof(PrivacyWarning));UpdateConflicts();}}
    private void RulesChanged(){Changed(nameof(SelectionText));Changed(nameof(PrivacyWarning));UpdateConflicts();}
    private async Task ExportAsync()
    {
        NameError=string.IsNullOrWhiteSpace(Name)?"请输入整合包名称。":"";VersionError=string.IsNullOrWhiteSpace(Version)?"请输入整合包版本。":"";
        IncludesError=InvalidRule(Includes)?"包含规则必须为游戏内相对路径。":"";ExcludesError=InvalidRule(Excludes)?"排除规则必须为游戏内相对路径。":"";
        UpdateConflicts();if(NameError.Length+VersionError.Length+RulesError.Length>0||HasConflicts){AdvancedExpanded=HasConflicts||RulesError.Length>0;return;}
        var files=ResolveSelection();
        if (PrivacyWarning is { Length: > 0 } warning &&
            !Presentation.Dialogs.MessageDialog.Confirm("导出整合包", warning, "继续导出", "取消")) return;
        var dialog=new SaveFileDialog{Title="导出整合包",Filter=IsPclZip?"压缩文件|*.zip":"Modrinth 整合包|*.mrpack",DefaultExt=IsPclZip?".zip":".mrpack",AddExtension=true,OverwritePrompt=true,FileName=string.Join("_",(Name+"-"+Version).Split(Path.GetInvalidFileNameChars()))};
        if(dialog.ShowDialog(Application.Current.MainWindow)!=true)return;
        if (_exportTask != null) _exportTask.PropertyChanged -= TaskStateChanged;
        DestinationPath=dialog.FileName;_exportTask=null;_completed=false;IsBusy=true;Notice="";Changed(nameof(HasResult));CommandManager.InvalidateRequerySuggested();
        try
        {
            var name=Name;var version=Version;var destination=DestinationPath;var bundle=BundleResources;var onlyModrinth=OnlyModrinth;
            var summary=Description+(Author.Length>0?"\n作者："+Author:"");
            _exportTask=_session.Enqueue(PreviewTaskKind.Export,name,version,Instance.Root,Instance.Id,async (task,token)=>
            {
                void ApplyProgress(PackExportProgress value)
                {
                    if(!task.IsActive)return;
                    Stage = value.Stage;
                    task.UpdateProgress(value.Stage, value.ProcessedBytes, value.TotalBytes, 0, value.CompletedFiles, value.TotalFiles);
                    Changed(nameof(ProgressPercent)); Changed(nameof(IsProgressIndeterminate)); Changed(nameof(ProgressText));
                }
                var progress=new Progress<PackExportProgress>(ApplyProgress);PackExportProgress? last=null;
                await Task.Run(()=>ModpackArchive.ExportAsync(Instance,destination,name,version,summary,files,bundle,onlyModrinth,value=>{last=value;((IProgress<PackExportProgress>)progress).Report(value);},token),token);
                if(last!=null)ApplyProgress(last);
            });
            _exportTask.PropertyChanged += TaskStateChanged;
            await _session.WaitForTaskAsync(_exportTask);
            _completed=_exportTask.State=="已完成";
            Stage=_completed?"导出完成":_exportTask.Error.Length>0?_exportTask.Error:_exportTask.State;
            if(_completed)Notice=Path.GetFileName(DestinationPath);
        }
        catch(Exception error){Stage=_session.NotifyResult(RuntimeSupport.Error(error), true);_session.Log("导出整合包："+Stage);}
        finally{IsBusy=false;Changed(nameof(HasResult));CommandManager.InvalidateRequerySuggested();}
    }
    private sealed record ExportConfiguration(string Name,string Version,string Author,string Description,string Includes,string Excludes,bool OnlyModrinth,bool BundleResources,string[] Selected);
    private async Task ConfigurationAsync(bool save)
    {
        try
        {
            if(save)
            {
                var dialog=new SaveFileDialog{Title="保存导出配置",Filter="JSON 配置|*.json",DefaultExt=".json",AddExtension=true};if(dialog.ShowDialog()!=true)return;
                await File.WriteAllTextAsync(dialog.FileName,JsonSerializer.Serialize(new ExportConfiguration(Name,Version,Author,Description,Includes,Excludes,OnlyModrinth,BundleResources,SelectedFiles().ToArray()),new JsonSerializerOptions{WriteIndented=true}));Notice=_session.NotifyResult("导出配置已保存。");
            }
            else
            {
                var dialog=new OpenFileDialog{Title="读取导出配置",Filter="JSON 配置|*.json"};if(dialog.ShowDialog()!=true)return;
                var config=JsonSerializer.Deserialize<ExportConfiguration>(await File.ReadAllTextAsync(dialog.FileName))??throw new InvalidDataException("导出配置为空。");
                NameError=string.IsNullOrWhiteSpace(config.Name)||config.Name.Length>128?"配置中的名称须为 1–128 个字符。":"";
                VersionError=string.IsNullOrWhiteSpace(config.Version)||config.Version.Length>64?"配置中的版本须为 1–64 个字符。":"";
                IncludesError=InvalidRule(config.Includes??"")?"配置中的包含规则不是有效的相对路径。":"";
                ExcludesError=InvalidRule(config.Excludes??"")?"配置中的排除规则不是有效的相对路径。":"";
                if(NameError.Length+VersionError.Length+RulesError.Length>0){AdvancedExpanded=RulesError.Length>0;Notice=_session.NotifyResult("导出配置有误，未应用。", true);return;}
                Name=config.Name;Version=config.Version;Author=config.Author??"";Description=config.Description??"";Includes=config.Includes??"";Excludes=config.Excludes??"";OnlyModrinth=config.OnlyModrinth;BundleResources=config.BundleResources;
                var selected=(config.Selected??[]).ToHashSet(StringComparer.OrdinalIgnoreCase);foreach(var node in Content.SelectMany(n=>n.Walk()).Where(n=>n.Children.Count==0&&n.CanToggle))node.IsChecked=selected.Contains(node.Key);
                Notice=_session.NotifyResult("导出配置已读取。");UpdateConflicts();
            }
        }
        catch(Exception error){Notice=_session.NotifyResult(RuntimeSupport.Error(error), true);}
    }
    private void TaskStateChanged(object? sender,PropertyChangedEventArgs e)
    {
        if (_exportTask == null || e.PropertyName is not (null or "" or nameof(PreviewTask.State))) return;
        IsBusy=_exportTask.IsActive;
        Changed(nameof(ProgressPercent));Changed(nameof(IsProgressIndeterminate));Changed(nameof(ProgressText));
        if(!IsBusy)
        {
            _completed=_exportTask.State=="已完成";
            Stage=_completed?"导出完成":_exportTask.Error.Length>0?_exportTask.Error:_exportTask.State;
            if(_completed)Notice=Path.GetFileName(DestinationPath);
        }
        Changed(nameof(HasResult));
    }
    public void Dispose(){_disposed=true;if (_exportTask != null) _exportTask.PropertyChanged -= TaskStateChanged;if(_exportTask?.IsActive==true)_session.CancelTask.Execute(_exportTask);foreach(var node in Content.SelectMany(n=>n.Walk()))node.PropertyChanged-=NodeChanged;}
}
