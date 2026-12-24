using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SimCommon;

namespace SimControlCenter;

public static partial class SelfTest
{
    /// <summary>在 WPF 调度线程上无窗口检查布局、拖放、真实传输、扫描和启停。</summary>
    public static bool RunUiTest(bool capture = false)
    {
        string dir = AppContext.BaseDirectory;
        string files = Path.Combine(dir, "received", $"ui-{Guid.NewGuid():N}");
        using var log = new StreamWriter(Path.Combine(dir, "uitest.log"), false) { AutoFlush = true };
        var dispatcher = Application.Current.Dispatcher;
        MainWindow window = null!;
        MainViewModel vm = null!;
        var errors = new StringWriter();
        using var listener = new TextWriterTraceListener(errors);
        var bindingTrace = PresentationTraceSources.DataBindingSource;
        var level = bindingTrace.Switch.Level;

        void WaitFor(Func<bool> predicate, string step)
        {
            long until = Environment.TickCount64 + 15000;
            while (!dispatcher.Invoke(predicate))
            {
                if (Environment.TickCount64 > until) throw new TimeoutException(step);
                Thread.Sleep(25);
            }
            log.WriteLine(step);
        }

        void Check(bool result, string step)
        {
            if (!result) throw new InvalidOperationException(step);
        }

        void Layout(int index, int width = 1260, int height = 780, string? name = null)
        {
            var size = new Size(width, height);
            var root = (FrameworkElement)window.Content;
            window.MainTabs.SelectedIndex = index;
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();
            dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            root.UpdateLayout();
            var page = (FrameworkElement)((TabItem)window.MainTabs.Items[index]).Content;
            Check(page.ActualHeight > 200 && page.ActualWidth <= width && page.ActualWidth > width - 70,
                $"第 {index} 页布局异常，{page.ActualWidth} × {page.ActualHeight}");
            if (index == 0)
            {
                var transfer = window.TransferPage;
                Check(transfer.ChooseDown.ActualWidth > 300 && transfer.ChooseUp.ActualWidth > 300 &&
                      transfer.MessageBox.ActualWidth > 200, "收发区过窄");
                if (vm.HasTransfers)
                    Check(transfer.FileList.ActualHeight >= 65 &&
                          transfer.FileList.ItemContainerGenerator.ContainerFromIndex(0) != null, "看不到文件任务");
            }
            if (index == 3)
                Check(window.SweepPage.Results.Columns.All(c => c.ActualWidth >= 70), "扫描表格列宽过小");
            if (!capture || name == null) return;
            string output = Path.Combine(dir, "ui-preview");
            Directory.CreateDirectory(output);
            var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            image.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine(output, name + ".png"));
            encoder.Save(file);
        }

