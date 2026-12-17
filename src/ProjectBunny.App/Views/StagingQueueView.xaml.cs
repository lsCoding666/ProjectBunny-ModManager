using System.Windows;
using System.Windows.Controls;
using ProjectBunny.App.ViewModels;

namespace ProjectBunny.App.Views;

public partial class StagingQueueView : UserControl
{
    public StagingQueueView()
    {
        InitializeComponent();
    }

    private void PendingCard_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is PendingModItemVm item)
        {
            item.EnsurePreviewLoaded();
        }
    }

    private void PendingCard_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is PendingModItemVm item)
        {
            item.EnsurePreviewLoaded();
        }
    }
}
