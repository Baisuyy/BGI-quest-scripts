using BetterGenshinImpact.ViewModel.Pages;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace BetterGenshinImpact.View.Pages;

/// <summary>「体力计划」看板：挑内容、排次数、算体力够不够。</summary>
public partial class ResinPlannerPage : UserControl
{
    public ResinPlannerPage(ResinPlannerPageViewModel viewModel)
    {
        DataContext = ViewModel = viewModel;
        InitializeComponent();
    }

    public ResinPlannerPageViewModel ViewModel { get; }

    /// <summary>
    ///     列表项里的队伍下拉不能吞滚轮：鼠标划过就改队伍太容易误操作。
    ///     把滚动事件转给外层 <see cref="ScrollViewer" />，下拉只在展开时用滚轮。
    /// </summary>
    private void PartyCombo_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;

        var args = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = sender
        };

        DependencyObject? node = sender as DependencyObject;
        while (node is not null and not ScrollViewer)
        {
            node = VisualTreeHelper.GetParent(node);
        }

        (node as ScrollViewer)?.RaiseEvent(args);
    }
}
