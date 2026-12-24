using System;
using System.Windows;
using System.Windows.Controls;
using BetterGenshinImpact.ViewModel.Windows;

namespace BetterGenshinImpact.View.Windows;

/// <summary>「剧情容器」独立窗口：章/幕 → 脚本 → 节点树，点击节点上号执行。</summary>
public partial class StoryContainerWindow : Window
{
    private static StoryContainerWindow? _instance;

    public StoryContainerWindow(StoryContainerWindowViewModel viewModel)
    {
        InitializeComponent();
        DataContext = ViewModel = viewModel;
        Closed += OnClosed;
    }

    public StoryContainerWindowViewModel ViewModel { get; }

    private void OnClosed(object? sender, EventArgs e)
    {
        ViewModel.Detach();
        if (ReferenceEquals(_instance, this)) _instance = null;
    }

    private void LogBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox box) box.ScrollToEnd();
    }

    /// <summary>打开窗口；已经开着时切到前台。主窗口导航与旧页面按钮都走这里。</summary>
    public static void ShowOrActivate()
    {
        var app = Application.Current;
        if (app is null) return;
        app.Dispatcher.Invoke(() =>
        {
            if (_instance is { IsLoaded: true })
            {
                _instance.Activate();
                return;
            }

            var window = App.GetService<StoryContainerWindow>();
            if (window is null) return;
            _instance = window;
            window.Show();
            window.Activate();
        });
    }
}
