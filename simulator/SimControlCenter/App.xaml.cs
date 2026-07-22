using System.Linq;
using System.Windows;

namespace SimControlCenter;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 无头自检：在单进程内编排上/下位机(验证 GUI 的进程内内存路径)，写日志后退出。
        if (e.Args.Contains("--selftest"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var dur = TimeSpan.FromSeconds(e.Args.Contains("--long") ? 30 : 20);
            // 在后台线程运行（与真实 MainViewModel.Start 一致），避免占用 UI 线程。
            Task.Run(() => SelfTest.Run(dur))
                .ContinueWith(_ => Dispatcher.Invoke(() => Shutdown(0)));
            return;
        }

        // 无头文件传输自检：验证双向文件发送与完整性校验。
        if (e.Args.Contains("--filetest"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Task.Run(() => SelfTest.RunFileTest())
                .ContinueWith(_ => Dispatcher.Invoke(() => Shutdown(0)));
            return;
        }

        // 无头稳定性诊断(稍长)：重传率/重连/连续文件/重连恢复。
        if (e.Args.Contains("--diagtest"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Task.Run(() => SelfTest.RunDiag())
                .ContinueWith(_ => Dispatcher.Invoke(() => Shutdown(0)));
            return;
        }

        new MainWindow().Show();
    }
}
