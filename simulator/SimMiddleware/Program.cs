/*
 * SimMiddleware — ATCP 模拟器中间件（控制台薄壳）
 *
 * 现基于 SimCommon.MiddlewareEngine 实现：3 通道 TCP 中继 + 物理层信道损伤注入。
 *   Port 9001: L Channel  (下行，承载信号，施加下行信道模型)
 *   Port 9002: R Channel  (差分右声道，直通)
 *   Port 9003: Mic Channel(上行，承载信号，施加上行信道模型)
 *
 * 用法：
 *   SimMiddleware [--preset=Clean|MildIndoor|UrbanMultipath|Harsh] [--snr=<dB>]
 *
 * 启动顺序：先启动中间件，再启动上位机和下位机（顺序无关）。
 * 提示：图形化实时调参请使用 SimControlCenter。
 */

using SimCommon;

Console.OutputEncoding = System.Text.Encoding.UTF8;
DualWriter.Init("middleware");

Console.WriteLine("╔══════════════════════════════════════════╗");
Console.WriteLine("║      ATCP Simulator Middleware           ║");
Console.WriteLine("╠══════════════════════════════════════════╣");
Console.WriteLine("║  9001 L (下行信号)  9003 Mic (上行信号)  ║");
Console.WriteLine("║  9002 R (直通)   + 物理层信道损伤注入     ║");
Console.WriteLine("╚══════════════════════════════════════════╝");
Console.WriteLine();

var channel = new ChannelConfig();
foreach (var a in args)
{
    if (a.StartsWith("--preset=", StringComparison.OrdinalIgnoreCase))
    {
        if (Enum.TryParse<ChannelPreset>(a.Substring("--preset=".Length), true, out var p))
            channel.ApplyPreset(p);
    }
    else if (a.StartsWith("--snr=", StringComparison.OrdinalIgnoreCase))
    {
        if (double.TryParse(a.Substring("--snr=".Length), out var snr))
            channel.SnrDb = snr;
    }
}

Console.WriteLine($"[Middleware] 信道: 启用={channel.Enabled} SNR={channel.SnrDb:F1}dB " +
                  $"多径={channel.MultipathEnabled} 衰落={channel.FadingEnabled} " +
                  $"抖动={channel.JitterEnabled} 失真={channel.DistortionEnabled}");

using var engine = new MiddlewareEngine(channel);
engine.Logger = Console.WriteLine;
engine.Start();

var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
    Console.WriteLine("\n[Middleware] 正在关闭...");
};

try
{
    while (!cts.IsCancellationRequested)
    {
        await Task.Delay(5000, cts.Token);
        var s = engine.GetSnapshot();
        Console.WriteLine($"[Middleware] 下行 {s.DownlinkBps / 1000.0:F1}kbps (SNR={FmtDb(s.DlAppliedSnrDb)}), " +
                          $"上行 {s.UplinkBps / 1000.0:F1}kbps (SNR={FmtDb(s.UlAppliedSnrDb)})");
    }
}
catch (OperationCanceledException) { /* 正常退出 */ }

engine.Stop();
Console.WriteLine("[Middleware] 已退出。");
return;

static string FmtDb(double db) =>
    double.IsPositiveInfinity(db) ? "∞" : $"{db:F1}dB";
