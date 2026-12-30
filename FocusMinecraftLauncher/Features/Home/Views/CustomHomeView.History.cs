using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Shapes;
using Path = System.IO.Path;
using FocusMinecraftLauncher.Features.Home.Models;

namespace FocusMinecraftLauncher.Features.Home.Views;

public partial class CustomHomeView
{
    private sealed record LayoutState(HomeTile[] Tiles, int Density, ResponsiveState? Responsive = null)
    {
        [System.Text.Json.Serialization.JsonIgnore] public DateTime Recorded { get; } = DateTime.Now;
        [System.Text.Json.Serialization.JsonIgnore] public string ActionName { get; init; } = "开始编辑";
    }
    private readonly List<LayoutState> _history = [];
    private int _cursor;
    private readonly DispatcherTimer _draftTimer = new() { Interval = TimeSpan.FromMilliseconds(550) };
    private readonly SemaphoreSlim _disk = new(1);
    private int _revision;
    private static readonly string HistoryFolder = Path.Combine(AppContext.BaseDirectory,"FMLauncher","Home","History");
    private static readonly string DraftPath = Path.Combine(HistoryFolder,"draft.json");
    private const int MaxSnapshotBytes = 8 * 1024 * 1024;

    private async void BeginHistory()
    {
        _history.Clear();
        _cursor = 0;
        _history.Add(CaptureLayoutState());
        RefreshHistory();
        RestoreButton.Visibility = Visibility.Collapsed;
        int version = ++_revision;
        await _disk.WaitAsync();
        try
        {
            if (await Task.Run(() => File.Exists(DraftPath)) && version == _revision && IsEditing)
            {
                RestoreButton.Visibility = Visibility.Visible;
                EditHint.Text = "发现未完成的草稿，继续编辑将替换它";
            }
        }
        finally { _disk.Release(); }
    }

    private static bool SameLayout(LayoutState a, LayoutState b) =>
        a.Density == b.Density && Equals(a.Responsive,b.Responsive) && a.Tiles.SequenceEqual(b.Tiles);

    private static string DescribeChange(LayoutState before, LayoutState after)
    {
        if ((before.Responsive?.Slot ?? Standard) != (after.Responsive?.Slot ?? Standard))
            return "切换到" + (after.Responsive?.Slot ?? Standard) + "布局";
        if (before.Density != after.Density) return "调整网格密度";
        if (before.Tiles.Length != after.Tiles.Length)
            return before.Tiles.Length < after.Tiles.Length ? "添加组件" : "移除组件";
        if (!before.Tiles.Select(t=>t.Id).SequenceEqual(after.Tiles.Select(t=>t.Id))) return "更换布局";
        var changed = before.Tiles.Zip(after.Tiles).Where(p=>p.First != p.Second).ToArray();
        if (changed.Length == 0) return "调整响应式布局";
        if (changed.Any(p=>p.First.W != p.Second.W || p.First.H != p.Second.H)) return "调整尺寸";
        if (changed.Any(p=>p.First.X != p.Second.X || p.First.Y != p.Second.Y)) return "移动组件";
        return changed.Length == 1 ? "编辑" + changed[0].Second.Title : "编辑组件";
    }

    private void Checkpoint(string? action = null)
    {
        if (!IsEditing || _history.Count == 0) return;
        var snapshot = CaptureLayoutState();
        var previous = _history[_cursor];
        RefreshSelection();
        if (SameLayout(snapshot,previous)) return;
        _history.RemoveRange(_cursor+1,_history.Count-_cursor-1);
        _history.Add(snapshot with { ActionName = action ?? DescribeChange(previous,snapshot) });
        // 组件和选项快照不可变，历史只引用未变的项。
        if (_history.Count > 61) _history.RemoveAt(0);
        _cursor = _history.Count-1;
        RefreshHistory();
        QueueDraft();
    }

    private void RefreshHistory()
    {
        UndoButton.IsEnabled = _cursor > 0 || _draft != null || _inlineText != null;
        RedoButton.IsEnabled = _cursor+1 < _history.Count;
    }

