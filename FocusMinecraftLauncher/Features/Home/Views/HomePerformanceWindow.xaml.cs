using System.Windows;
using System.Windows.Input;
using FocusMinecraftLauncher.Features.Home.Models;
using FocusMinecraftLauncher.Presentation;
using FocusMinecraftLauncher.Presentation.Controls;

namespace FocusMinecraftLauncher.Features.Home.Views;

internal sealed record ComponentMeasurement(string Name, string State, string Duration);

public partial class HomePerformanceWindow : Window
{
    private readonly Func<ComponentMeasurement[]> _measure;
    private IDisposable? _clock;

    internal HomePerformanceWindow(int selected, Action<int> change, Func<ComponentMeasurement[]> measure)
    {
        InitializeComponent();
        UiMotion.PrepareDialog(this);
        MaxWidth = SystemParameters.WorkArea.Width;
        MaxHeight = SystemParameters.WorkArea.Height;
        _measure = measure;
        int[] rates = [15, 24, 30, 45, 60];
        FrameRate.ItemsSource = rates.Select(n => $"{n} FPS").ToArray();
        FrameRate.SelectedIndex = Array.IndexOf(rates, selected);
        FrameRate.SelectionChanged += (_, _) =>
        {
            if (FrameRate.SelectedIndex < 0) return;
            int limit = rates[FrameRate.SelectedIndex];
            change(limit);
            TilePulse.SetLimit(limit);
            Refresh();
        };
        Loaded += (_, _) =>
        {
            Refresh();
            _clock ??= SystemSampler.Subscribe(1, _ => Refresh());
        };
        Closed += (_, _) => _clock?.Dispose();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && !FrameRate.IsDropDownOpen) Close(); };
    }

    private void Refresh()
    {
        static string Ratio(double? n) => n.HasValue ? $"{n:0.#}%" : "—";
        static string Size(long bytes) => bytes < 0 ? "—" : $"{bytes / 1048576d:0.#} MB";
        Cpu.Text = Ratio(SystemSampler.CpuLoad);
        Memory.Text = Ratio(SystemSampler.MemoryLoad);
        WorkingSet.Text = Size(Environment.WorkingSet);
        var (images, resources) = TileResources.CacheSize();
        var (used, limit) = DecodedImages.Usage();
        Images.Text = $"{used / 1048576d:0.#} / {limit / 1048576d:0} MiB";
        Images.ToolTip = $"缓存用量 / 当前上限，主页占用约 {images / 1048576d:0.#} MiB";
        ResourcesSize.Text = Size(resources);
        Movies.Text = Size(HomeMovieCache.Bytes);
        EffectiveLimit.Text = (SystemSampler.Playing ? "游戏运行中，上限 " : SystemSampler.LowPower ? "低功耗，上限 "
            : SystemSampler.Busy ? "高负载，上限 " : "当前上限 ")
            + TilePulse.EffectiveFps + " FPS";
        var rows = _measure();
        if (Components.ItemsSource is ComponentMeasurement[] previous && previous.SequenceEqual(rows)) return;
        ComponentCount.Text = $"顶层组件（{rows.Length}）";
        Empty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Components.ItemsSource = rows;
    }

    private void MoveWindow(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => Close();
}
