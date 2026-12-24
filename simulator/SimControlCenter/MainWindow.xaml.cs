using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace SimControlCenter;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    private readonly DispatcherTimer _timer;
    private readonly SpectrumFrame _downlink = new(), _uplink = new();
    private string? _lastLog;
    private int _lastRun;
    internal InspectorWindow? MonitorWindow { get; private set; }
    internal InspectorWindow? ChannelWindow { get; private set; }

    public MainWindow()
    {
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        DataContext = _vm;
        PopMonitor.Command = new RelayCommand(OpenMonitor);
        PopChannel.Command = new RelayCommand(OpenChannel);
        RegisterNavigation(this);
        _vm.ConfirmStop = ConfirmStop;
        _vm.FilesQueued += () =>
        {
            MainTabs.SelectedIndex = 0;
            var list = TransferPage.FileList;
            if (list.Items.Count > 0) list.ScrollIntoView(list.Items[0]);
        };
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += OnTick;
        _timer.Start();
        Closing += (_, e) =>
        {
            if (_vm.HasActiveTransfers && !_vm.IsStopping) e.Cancel = !ConfirmStop();
        };
        Closed += (_, _) =>
        {
            _timer.Stop();
            MonitorWindow?.Close();
            ChannelWindow?.Close();
            _vm.Shutdown();
        };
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
            MonitorPage.Clear();
            (ChannelWindow?.Page as ChannelView)?.Clear();
            (MonitorWindow?.Page as MonitorView)?.Clear();
        }
        if (_vm.IsRunning && !_vm.IsStopping) RefreshPlots(includeInspectors: true);
        if (LogPanel.Visibility == Visibility.Visible && _vm.FollowLog && LogList.Items.Count > 0 &&
            _lastLog != LogList.Items[^1] as string)
            ScrollLog();
    }

    internal void RefreshPlots(bool includeInspectors = false)
    {
        bool main = WindowState != WindowState.Minimized;
        if (main && MainTabs.SelectedItem == MonitorPage.Parent) MonitorPage.Refresh(_vm);
        if (main && MainTabs.SelectedItem == SweepPage.Parent) SweepPage.Refresh(_vm);
        if (includeInspectors && MonitorWindow is { NeedsRefresh: true, Page: MonitorView monitor })
            monitor.Refresh(_vm);

        // 主窗口最小化时，独立窗口继续采样。两处都不看频谱时不需要计算 FFT。
        if (!_vm.IsRunning || _vm.IsStopping) return;
        bool inline = main && MainTabs.SelectedItem == ChannelPage.Parent && !ChannelPage.Frozen;
        var channel = includeInspectors && ChannelWindow is { NeedsRefresh: true } ?
            ChannelWindow.Page as ChannelView : null;
        if (!inline && channel is not { Frozen: false }) return;
        _downlink.Capture(_vm, true);
        _uplink.Capture(_vm, false);
        if (inline) ChannelPage.Refresh(_vm.ActiveRate, _downlink, _uplink);
        if (channel is { Frozen: false }) channel.Refresh(_vm.ActiveRate, _downlink, _uplink);
    }

    internal void RegisterNavigation(Window window)
    {
        // 弹窗取得焦点后，继续用同一组快捷键打开另一个窗口或回到工作台。
        window.InputBindings.Add(new KeyBinding(new RelayCommand(() =>
        {
            MainTabs.SelectedIndex = 0;
            if (window != this) InspectorWindow.BringForward(this);
        }), Key.D1, ModifierKeys.Control));
        window.InputBindings.Add(new KeyBinding(PopMonitor.Command, Key.D2, ModifierKeys.Control));
        window.InputBindings.Add(new KeyBinding(PopChannel.Command, Key.D3, ModifierKeys.Control));
    }

    private void OpenMonitor()
    {
        if (MonitorWindow != null) { InspectorWindow.BringForward(MonitorWindow); return; }
        var view = new MonitorView();
        MonitorWindow = new InspectorWindow(this, view, "链路监控");
        MonitorWindow.Closed += (_, _) => MonitorWindow = null;
        MonitorWindow.Show();
        view.Refresh(_vm);
    }

    private void OpenChannel()
    {
        if (ChannelWindow != null) { InspectorWindow.BringForward(ChannelWindow); return; }
        ChannelWindow = new InspectorWindow(this, new ChannelView(), "信道与频谱");
        ChannelWindow.Closed += (_, _) => ChannelWindow = null;
        ChannelWindow.Show();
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
