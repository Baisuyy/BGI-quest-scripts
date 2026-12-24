using System.Windows;
using System.Windows.Controls;
using BetterGenshinImpact.View.Windows;
using BetterGenshinImpact.ViewModel.Pages;

namespace BetterGenshinImpact.View.Pages;

public partial class StoryContainerPage : Page
{
    public StoryContainerPage(StoryContainerPageViewModel viewModel)
    {
        DataContext = ViewModel = viewModel;
        InitializeComponent();
    }

    public StoryContainerPageViewModel ViewModel { get; }

    private void OpenStandaloneWindow_Click(object sender, RoutedEventArgs e)
    {
        StoryContainerWindow.ShowOrActivate();
    }
}
