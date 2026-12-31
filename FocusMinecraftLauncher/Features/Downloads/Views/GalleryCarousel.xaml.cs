using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FocusMinecraftLauncher.Features.Downloads.ViewModels;
using FocusMinecraftLauncher.Presentation.Controls;

namespace FocusMinecraftLauncher.Features.Downloads.Views;

/// <summary>页内和放大层使用同一套轮播控件。只有可见的控件需要保留原图。</summary>
public partial class GalleryCarousel : UserControl
{
    private GalleryPreviewViewModel? _active;

    public GalleryCarousel()
    {
        InitializeComponent();
        Loaded += (_, _) => UpdateViewer();
        Unloaded += (_, _) => SetViewer(null);
        IsVisibleChanged += (_, _) => UpdateViewer();
        DataContextChanged += (_, _) => UpdateViewer();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == ThemeVisuals.WindowActiveProperty && IsLoaded) UpdateViewer();
    }

    private void UpdateViewer() => SetViewer(IsLoaded && IsVisible && ThemeVisuals.GetWindowActive(this)
        ? DataContext as GalleryPreviewViewModel : null);

    private void SetViewer(GalleryPreviewViewModel? gallery)
    {
        if (_active == gallery) return;
        _active?.Detach();
        _active = gallery;
        _active?.Attach();
    }

    private void GalleryImageClicked(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Image image || _active is not { CanNavigate: true } preview) return;
        image.Focus();
        var left = e.GetPosition(image).X < image.ActualWidth / 2;
        (left ? preview.Previous : preview.Next).Execute(null);
        e.Handled = true;
    }

    private void GalleryKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None || e.Key is not (Key.Left or Key.Right) ||
            _active is not { CanNavigate: true } preview) return;
        (e.Key == Key.Left ? preview.Previous : preview.Next).Execute(null);
        e.Handled = true;
    }

    private void GallerySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: { } selected } strip) strip.ScrollIntoView(selected);
    }
}
