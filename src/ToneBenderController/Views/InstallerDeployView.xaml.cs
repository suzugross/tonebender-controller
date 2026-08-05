using System.Collections.Specialized;
using System.Windows.Controls;
using ToneBenderController.ViewModels;

namespace ToneBenderController.Views;

public partial class InstallerDeployView : UserControl
{
    public InstallerDeployView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, System.Windows.DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is InstallerDeployViewModel vm)
        {
            vm.DeployLog.CollectionChanged += OnDeployLogChanged;
        }
    }

    private void OnDeployLogChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(() => LogScroller.ScrollToEnd());
    }
}
