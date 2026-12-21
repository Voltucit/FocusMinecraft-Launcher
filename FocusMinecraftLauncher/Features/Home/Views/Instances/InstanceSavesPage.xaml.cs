using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using FocusMinecraftLauncher.Features.Home.ViewModels.Instances;
using FocusMinecraftLauncher.Infrastructure.Runtime;
using FocusMinecraftLauncher.Presentation.Controls;

namespace FocusMinecraftLauncher.Features.Home.Views.Instances;

public partial class InstanceSavesPage : UserControl
{
    private FrameworkElement? _mapButton;

    public InstanceSavesPage()
    {
        InitializeComponent();
        WorldMap.BackRequested += CloseMap;
        Unloaded += (_, _) => CloseMap();
        DataContextChanged += (_, _) => CloseMap();
    }

    private async void OpenMapClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PreviewSaveRow row } button
            || Application.Current is not App app) return;
        _mapButton = button;
        SaveList.Visibility = Visibility.Collapsed;
        WorldMap.Visibility = Visibility.Visible;
        UiMotion.Arrive(WorldMap, 8);
        var profileId = (DataContext as InstanceSavesViewModel)?.CurrentPlayerId;
        await WorldMap.OpenWorldAsync(row, app.Configuration.ConfigDirectory, profileId);
    }

    private void CloseMap()
    {
        if (WorldMap.Visibility != Visibility.Visible) return;
        WorldMap.CloseWorld();
        WorldMap.Visibility = Visibility.Collapsed;
        SaveList.Visibility = Visibility.Visible;
        if (IsLoaded && IsVisible)
        {
            UiMotion.Arrive(SaveList, -8);
            _mapButton?.Focus();
        }
        _mapButton = null;
    }

    private void ListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!SaveList.IsVisible || e.OriginalSource is not FrameworkElement { DataContext: PreviewSaveRow row } element)
            return;
        for (DependencyObject? current = element; current is not null && current != sender;
            current = VisualTreeHelper.GetParent(current))
        {
            if (current is ButtonBase) return;
        }

        try { RuntimeSupport.OpenFolder(row.Path); }
        catch (Exception) { }
    }
}
