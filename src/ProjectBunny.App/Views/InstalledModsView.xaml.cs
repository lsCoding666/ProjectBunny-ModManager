using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ProjectBunny.App.ViewModels;

namespace ProjectBunny.App.Views;

public partial class InstalledModsView : UserControl
{
    public InstalledModsView()
    {
        InitializeComponent();
    }

    private void ModPreview_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is InstalledModCardVm card)
        {
            card.OpenDetailsCommand.Execute(null);
        }
    }

    private void GroupHeader_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is CharacterModGroupVm group)
        {
            group.ToggleExpandedCommand.Execute(null);
        }
    }

    private void ModCard_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is InstalledModCardVm card)
        {
            card.EnsurePreviewLoaded();
        }
    }

    private void ModCard_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is InstalledModCardVm card)
        {
            card.EnsurePreviewLoaded();
        }
    }
}
