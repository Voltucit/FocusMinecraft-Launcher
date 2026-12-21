using System.Windows;
using FocusMinecraftLauncher.Features.Home.Models;

namespace FocusMinecraftLauncher.Features.Home.Views;

public partial class CustomHomeView
{
    private HomePerformanceWindow? _performance;

    internal void OpenPerformance()
    {
        if (_performance != null) { _performance.Activate(); return; }
        var session = Home.Session;
        _performance = new HomePerformanceWindow(session.HomeAnimationFps, fps => session.HomeAnimationFps = fps, Measurements)
            { Owner = Window.GetWindow(this) };
        _performance.Closed += (_, _) =>
        {
            Unloaded -= ClosePerformance;
            _performance = null;
        };
        Unloaded += ClosePerformance;
        _performance.Show();
    }

    private void ClosePerformance(object sender, RoutedEventArgs e) => _performance?.Close();

    private ComponentMeasurement[] Measurements() => Frames
        .OrderByDescending(frame => _createMs.GetValueOrDefault(((HomeTile)frame.Tag).Id))
        .Select(frame =>
        {
            var tile = (HomeTile)frame.Tag;
            var title = tile.Get("title") is { Length: > 0 } name ? name : tile.Title;
            string status = frame.Content switch
            {
                TileSurface { HasError: true } => "异常占位",
                TileSurface { Running: false } => "已暂停",
                TileSurface when tile.Kind == HomeTileKind.Unknown => "未知组件",
                TileSurface => IsEditing ? "预览中" : "显示中",
                _ => "异常占位"
            };
            string elapsed = _createMs.TryGetValue(tile.Id, out var ms) ? $"{ms:0.00} ms" : "—";
            return new ComponentMeasurement(title, status, elapsed);
        }).ToArray();
}