    private void Undo(object sender, RoutedEventArgs e) => StepHistory(-1);
    private void Redo(object sender, RoutedEventArgs e) => StepHistory(1);
    private void StepHistory(int step)
    {
        if (_saving || _drag != null || !FinishEditor()) return;
        int index = _cursor+step;
        if (index < 0 || index >= _history.Count) return;
        var item = _history[_cursor=index];
        RestoreResponsive(item.Responsive);
        SetDensity(item.Density);
        Render(item.Tiles);
        RefreshHistory();
        QueueDraft();
        EditHint.Text = step switch { 1 => "已重做", -1 => "已撤销", _ => $"已返回第 {index+1} 步" };
        Board.Focus();
    }

    private void QueueDraft()
    {
        if (!IsEditing || _saving || _history.Count == 0) return;
        _draftTimer.Stop();
        _draftTimer.Start();
        RefreshHistory();
    }

    private bool SameAsSaved(LayoutState snapshot) => snapshot.Density == Home.Session.HomeGridDensity &&
        Equals(snapshot.Responsive,SavedResponsive) && snapshot.Tiles.SequenceEqual(Home.Session.HomeTiles);

    private void SaveDraft(object? sender, EventArgs e)
    {
        _draftTimer.Stop();
        if (!IsEditing || _saving) return;
        var list = Tiles.ToList();
        if (_inlineText is { Tag: ContentControl { Tag: HomeTile editing } } input)
        {
            int i = list.FindIndex(t=>t.Id == editing.Id);
            if (i >= 0 && editing.Value != input.Text) list[i] = editing.With("value",input.Text);
        }
        else if (PreviewDraft() is { } draft)
        {
            int i = list.FindIndex(t => t.Id == draft.Id);
            if (!list.Any(t => t.Id != draft.Id && t.Intersects(draft)))
            {
                if (i < 0) list.Add(draft);
                else list[i] = draft;
            }
        }
        var snapshot = CaptureLayoutState(list.ToArray());
        if (RestoreButton.Visibility == Visibility.Visible && SameAsSaved(snapshot)) return;
        RestoreButton.Visibility = Visibility.Collapsed;
        StoreSnapshot(SameAsSaved(snapshot) ? null : snapshot, false);
    }

    private void EndHistory(LayoutState? previous)
    {
        _draftTimer.Stop();
        if (previous != null && _history.Count != 0 &&
            !SameLayout(CaptureLayoutState(),previous))
            StoreSnapshot(previous,true);
        if (previous != null || RestoreButton.Visibility != Visibility.Visible) StoreSnapshot(null,false);
        _history.Clear();
    }

