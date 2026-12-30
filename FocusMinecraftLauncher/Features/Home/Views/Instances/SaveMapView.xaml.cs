using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using FocusMinecraftLauncher.Features.Home.ViewModels.Instances;
using FocusMinecraftLauncher.Infrastructure.Runtime;
using FocusMinecraftLauncher.Infrastructure.Runtime.WorldMaps;

namespace FocusMinecraftLauncher.Features.Home.Views.Instances;

public partial class SaveMapView : UserControl
{
    private readonly ObservableCollection<WorldMapMarker> _markers = [];
    private readonly Dictionary<WorldMapTileKey, WorldMapTile> _tiles = [];
    private readonly Dictionary<WorldMapTileKey, CancellationTokenSource> _inFlight = [];
    private readonly int _renderLimit = Math.Clamp(Environment.ProcessorCount - 1, 1, 8);
    private readonly DispatcherTimer _viewTimer;
    private HashSet<WorldMapTileKey> _visible = [];
    private CancellationTokenSource? _opening;
    private int _activeWorkers;
    private (string Path, string LauncherDirectory, Guid? ProfileId)? _saveRequest;
    private WorldMapDocument? _document;
    private WorldMapPoint? _pendingMarker;
    private string _markerNotice = "";

    internal event Action? BackRequested;

