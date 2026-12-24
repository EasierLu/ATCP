using System.Windows;
using System.Windows.Controls;

namespace SimControlCenter;

/// <summary>共享主窗口的会话和刷新时钟。独立的顶层窗口可分屏、置顶，主窗口最小化后仍能观察。</summary>
public partial class InspectorWindow : Window
{
    private readonly MainWindow _main;
    internal bool NeedsRefresh => IsVisible && WindowState != WindowState.Minimized;
    internal UserControl Page => (UserControl)Host.Content;

    internal InspectorWindow(MainWindow main, UserControl page, string caption)
    {
        InitializeComponent();
        _main = main;
        DataContext = main.DataContext;
        Title = $"{caption} · ATCP";
        Caption.Text = caption;
        Host.Content = page;
        if (page is ChannelView channel)
        {
            MinWidth = 556;
            ShowSettings.Visibility = Visibility.Visible;
            channel.ShowControls(false);
        }
    }

    private void SettingsChanged(object sender, RoutedEventArgs e)
    {
        if (Page is ChannelView channel) channel.ShowControls(ShowSettings.IsChecked == true);
    }

    private void GoToMain(object sender, RoutedEventArgs e) => BringForward(_main);

    internal static void BringForward(Window window)
    {
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        if (window.ShowActivated) window.Activate();
    }
}
