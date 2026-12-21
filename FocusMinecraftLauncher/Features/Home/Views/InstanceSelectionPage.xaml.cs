using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FocusMinecraftLauncher.Features.Home.ViewModels;
using FocusMinecraftLauncher.Presentation.Controls;
namespace FocusMinecraftLauncher.Features.Home.Views;

/// <summary>同一主页上下文中的实例选择；鼠标与键盘都调用相同选择命令。</summary>
public partial class InstanceSelectionPage : UserControl
{
    private readonly TranslateTransform _versionOffset = new();
    private InstanceSelectionViewModel? _viewModel;
    private bool _switching;

    public InstanceSelectionPage()
    {
        InitializeComponent();
        VersionList.RenderTransform = _versionOffset;
        IsVisibleChanged += (_, _) => { if (!IsVisible) ResetList(); };
        DataContextChanged += (_, _) => Track(DataContext as InstanceSelectionViewModel);
    }
    private void ChooseWithKeyboard(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is ListBox list && DataContext is InstanceSelectionViewModel vm
            && vm.ChooseInstance.CanExecute(list.SelectedItem))
        { vm.ChooseInstance.Execute(list.SelectedItem); e.Handled = true; }
    }

    private void Track(InstanceSelectionViewModel? viewModel)
    {
        if (_viewModel is not null) _viewModel.PropertyChanged -= ViewModelChanged;
        _viewModel = viewModel;
        if (_viewModel is not null) _viewModel.PropertyChanged += ViewModelChanged;
    }
    private void ViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(InstanceSelectionViewModel.SelectedFolder))
        {
            if (!IsVisible || !UiMotion.Allowed(this)) { ResetList(); return; }
            _switching = true;
            UiMotion.Move(_versionOffset, TranslateTransform.YProperty, 4, 110);
            UiMotion.Move(VersionList, OpacityProperty, .78, 110);
        }
        else if (e.PropertyName == nameof(InstanceSelectionViewModel.IsLoading) && _viewModel?.IsLoading == false && _switching)
            ResetList(animate: true);
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == ThemeVisuals.MotionAllowedProperty && e.NewValue is false && VersionList != null)
            ResetList();
    }

    private void ResetList(bool animate = false)
    {
        _switching = false;
        var ms = animate && IsVisible && UiMotion.Allowed(this) ? 165 : 0;
        UiMotion.Move(_versionOffset, TranslateTransform.YProperty, 0, ms);
        UiMotion.Move(VersionList, OpacityProperty, 1, ms);
    }
}