    public SaveMapView()
    {
        InitializeComponent();
        MarkerList.ItemsSource = _markers;
        _viewTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(40)
        };
        _viewTimer.Tick += (_, _) =>
        {
            _viewTimer.Stop();
            LoadVisible();
        };
        Map.ViewChanged += ScheduleTiles;
        Map.PointChanged += point => Coordinates.Text = point.ToString();
        Map.MarkerRequested += BeginMarker;
        UpdateControls();
    }

    internal async Task OpenWorldAsync(PreviewSaveRow save, string launcherDirectory, Guid? profileId)
    {
        CloseWorld();
        WorldName.Text = save.Name;
        _saveRequest = (save.Path, launcherDirectory, profileId);
        await LoadWorldDataAsync(rerender: false);
    }

    private async Task LoadWorldDataAsync(bool rerender)
    {
        if (_saveRequest is not { } save || _opening is not null) return;
        var scope = new CancellationTokenSource();
        _opening = scope;
        var token = scope.Token;
        _markerNotice = "";
        UpdateControls();
        UpdateNotice();
        try
        {
            var document = await Task.Run(
                () => WorldMapDocument.Open(save.Path, save.LauncherDirectory, save.ProfileId, reusePreviousCache: !rerender, token), token);
            if (token.IsCancellationRequested) return;

            _document = document;
            _markerNotice = document.MarkerNotice;
            if (rerender)
            {
                CancelRenders();
                _tiles.Clear();
                Map.ClearTerrain(document.PlayerPoint);
            }
            else
            {
                foreach (var marker in document.Markers) _markers.Add(marker);
                Map.SetWorld(document.Start, document.PlayerPoint, _markers.ToArray());
            }
            _viewTimer.Stop();
            LoadVisible();
            Map.Focus();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (!token.IsCancellationRequested)
                _markerNotice = "无法读取存档地图。" + RuntimeSupport.Error(error);
        }
        finally
        {
            if (ReferenceEquals(_opening, scope))
            {
                _opening = null;
                UpdateControls();
                QueueVisible();
                UpdateNotice();
            }
            scope.Dispose();
        }
    }

    internal void CloseWorld()
    {
        _viewTimer.Stop();
        _opening?.Cancel();
        _opening = null;
        _document = null;
        _saveRequest = null;
        CancelRenders();
        _visible.Clear();
        _tiles.Clear();
        _markerNotice = "";
        _markers.Clear();
        EndMarker();
        Map.SetWorld(default, null, []);
        Coordinates.Text = "";
        UpdateControls();
        UpdateNotice();
    }

    private void CancelRenders()
    {
        // 取消的工作项退出后才放开该图块，避免旧结果覆盖重新渲染的缓存。
        foreach (var scope in _inFlight.Values.ToArray()) scope.Cancel();
    }

    private void ScheduleTiles()
    {
        if (_document is not null && !_viewTimer.IsEnabled) _viewTimer.Start();
    }

    private void LoadVisible()
    {
        if (_document is not { } document) return;
        _visible = Map.VisibleTiles().Where(document.Contains).ToHashSet();
        // 已开始读取的图块继续完成。屏外位图按视野大小保留，释放后仍能从缓存取回。
        var offscreenBudget = Math.Clamp(_visible.Count, 64, 256);
        var excess = _tiles.Count - _visible.Count(tile => _tiles.ContainsKey(tile)) - offscreenBudget;
        if (excess > 0)
        {
            var center = WorldMapTileKey.FromBlock(Map.Center.X, Map.Center.Z);
            var discard = _tiles.Keys.Where(tile => !_visible.Contains(tile))
                .OrderByDescending(tile => Distance(tile, center)).Take(excess).ToArray();
            foreach (var tile in discard) _tiles.Remove(tile);
            Map.RetainTiles(_tiles.Keys.ToHashSet());
        }
        QueueVisible();
        UpdateNotice();
    }

    private static int Distance(WorldMapTileKey tile, WorldMapTileKey center) =>
        Math.Abs(tile.X - center.X) + Math.Abs(tile.Z - center.Z);

    private void QueueVisible()
    {
        if (_document is not { } document || _opening is not null) return;
        var available = _renderLimit - _activeWorkers;
        if (available <= 0) return;

        var center = WorldMapTileKey.FromBlock(Map.Center.X, Map.Center.Z);
        var next = _visible.Where(tile => !_tiles.ContainsKey(tile) && !_inFlight.ContainsKey(tile))
            .OrderBy(tile => Distance(tile, center)).Take(available).ToArray();
        if (next.Length == 0) return;

        // 图块多时并行处理图块，图块少时给同一个图块分配多个工作项。
        var threadsPerTile = available / next.Length;
        var extraThreads = available % next.Length;
        var jobs = new List<(WorldMapTileKey Tile, int Workers, CancellationTokenSource Scope)>(next.Length);
        for (var index = 0; index < next.Length; index++)
        {
            var key = next[index];
            var workers = Math.Min(4, threadsPerTile + (index < extraThreads ? 1 : 0));
            var scope = new CancellationTokenSource();
            _inFlight.Add(key, scope);
            _activeWorkers += workers;
            jobs.Add((key, workers, scope));
        }
        foreach (var (tile, workers, scope) in jobs) _ = ReadTileAsync(document, tile, workers, scope);
    }

    private async Task ReadTileAsync(WorldMapDocument document, WorldMapTileKey key, int workers, CancellationTokenSource scope)
    {
        var token = scope.Token;
        try
        {
            var tile = await Task.Run(() => document.ReadTile(key, workers, token), token);
            if (!token.IsCancellationRequested && ReferenceEquals(_document, document))
            {
                _tiles[key] = tile;
                Map.SetTile(key, tile.Image);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            if (!token.IsCancellationRequested && ReferenceEquals(_document, document))
                _tiles[key] = new(null, true);
        }
        finally
        {
            if (_inFlight.TryGetValue(key, out var active) && ReferenceEquals(active, scope)) _inFlight.Remove(key);
            scope.Dispose();
            _activeWorkers -= workers;
            QueueVisible();
            UpdateNotice();
        }
    }

    private void UpdateNotice()
    {
        var rendering = _visible.Any(key => !_tiles.ContainsKey(key));
        MapLoading.Visibility = _opening is not null || rendering ? Visibility.Visible : Visibility.Collapsed;
        if (_markerNotice.Length > 0) MapNotice.Text = _markerNotice;
        else if (_opening is not null)
            MapNotice.Text = _document is null ? "正在读取存档…" : "正在重新读取存档…";
        else if (_document is not { } document) MapNotice.Text = "";
        else if (document.RegionCount == 0) MapNotice.Text = "这个存档没有可绘制的主世界区域。";
        else if (rendering) MapNotice.Text = "正在加载当前视野…";
        else if (_visible.Any(key => _tiles[key].Incomplete))
            MapNotice.Text = _visible.Any(key => _tiles[key].Image is not null)
                ? "当前视野有部分区块无法读取，已显示可用地形。"
                : "当前视野没有可读取的地表。";
        else if (_visible.All(key => _tiles[key].Image is null)) MapNotice.Text = "当前视野没有已保存的地表。";
        else MapNotice.Text = "拖动移动，滚轮缩放，右键添加标记";
    }

    private void UpdateControls()
    {
        ZoomInButton.IsEnabled = ZoomOutButton.IsEnabled = _document is not null;
        RerenderButton.IsEnabled = _document is not null && _opening is null;
        var player = _document?.PlayerLocation;
        PlayerLocationButton.IsEnabled = player is { IsOverworld: true };
        PlayerLocationButton.ToolTip = player is { } position
            ? $"{position.DimensionName}  {position.Coordinates}"
            : "存档中没有可读取的玩家位置";
        PlayerLocationNotice.Text = player is { IsOverworld: false } other
            ? $"玩家最后位于{other.DimensionName}，{other.Coordinates}" : "";
        var canEdit = _document is { MarkerNotice.Length: 0 };
        AddMarkerButton.IsEnabled = canEdit && _markers.Count < WorldMapDocument.MarkerLimit;
        RemoveMarkerButton.IsEnabled = canEdit && MarkerList.SelectedItem is WorldMapMarker;
        MarkerEmpty.Visibility = _markers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        MarkerList.Visibility = _markers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BeginMarker(WorldMapPoint point)
    {
        if (_document is not { MarkerNotice.Length: 0 }) return;
        _markerNotice = "";
        if (_markers.Count >= WorldMapDocument.MarkerLimit)
        {
            _markerNotice = $"这个存档最多保存 {WorldMapDocument.MarkerLimit} 个标记。";
            UpdateNotice();
            return;
        }
        _pendingMarker = point;
        MarkerPosition.Text = point.ToString();
        MarkerName.Clear();
        MarkerEditor.Visibility = Visibility.Visible;
        MarkerName.Focus();
        UpdateNotice();
    }

    private void EndMarker()
    {
        _pendingMarker = null;
        MarkerEditor.Visibility = Visibility.Collapsed;
        MarkerName.Clear();
    }

    private void SaveMarker()
    {
        if (_pendingMarker is not { } point) return;
        var name = MarkerName.Text.Trim();
        if (name.Length == 0)
        {
            _markerNotice = "请输入标记名称。";
            UpdateNotice();
            MarkerName.Focus();
            return;
        }
        var marker = new WorldMapMarker(Guid.NewGuid(), name, point.X, point.Z);
        if (!WriteMarkers([.. _markers, marker])) return;
        _markers.Add(marker);
        EndMarker();
        MarkerList.SelectedItem = marker;
        UpdateMarkers();
        Map.Focus();
    }

    private bool WriteMarkers(IReadOnlyList<WorldMapMarker> markers)
    {
        if (_document is not { } document) return false;
        try
        {
            document.SaveMarkers(markers);
            if (Window.GetWindow(this) is MainWindow window)
                window.Session.NotifyTask(markers.Count > _markers.Count ? "已添加地图标记。" : "已删除地图标记。", false);
            _markerNotice = "";
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _markerNotice = "无法保存地图标记。" + RuntimeSupport.Error(error);
            if (Window.GetWindow(this) is MainWindow window) window.Session.NotifyTask(_markerNotice, true);
            UpdateNotice();
            return false;
        }
    }

    private void UpdateMarkers()
    {
        Map.SetMarkers(_markers.ToArray());
        UpdateControls();
        UpdateNotice();
    }

    private void BackClicked(object sender, RoutedEventArgs e) => BackRequested?.Invoke();
    private void ZoomInClicked(object sender, RoutedEventArgs e) => Map.Zoom(1.25);
    private void ZoomOutClicked(object sender, RoutedEventArgs e) => Map.Zoom(0.8);
    private async void RerenderClicked(object sender, RoutedEventArgs e) => await LoadWorldDataAsync(rerender: true);
    private void PlayerLocationClicked(object sender, RoutedEventArgs e)
    {
        if (_document?.PlayerPoint is { } point) Map.CenterOn(point);
    }
    private void AddMarkerClicked(object sender, RoutedEventArgs e) => BeginMarker(Map.Center);
    private void SaveMarkerClicked(object sender, RoutedEventArgs e) => SaveMarker();
    private void CancelMarkerClicked(object sender, RoutedEventArgs e)
    {
        _markerNotice = "";
        EndMarker();
        UpdateNotice();
        Map.Focus();
    }
    private void MarkerNameKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        SaveMarker();
        e.Handled = true;
    }
    private void RemoveMarkerClicked(object sender, RoutedEventArgs e)
    {
        if (MarkerList.SelectedItem is not WorldMapMarker marker) return;
        if (!WriteMarkers(_markers.Where(item => item.Id != marker.Id).ToArray())) return;
        _markers.Remove(marker);
        UpdateMarkers();
    }
    private void MarkerSelected(object sender, SelectionChangedEventArgs e)
    {
        if (MarkerList.SelectedItem is WorldMapMarker marker) Map.CenterOn(marker.Point);
        UpdateControls();
    }
}
