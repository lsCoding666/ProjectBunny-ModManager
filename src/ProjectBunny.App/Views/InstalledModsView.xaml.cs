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
}