    // 历史和草稿使用私有目录，保留本机资源引用，永远不直接写入当前生效的配置。
    private async void StoreSnapshot(LayoutState? state, bool archive)
    {
        int revision = ++_revision;
        await _disk.WaitAsync();
        try
        {
            await Task.Run(() =>
            {
                if (state == null) { File.Delete(DraftPath); return; }
                Directory.CreateDirectory(HistoryFolder);
                string path = archive ? Path.Combine(HistoryFolder,$"layout-{DateTime.UtcNow.Ticks}.json") : DraftPath;
                var data = JsonSerializer.SerializeToUtf8Bytes(state,JsonSerializerOptions.Web);
                if (data.Length > MaxSnapshotBytes) throw new InvalidDataException();
                string scratch = path+"."+Guid.NewGuid().ToString("N")+".tmp";
                try
                {
                    File.WriteAllBytes(scratch,data);
                    File.Move(scratch,path,true);
                }
                finally { File.Delete(scratch); }
                if (archive)
                    foreach (string old in HistoryFiles().Skip(8)) File.Delete(old);
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("主页历史写入失败：{0}",ex.Message);
            if (IsEditing && revision == _revision) EditHint.Text = "草稿未能自动保存，请检查启动器目录空间和写入权限";
        }
        finally { _disk.Release(); }
    }

    private static IEnumerable<string> HistoryFiles() => !Directory.Exists(HistoryFolder) ? [] :
        Directory.EnumerateFiles(HistoryFolder,"layout-*.json")
            .Where(p => long.TryParse(Path.GetFileNameWithoutExtension(p).AsSpan(7),out _)).OrderDescending();

    private void ShowHistory(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement button || !FinishEditor()) return;
        var menu = NewMenu();
        Option(menu,"查看历史布局…",() => ShowArchives(button));
        menu.Items.Add(new MenuItem { Header = "本次编辑", Style = (Style)FindResource("MenuHeading") });
        for (int i = _history.Count-1; i >= 0; i--)
        {
            int index = i;
            var entry = _history[index];
            bool current = index == _cursor;
            var row = new DockPanel();
            var track = new Grid { Width=16, Height=36, Margin=new Thickness(0,0,8,0) };
            var line = new Border { Width=1, Margin = new Thickness(0,i == _history.Count-1 ? 18 : 0,0,i == 0 ? 18 : 0) };
            line.SetResourceReference(Border.BackgroundProperty,"BorderBrush");
            var dot = new Ellipse { Width=current ? 10 : 7, Height=current ? 10 : 7 };
            dot.SetResourceReference(Shape.FillProperty,current ? "FocusRing" : "MutedText");
            track.Children.Add(line);
            track.Children.Add(dot);
            row.Children.Add(track);
            var stamp = new TextBlock { Text=entry.Recorded.ToString("HH:mm:ss"), VerticalAlignment=VerticalAlignment.Center,
                FontSize=12, Margin=new Thickness(14,0,0,0) };
            stamp.SetResourceReference(ForegroundProperty,"MutedText");
            DockPanel.SetDock(stamp,Dock.Right);
            row.Children.Add(stamp);
            string label = $"{index+1}  {entry.ActionName}";
            row.Children.Add(new TextBlock { Text=label, VerticalAlignment=VerticalAlignment.Center,
                FontWeight=current ? FontWeights.SemiBold : FontWeights.Normal, MaxWidth=200,
                TextTrimming=TextTrimming.CharacterEllipsis });
            var item = new MenuItem { Header=row, IsChecked=current, Padding=new Thickness(4,0,12,0) };
            System.Windows.Automation.AutomationProperties.SetName(item,label + (current ? "，当前" : ""));
            if (current) item.Loaded += (_,_) => item.BringIntoView();
            item.Click += (_,_) => { if (index != _cursor) StepHistory(index-_cursor); };
            menu.Items.Add(item);
        }
        ShowMenu(button,menu);
    }

    private async void ShowArchives(FrameworkElement button)
    {
        var menu = NewMenu();
        try
        {
            var files = await Task.Run(() => HistoryFiles().Take(8).ToArray());
            if (!IsEditing || _saving || !IsLoaded) return;
            if (files.Length == 0) Option(menu,"暂无历史布局",() => {},false);
            foreach (string file in files)
            {
                var time = File.GetLastWriteTime(file);
                Option(menu,time.ToString("yyyy-MM-dd  HH:mm:ss"),() => ReadSnapshot(file));
            }
            ShowMenu(button,menu);
        }
        catch (Exception) { EditHint.Text = Home.Session.NotifyResult("无法读取历史布局", true); }
    }

    private void RestoreDraft(object sender, RoutedEventArgs e) => ReadSnapshot(DraftPath);
    private async void ReadSnapshot(string path)
    {
        if (_saving || !IsEditing || !FinishEditor()) return;
        _saving = true;
        LayoutArea.IsEnabled = false;
        try
        {
            var state = await Task.Run(() =>
            {
                using var stream = File.OpenRead(path);
                if (stream.Length > MaxSnapshotBytes) throw new InvalidDataException();
                var root = JsonNode.Parse(stream,documentOptions:new JsonDocumentOptions{MaxDepth=24});
                if (root?["tiles"] is not JsonArray entries || HomeTileLayout.Read(entries) is not { } tiles ||
                    tiles.Count != entries.Count) throw new InvalidDataException();
                return new LayoutState(tiles.ToArray(),root["density"]?.GetValue<int>() ?? 1,
                    ResponsiveState.Read(root?["responsive"]));
            });
            if (!IsEditing || !IsLoaded) return;
            RestoreResponsive(state.Responsive);
            ApplyLayout(state.Tiles,state.Density);
            RestoreButton.Visibility = Visibility.Collapsed;
            EditHint.Text = Home.Session.NotifyResult(path == DraftPath ? "已载入草稿，可撤销。点击“完成”保存" : "已载入历史布局，可撤销。点击“完成”保存");
        }
        catch (Exception) { EditHint.Text = Home.Session.NotifyResult("无法恢复布局，当前内容已保留", true); }
        finally { _saving = false; LayoutArea.IsEnabled = true; }
        QueueDraft();
    }
}
