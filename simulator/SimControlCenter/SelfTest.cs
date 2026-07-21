/*
 * SelfTest.cs - 无头编排自检（与 MainViewModel 相同的进程内内存路径）
 *
 * 在本进程内用 LoopbackSimulator 同时编排上/下位机两个 ATCP 实例（atcp.dll + atcp2.dll 隔离副本）
 * 与内存信道（无 socket / 无子进程 / 无文件 IPC），以 PRBS + AWGN 做 SNR 扫描，验证合并后的
 * 单进程内存链路可用性。结果写入 selftest.log。命令行：SimControlCenter.exe --selftest
 */

using System.IO;
using SimCommon;

namespace SimControlCenter;

public static class SelfTest
{
    public static void Run(TimeSpan duration)
    {
        string dir = AppContext.BaseDirectory;
        string logPath = Path.Combine(dir, "selftest.log");
        using var sw = new StreamWriter(logPath, false) { AutoFlush = true };
        void Log(string m) { lock (sw) sw.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {m}"); }

        Log("=== SelfTest: 进程内内存链路 (上/下位机双实例 + PRBS + AWGN) ===");

        var channel = new ChannelConfig { SnrDb = 40, AwgnEnabled = true };
        var cfg = AtcpConfig.Default();
        var sim = new LoopbackSimulator(channel, RoleMode.Prbs, cfg) { Logger = Log };

        try
        {
            sim.Start();

            // 等待就绪 + 建链（高 SNR 下）
            bool connected = false;
            for (int w = 0; w < 100; w++)
            {
                Thread.Sleep(100);
                if (sim.Error != null) { Log($"启动错误: {sim.Error}"); return; }
                var low = sim.Lower?.GetSnapshot();
                if (low is { State: AtcpState.Connected }) { connected = true; break; }
            }
            Log(connected ? "--- 建链完成，开始 SNR 扫描 ---" : "--- 警告: 超时未建链，仍继续扫描 ---");

            double[] snrs = { 40, 30, 22, 16, 12 };
            foreach (var snr in snrs)
            {
                channel.SnrDb = snr;
                var d0 = sim.Lower?.GetSnapshot();
                long f0 = d0?.Prbs.FramesReceived ?? 0, r0 = d0?.Stats.RetransmitCount ?? 0;
                long e0 = d0?.Prbs.BitErrors ?? 0, b0 = d0?.Prbs.BitsChecked ?? 0;

                for (int t = 0; t < 20; t++) Thread.Sleep(200); // 4s 驻留

                var d1 = sim.Lower?.GetSnapshot();
                var m = sim.Channel.GetSnapshot();
                long df = (d1?.Prbs.FramesReceived ?? 0) - f0, dr = (d1?.Stats.RetransmitCount ?? 0) - r0;
                long dbe = (d1?.Prbs.BitErrors ?? 0) - e0, dbc = (d1?.Prbs.BitsChecked ?? 0) - b0;
                double ber = dbc > 0 ? (double)dbe / dbc : 0.0;
                Log($"SWEEP 施加SNR={snr:F0}dB: state={d1?.State} 收帧+{df} 重传+{dr} " +
                    $"交付BER={ber:E1} 库SNR={d1?.Stats.SnrDb:F1}dB applSNR={m.DlAppliedSnrDb:F1}dB qam={d1?.Stats.QamOrderCurrent}");
            }
        }
        catch (Exception ex) { Log($"EXCEPTION: {ex}"); }
        finally
        {
            try { sim.Stop(); } catch { }
            Log("=== SelfTest 结束 ===");
        }
    }

    /// <summary>无头文件传输自检：双向发送确定性买包并校验完整性。命令行：--filetest</summary>
    public static void RunFileTest(int sizeBytes = 8192)
    {
        string dir = AppContext.BaseDirectory;
        string logPath = Path.Combine(dir, "filetest.log");
        using var sw = new StreamWriter(logPath, false) { AutoFlush = true };
        void Log(string m) { lock (sw) sw.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {m}"); }

        Log("=== FileTest: 进程内内存链路双向文件传输 + SHA-256 校验 ===");
        var channel = new ChannelConfig { SnrDb = 40, AwgnEnabled = true };
        var cfg = AtcpConfig.Default();
        var sim = new LoopbackSimulator(channel, RoleMode.File, cfg) { Logger = Log };

        // 确定性测试数据
        var up2low = new byte[sizeBytes];
        var low2up = new byte[sizeBytes];
        for (int i = 0; i < sizeBytes; i++) { up2low[i] = (byte)(i * 31 + 7); low2up[i] = (byte)(i * 17 + 3); }

        try
        {
            sim.Start();
            bool connected = false;
            for (int w = 0; w < 100; w++)
            {
                Thread.Sleep(100);
                if (sim.Error != null) { Log($"启动错误: {sim.Error}"); return; }
                if (sim.Ready && sim.Lower?.GetSnapshot() is { State: AtcpState.Connected }) { connected = true; break; }
            }
            if (!connected) { Log("超时未建链，中止。"); return; }
            Log("建链完成，开始双向发送文件...");

            sim.Upper!.SendFile(up2low, "up2low.bin");
            sim.Lower!.SendFile(low2up, "low2up.bin");

            bool doneU = false, doneL = false;
            for (int w = 0; w < 600 && !(doneU && doneL); w++)   // 最多 ~60s
            {
                Thread.Sleep(100);
                var lf = sim.Lower!.GetFileSnapshot();   // 下位机收到上位机的文件
                var uf = sim.Upper!.GetFileSnapshot();   // 上位机收到下位机的文件
                if (!doneU && lf.RxComplete)
                {
                    doneU = true;
                    Log($"[上→下] 完成: {lf.RxName} {lf.RxTotal}字节 完整性={(lf.RxVerified ? "一致✓" : "不一致✗")}");
                }
                if (!doneL && uf.RxComplete)
                {
                    doneL = true;
                    Log($"[下→上] 完成: {uf.RxName} {uf.RxTotal}字节 完整性={(uf.RxVerified ? "一致✓" : "不一致✗")}");
                }
            }
            if (!doneU) Log("[上→下] 超时未完成");
            if (!doneL) Log("[下→上] 超时未完成");
        }
        catch (Exception ex) { Log($"EXCEPTION: {ex}"); }
        finally
        {
            try { sim.Stop(); } catch { }
            Log("=== FileTest 结束 ===");
        }
    }
}
