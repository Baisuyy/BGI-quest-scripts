using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BetterGenshinImpact.ViewModel.Pages;

namespace BetterGenshinImpact.View.Pages;

/// <summary>「音乐播放」页的代码后置：只转发拖放和进度条交互。</summary>
public partial class MusicPlayerPage : Page
{
    public MusicPlayerPage(MusicPlayerPageViewModel viewModel)
    {
        DataContext = ViewModel = viewModel;
        InitializeComponent();
    }

    public MusicPlayerPageViewModel ViewModel { get; }

    private void Page_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Page_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
        {
            ViewModel.AddDroppedPaths(paths);
        }

        e.Handled = true;
    }

    private void TrackList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel.SelectedTrack is not null)
        {
            ViewModel.PlaySelectedCommand.Execute(null);
        }
    }

    private void ProgressSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        ViewModel.BeginSeeking();
    }

    private void ProgressSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        ViewModel.SeekTo(ProgressSlider.Value);
    }

    private void ProgressSlider_LostMouseCapture(object sender, MouseEventArgs e)
    {
        ViewModel.EndSeeking();
    }
}
