using System.Windows.Controls;
using BetterGenshinImpact.ViewModel.Pages;

namespace BetterGenshinImpact.View.Controls;

/// <summary>
///     首页「游戏一览」面板。挂载/卸载时通知首页 ViewModel 启停秒表与订阅，
///     面板本身不持有数据，全部来自 <see cref="HomePageViewModel" />。
/// </summary>
public partial class GameOverviewPanel : UserControl
{
    private HomePageViewModel? _attached;

    public GameOverviewPanel()
    {
        InitializeComponent();

        Loaded += (_, _) => TryAttach();
        Unloaded += (_, _) => Detach();
        DataContextChanged += (_, _) =>
        {
            Detach();
            TryAttach();
        };
    }

    private void TryAttach()
    {
        if (!IsLoaded) return;

        if (DataContext is not HomePageViewModel viewModel) return;
        if (ReferenceEquals(_attached, viewModel)) return;

        _attached = viewModel;
        viewModel.GameOverviewAttach();
    }

    private void Detach()
    {
        if (_attached is null) return;

        _attached.GameOverviewDetach();
        _attached = null;
    }
}
