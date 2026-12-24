using System.Linq;
using System.Windows;

namespace SimControlCenter;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 所有无头入口统一返回进程退出码，异常和断言失败均为非零。
        Func<bool>? test = null;
        if (e.Args.Contains("--selftest"))
            test = () => SelfTest.Run(TimeSpan.FromSeconds(e.Args.Contains("--long") ? 30 : 20));
        else if (e.Args.Contains("--uitest")) test = () => SelfTest.RunUiTest(e.Args.Contains("--capture"));
        else if (e.Args.Contains("--channeltest")) test = SelfTest.RunChannelTest;
        else if (e.Args.Contains("--filetest")) test = () => SelfTest.RunFileTest();
        else if (e.Args.Contains("--livetest")) test = SelfTest.RunLiveTest;
        else if (e.Args.Contains("--diagtest")) test = () => { SelfTest.RunDiag(); return true; };
        if (test != null)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Task.Run(test).ContinueWith(t =>
                Dispatcher.Invoke(() => Shutdown(t.IsCompletedSuccessfully && t.Result ? 0 : 1)));
            return;
        }

        new MainWindow().Show();
    }
}
