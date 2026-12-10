using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ProjectBunny.App.ViewModels;

namespace ProjectBunny.App.Views;

public partial class BrowseModsView : UserControl
{
    public BrowseModsView()
    {
        InitializeComponent();
    }

    private BrowseModsViewModel? Vm => DataContext as BrowseModsViewModel;

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Vm is not null)
        {
            _ = Vm.SearchCommand.ExecuteAsync(null);
        }
    }

    private void ModCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is GbModCardVm card && Vm is not null)
        {
            _ = Vm.OpenDetailCommand.ExecuteAsync(card);
        }
    }

    private void DrawerBackdrop_Click(object sender, MouseButtonEventArgs e)
    {
        Vm?.CloseDetailCommand.Execute(null);
    }

    private void DetailHeroImage_Click(object sender, MouseButtonEventArgs e)
    {
        Vm?.ToggleDetailBlurCommand.Execute(null);
    }

    private void DetailThumb_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is GbPreviewThumbVm thumb && Vm is not null)
        {
            _ = Vm.SelectDetailImageCommand.ExecuteAsync(thumb);
        }
    }
}
