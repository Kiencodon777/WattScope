using System.Windows.Controls;
using WattScope.Core.Models;
using WattScope.UI.ViewModels;

namespace WattScope.UI.Views;

public partial class HistoryView : UserControl
{
    public HistoryView()
    {
        InitializeComponent();
    }

    private void OnHistoryChartBucketClicked(object? sender, RollupBucket bucket)
    {
        if (DataContext is HistoryViewModel vm)
        {
            vm.SelectBucket(bucket);
        }
    }
}