        try
        {
            Directory.CreateDirectory(files);
            string source = Path.Combine(files, "固件升级包-模拟器-2026.12.bin");
            string small = Path.Combine(files, "说明文档.txt");
            string large = Path.Combine(files, "示波器采样记录-带有很长的中文文件名用于验证窄窗口下的任务详情和操作按钮.bin");
            var data = new byte[128 * 1024];
            new Random(31).NextBytes(data);
            File.WriteAllBytes(source, data);
            File.WriteAllText(small, "音频链路测试");
            File.WriteAllBytes(large, data);

            dispatcher.Invoke(() =>
            {
                bindingTrace.Listeners.Add(listener);
                bindingTrace.Switch.Level = SourceLevels.Error;
                window = new MainWindow();
                vm = (MainViewModel)window.DataContext;
                for (int i = 0; i < window.MainTabs.Items.Count; i++)
                {
                    Layout(i, 930, 610, $"compact-{i}");
                    Layout(i, name: $"page-{i}");
                }
                Layout(0);
                vm.SaveDirectory = files;
                Check(window.TransferPage.ChooseDown.IsEnabled && window.TransferPage.ChooseUp.IsEnabled &&
                      vm.RunSweepCommand.CanExecute(null), "未启动时应能直接收发并扫描");
                vm.SnrDb = 40;
                var page = window.TransferPage;
                int count = page.AddDrop(page.DownZone, new DataObject(DataFormats.FileDrop, new[] { source, small }));
                Check(count == 2 && vm.IsRunning && vm.HasActiveTransfers, "多选拖放未自动启动");
                Check(!vm.RunSweepCommand.CanExecute(null) && !vm.ChooseFolderCommand.CanExecute(null),
                    "传输期间应避免修改接收位置或启动扫描");
                Check(page.AddDrop(page.UpZone, new DataObject(DataFormats.FileDrop, new[] { large })) == 1, "反向拖放失败");
                vm.TrafficMode = RoleMode.Stress;
                vm.SelectedSampleRate = 48000;
                Check(vm.PendingProfile && vm.ActiveRate == 44100 && !vm.ApplyProfileCommand.CanExecute(null),
                    "草稿污染活动连接或允许中断文件");
                vm.RevertProfileCommand.Execute(null);
            });
            WaitFor(() => vm.IsConnected && vm.Transfers[0].CanPause && vm.Transfers[2].Percent > 0, "双向传输进入接收阶段");
            dispatcher.Invoke(() =>
            {
                var active = vm.Transfers[0];
                active.PauseCommand.Execute(null);
                Check(active.PauseLabel == "继续", "文件未暂停");
                vm.Message = new string('测', 342);
                Check(!vm.SendTextCommand.CanExecute(null), "未按 UTF-8 限制消息");
                vm.Message = "你好，MCU！";
                vm.SendTextCommand.Execute(null);
                Layout(0, name: "transfers");
                Layout(0, 930, 610, "compact-transfers");
                active.CancelCommand.Execute(null);
                vm.TrafficMode = RoleMode.Interactive;
            });
            WaitFor(() => !vm.HasActiveTransfers && vm.LastEcho.Contains("你好，MCU！"), "文本回显和文件传输完成");
            dispatcher.Invoke(() =>
            {
                Check(vm.Transfers[0].Stage == TransferStage.Cancelled && vm.Transfers[1].Completed &&
                      vm.Transfers[2].Completed && File.ReadAllBytes(vm.Transfers[2].SavedPath).AsSpan().SequenceEqual(data),
                    "任务行结果未反映真实交付");
                vm.Transfers[1].RetryCommand.Execute(null);
            });
            WaitFor(() => vm.Transfers.Count == 4 && !vm.HasActiveTransfers, "从历史记录重发同名文件");
            dispatcher.Invoke(() =>
            {
                string a = vm.Transfers[0].SavedPath, b = vm.Transfers[2].SavedPath;
                Check(a != b && File.ReadAllText(a) == File.ReadAllText(b), "重发覆盖了已有文件");
                Layout(0, name: "receipts");
                vm.LogSearch = "SHA-256";
                Check(vm.VisibleLogs.Cast<string>().All(x => x.Contains("SHA-256")), "日志筛选异常");
                vm.LogSearch = "";
                vm.ClearFinishedCommand.Execute(null);
                Check(!vm.HasTransfers && File.Exists(a) && File.Exists(b), "清除记录影响了磁盘文件");
                vm.SampleClock = true;
                vm.SelectedQamOrder = 1024;
                vm.SelectedCarriers = 204;
                vm.PrbsPayloadBytes = 2040;
                vm.ClockOffsetPpm = -100;
                vm.AdcBits = 12;
                vm.AdcGain = 4;
                vm.AdaptiveRate = false;
                vm.SnrDb = 42;
                Layout(4, name: "profile");
                vm.ApplyProfileCommand.Execute(null);
            });
            WaitFor(() => vm.RunNumber == 2 && vm.IsConnected && !vm.PendingProfile, "应用连接参数后重新建链");
            dispatcher.Invoke(() =>
            {
                Layout(3);
                vm.SweepStartDb = "40";
                vm.SweepStopDb = "42";
                vm.SweepStepDb = "abc";
                Check(!vm.RunSweepCommand.CanExecute(null), "非法输入未拦截");
                vm.SweepStepDb = "2";
                vm.SweepDwellSec = "0.8";
                vm.RunSweepCommand.Execute(null);
                Check(vm.IsSweeping && !vm.CanSubmit && !window.TrafficSelector.IsEnabled && !vm.CanControlChannel,
                    "扫描期间未隔离手动业务");
            });
            WaitFor(() => !vm.IsSweeping, "完成两档扫描");
            dispatcher.Invoke(() =>
            {
                Check(vm.SweepResults.Count == 2 && vm.ExportCsvCommand.CanExecute(null) &&
                      vm.TrafficMode == RoleMode.Interactive && vm.SnrDb == 42, "扫描结果缺失或未恢复设置");
                foreach (var row in vm.SweepResults)
                {
                    log.WriteLine(row);
                    Check(row.ElapsedMs >= 800 && row.SampleClock && row.QamOrder == 1024 &&
                          row.LowerPpm == -100 && row.Carriers == 204 && row.SampleRate == 44100 &&
                          row.PayloadBytes == 2040 && row.PayloadKbps > 0 && row.AdcBits == 12 &&
                          row.AdcGain == 4 && row.ClippedSamples == 0 &&
                          row.GoodputKbps is > 0 and < 80 && row.PayloadKbps <= row.GoodputKbps && row.DeliveredBer == 0,
                          "时钟、调制阶数、吞吐量或误码统计异常");
                }
                string csv = Path.Combine(files, "sweep.csv");
                vm.WriteCsv(csv);
                var lines = File.ReadAllLines(csv);
                Check(lines.Length == 3 && lines.All(l => l.Split(',').Length == 17), "CSV 列数或记录数不符");
                window.RefreshPlots();
                Layout(3, name: "sweep");
                vm.RunSweepCommand.Execute(null);
                vm.StopSweepCommand.Execute(null);
            });
            WaitFor(() => !vm.IsSweeping && vm.SweepResults.Count == 2, "预热时取消不覆盖上一轮结果");
            dispatcher.Invoke(() =>
            {
                vm.TrafficMode = RoleMode.Stress;
                Layout(2);
            });
            WaitFor(() => vm.Metrics.Upper.Rate != "0.00 kbps" && vm.Metrics.UpperConnected, "双向监控有实时数据");
            dispatcher.Invoke(() =>
            {
                Layout(2, name: "channel");
                Layout(1, name: "monitor");
                vm.BlackoutCommand.Execute(null);
                Check(vm.Blackout && !vm.IsConnected && !vm.RunSweepCommand.CanExecute(null), "模拟断线状态不正确");
                vm.BlackoutCommand.Execute(null);
                vm.StopCommand.Execute(null);
            });
            WaitFor(() => !vm.IsRunning && vm.StartCommand.CanExecute(null), "后台停止完成");
            dispatcher.Invoke(() =>
            {
                Check(!vm.IsConnected && !vm.Metrics.UpperConnected && !vm.Metrics.LowerConnected,
                    "停止后仍显示已连接");
                Check(errors.GetStringBuilder().Length == 0, "WPF 数据绑定错误\n" + errors);
            });
            return true;
        }
        catch (Exception ex) { log.WriteLine(ex); return false; }
        finally
        {
            dispatcher.Invoke(() =>
            {
                if (window != null) { vm?.Shutdown(); vm?.UpdateTransfers(); window.Close(); }
                bindingTrace.Listeners.Remove(listener);
                bindingTrace.Switch.Level = level;
            });
        }
    }
}
