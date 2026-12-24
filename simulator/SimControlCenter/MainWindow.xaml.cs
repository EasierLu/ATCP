using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace SimControlCenter;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    private readonly DispatcherTimer _timer;
    private string? _lastLog;
    private int _lastRun;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        _vm.ConfirmStop = ConfirmStop;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += OnTick;
        _timer.Start();
        Closing += (_, e) =>
        {
            if (_vm.HasActiveTransfers && !_vm.IsStopping) e.Cancel = !ConfirmStop();
        };
        Closed += (_, _) => { _timer.Stop(); _vm.Shutdown(); };
    }

    private bool ConfirmStop() => MessageBox.Show(this,
        "停止将中断正在传输的文件并取消排队任务，已保存的文件会保留。确定停止吗？",
        "仍有文件未传完", MessageBoxButton.YesNo, MessageBoxImage.Warning,
        MessageBoxResult.No) == MessageBoxResult.Yes;

    private void OnTick(object? sender, EventArgs e)
    {
        _vm.Refresh();
        if (_lastRun != _vm.RunNumber)
        {
            _lastRun = _vm.RunNumber;
            ChannelPage.Clear();
        }
        if (_vm.IsRunning && !_vm.IsStopping) RefreshPlots();
        if (LogPanel.Visibility == Visibility.Visible && _vm.FollowLog && LogList.Items.Count > 0 &&
            _lastLog != LogList.Items[^1] as string)
            ScrollLog();
    }

    internal void RefreshPlots()
    {
        // 未显示的波形和频谱无需反复复制采样、计算 FFT 或触发重绘。
        if (MainTabs.SelectedItem == MonitorPage.Parent) MonitorPage.Refresh(_vm);
        if (MainTabs.SelectedItem == ChannelPage.Parent) ChannelPage.Refresh(_vm);
        if (MainTabs.SelectedItem == SweepPage.Parent) SweepPage.Refresh(_vm);
    }

    private void TabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource == MainTabs && DataContext is MainViewModel) RefreshPlots();
    }

    private void GoToSweep(object sender, RoutedEventArgs e) => MainTabs.SelectedIndex = 3;

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.L && Keyboard.Modifiers == ModifierKeys.Control)
        {
            ToggleLog(this, e);
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    private void ToggleLog(object sender, RoutedEventArgs e)
    {
        bool show = LogPanel.Visibility != Visibility.Visible;
        LogPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        LogChevron.Text = show ? "\uE70D" : "\uE70E";
        if (show && _vm.FollowLog) ScrollLog();
    }

    private void LogMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta > 0) Follow.IsChecked = false;
    }

    private void FollowChecked(object sender, RoutedEventArgs e) => ScrollLog();

    private void ScrollLog()
    {
        if (LogList == null || LogList.Items.Count == 0) return;
        _lastLog = LogList.Items[^1] as string;
        LogList.ScrollIntoView(LogList.Items[^1]);
    }
}
