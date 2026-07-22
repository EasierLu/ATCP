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

    /// <summary>稳定性诊断(稍长时间)：重传率/重连/连续文件/重连恢复。命令行：--diagtest</summary>
    public static void RunDiag()
    {
        string dir = AppContext.BaseDirectory;
        string logPath = Path.Combine(dir, "diag.log");
        using var sw = new StreamWriter(logPath, false) { AutoFlush = true };
        void Log(string m) { lock (sw) sw.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {m}"); }

        Log("=== DIAG: 稳定性诊断 ===");
        DiagLink(Log, "perfect(信道关闭)", chEnabled: false, snr: 0, seconds: 15);
        DiagLink(Log, "AWGN-30dB", chEnabled: true, snr: 30, seconds: 15);
        DiagFileSeq(Log, "AWGN-30dB", chEnabled: true, snr: 30, count: 3, size: 16384);
        DiagFileSeq(Log, "AWGN-30dB-大文件128K", chEnabled: true, snr: 30, count: 1, size: 131072);
        // 振荡复现: 高 SNR(让 desired=64) + 多径(频选性衰落使 64QAM 实际失败) -> 考验抗振荡
        var chMp = new ChannelConfig(); chMp.ApplyPreset(ChannelPreset.MildIndoor); chMp.SnrDb = 38;
        DiagFileChan(Log, "多径+38dB(振荡复现)", chMp, 131072);
        var chUrban = new ChannelConfig(); chUrban.ApplyPreset(ChannelPreset.MildIndoor); chUrban.SnrDb = 42;
        DiagFileChan(Log, "多径+42dB(高SNR)", chUrban, 131072);
        DiagStress(Log, "AWGN-30dB", snr: 30, seconds: 45);
        DiagReconnect(Log);
        Log("=== DIAG 结束 ===");
    }

    private static bool WaitConnected(LoopbackSimulator sim, int ms)
    {
        int w = 0;
        while (w < ms)
        {
            Thread.Sleep(100); w += 100;
            if (sim.Error != null) return false;
            if (sim.Ready && sim.Lower?.GetSnapshot() is { State: AtcpState.Connected }
                          && sim.Upper?.GetSnapshot() is { State: AtcpState.Connected }) return true;
        }
        return false;
    }

    private static void DiagLink(Action<string> Log, string label, bool chEnabled, double snr, int seconds)
    {
        var ch = new ChannelConfig { Enabled = chEnabled, AwgnEnabled = chEnabled, SnrDb = snr };
        var sim = new LoopbackSimulator(ch, RoleMode.Prbs, AtcpConfig.Default());
        try
        {
            sim.Start();
            if (!WaitConnected(sim, 10000)) { Log($"[{label}] 未建链 (err={sim.Error})"); return; }
            int minQ = 9999, maxQ = 0;
            long t0 = Environment.TickCount64;
            while (Environment.TickCount64 - t0 < seconds * 1000)
            {
                Thread.Sleep(200);
                var u = sim.Upper?.GetSnapshot();
                if (u.HasValue) { int q = u.Value.Stats.QamOrderCurrent; if (q > 0) { minQ = Math.Min(minQ, q); maxQ = Math.Max(maxQ, q); } }
            }
            var up = sim.Upper!.GetSnapshot(); var lo = sim.Lower!.GetSnapshot();
            long sent = up.Stats.FramesSent, retx = up.Stats.RetransmitCount;
            double rate = sent > 0 ? (double)retx / sent : 0;
            Log($"[{label}] U发帧={sent} U重传={retx} 重传率={rate:P2} | L收帧={lo.Stats.FramesReceived} " +
                $"重连 U={up.Stats.ReconnectCount} L={lo.Stats.ReconnectCount} | U.QAM=[{minQ}..{maxQ}] 库SNR L={lo.Stats.SnrDb:F1}dB " +
                $"| 交付BER={lo.Prbs.DeliveredBer:E1}");
        }
        catch (Exception ex) { Log($"[{label}] 异常: {ex.Message}"); }
        finally { sim.Stop(); }
    }

    private static void DiagFileSeq(Action<string> Log, string label, bool chEnabled, double snr, int count, int size)
    {
        var ch = new ChannelConfig { Enabled = chEnabled, AwgnEnabled = chEnabled, SnrDb = snr };
        var sim = new LoopbackSimulator(ch, RoleMode.File, AtcpConfig.Default());
        try
        {
            sim.Start();
            if (!WaitConnected(sim, 10000)) { Log($"[file {label}] 未建链"); return; }
            for (int k = 0; k < count; k++)
            {
                var data = new byte[size];
                for (int i = 0; i < size; i++) data[i] = (byte)(i * (k + 3) + k * 5 + 1);
                sim.Upper!.SendFile(data, $"seq{k}.bin");
                bool done = false;
                long t0 = Environment.TickCount64;
                while (Environment.TickCount64 - t0 < 40000)
                {
                    Thread.Sleep(100);
                    if (sim.Lower!.GetFileSnapshot().RxCompletedCount >= k + 1) { done = true; break; }
                }
                var f = sim.Lower!.GetFileSnapshot();
                var us = sim.Upper!.GetSnapshot();
                Log($"[file {label} #{k}] {(done ? "完成" : "超时")} 已完成数={f.RxCompletedCount} name={f.RxName} " +
                    $"{f.RxTotal}字节 完整性={(f.RxVerified ? "一致✓" : "不一致✗")} | U发帧累计={us.Stats.FramesSent} " +
                    $"U重传累计={us.Stats.RetransmitCount} U.QAM={us.Stats.QamOrderCurrent} 重连 U={us.Stats.ReconnectCount}");
            }
        }
        catch (Exception ex) { Log($"[file {label}] 异常: {ex.Message}"); }
        finally { sim.Stop(); }
    }

    /// <summary>单次文件传输(自定义信道), 跟踪 QAM 阶数波动/切换次数与重传率(检验抗振荡)。</summary>
    private static void DiagFileChan(Action<string> Log, string label, ChannelConfig ch, int size)
    {
        var sim = new LoopbackSimulator(ch, RoleMode.File, AtcpConfig.Default());
        try
        {
            sim.Start();
            if (!WaitConnected(sim, 10000)) { Log($"[filechan {label}] 未建链"); return; }
            var data = new byte[size];
            for (int i = 0; i < size; i++) data[i] = (byte)(i * 7 + 13);
            sim.Upper!.SendFile(data, "chan.bin");
            int minQ = 9999, maxQ = 0, flips = 0, lastQ = -1;
            bool done = false; long t0 = Environment.TickCount64;
            while (Environment.TickCount64 - t0 < 60000)
            {
                Thread.Sleep(100);
                int q = sim.Upper!.GetSnapshot().Stats.QamOrderCurrent;
                if (q > 0) { minQ = Math.Min(minQ, q); maxQ = Math.Max(maxQ, q); if (lastQ > 0 && q != lastQ) flips++; lastQ = q; }
                if (sim.Lower!.GetFileSnapshot().RxCompletedCount >= 1) { done = true; break; }
            }
            var us = sim.Upper!.GetSnapshot();
            var f = sim.Lower!.GetFileSnapshot();
            double rate = us.Stats.FramesSent > 0 ? (double)us.Stats.RetransmitCount / us.Stats.FramesSent : 0;
            Log($"[filechan {label}] {(done ? "完成" : "超时")} {f.RxTotal}字节 完整性={(f.RxVerified ? "一致✓" : "不一致✗")} | " +
                $"U发帧={us.Stats.FramesSent} 重传={us.Stats.RetransmitCount} 重传率={rate:P2} " +
                $"U.QAM=[{minQ}..{maxQ}] 阶数切换={flips}次 库SNR={sim.Lower!.GetSnapshot().Stats.SnrDb:F1}dB 用时={(Environment.TickCount64 - t0) / 1000.0:F1}s");
        }
        catch (Exception ex) { Log($"[filechan {label}] 异常: {ex.Message}"); }
        finally { sim.Stop(); }
    }

    private static void DiagStress(Action<string> Log, string label, double snr, int seconds)
    {
        var ch = new ChannelConfig { Enabled = true, AwgnEnabled = true, SnrDb = snr };
        var sim = new LoopbackSimulator(ch, RoleMode.Stress, AtcpConfig.Default());
        try
        {
            sim.Start();
            if (!WaitConnected(sim, 10000)) { Log($"[stress {label}] 未建链"); return; }
            long t0 = Environment.TickCount64;
            long prevRx = 0; int stalls = 0;
            while (Environment.TickCount64 - t0 < seconds * 1000)
            {
                Thread.Sleep(5000);
                var u = sim.Upper!.GetSnapshot(); var l = sim.Lower!.GetSnapshot();
                long rx = u.Stats.FramesReceived + l.Stats.FramesReceived;
                long retx = u.Stats.RetransmitCount + l.Stats.RetransmitCount;
                long reconn = u.Stats.ReconnectCount + l.Stats.ReconnectCount;
                bool flowing = rx > prevRx; if (!flowing) stalls++;
                Log($"[stress {label}] +{(Environment.TickCount64 - t0) / 1000}s 收帧={rx} 重传={retx} 重连={reconn} " +
                    $"U.state={u.State} L.state={l.State} 数据流动={(flowing ? "是" : "否")}");
                prevRx = rx;
            }
            var uf = sim.Upper!.GetSnapshot(); var lf = sim.Lower!.GetSnapshot();
            long fsent = uf.Stats.FramesSent + lf.Stats.FramesSent;
            long fretx = uf.Stats.RetransmitCount + lf.Stats.RetransmitCount;
            Log($"[stress {label}] 汇总({seconds}s): 发帧={fsent} 重传={fretx} 重传率={(fsent > 0 ? (double)fretx / fsent : 0):P2} " +
                $"重连={uf.Stats.ReconnectCount + lf.Stats.ReconnectCount} 停滞采样={stalls}");
        }
        catch (Exception ex) { Log($"[stress {label}] 异常: {ex.Message}"); }
        finally { sim.Stop(); }
    }

    private static void DiagReconnect(Action<string> Log)
    {
        var ch = new ChannelConfig { Enabled = true, AwgnEnabled = true, SnrDb = 40 };
        var sim = new LoopbackSimulator(ch, RoleMode.Stress, AtcpConfig.Default());
        try
        {
            sim.Start();
            if (!WaitConnected(sim, 10000)) { Log("[reconnect] 未建链"); return; }
            Thread.Sleep(5000);
            long f1 = (sim.Lower?.GetSnapshot().Stats.FramesReceived ?? 0) + (sim.Upper?.GetSnapshot().Stats.FramesReceived ?? 0);
            Log($"[reconnect] 阶段1(40dB,5s): 总收帧={f1} 重连 U={sim.Upper?.GetSnapshot().Stats.ReconnectCount} L={sim.Lower?.GetSnapshot().Stats.ReconnectCount}");

            // 制造链路完全中断(blackout, 与 C 端 test_link_robustness 断链场景一致) 12s
            sim.Channel.Blackout = true;
            Thread.Sleep(12000);
            Log($"[reconnect] 阶段2(blackout,12s): U.state={sim.Upper?.GetSnapshot().State} L.state={sim.Lower?.GetSnapshot().State} " +
                $"重连 U={sim.Upper?.GetSnapshot().Stats.ReconnectCount} L={sim.Lower?.GetSnapshot().Stats.ReconnectCount}");
            long f2 = (sim.Lower?.GetSnapshot().Stats.FramesReceived ?? 0) + (sim.Upper?.GetSnapshot().Stats.FramesReceived ?? 0);

            // 恢复链路 20s, 看是否重建链且数据恢复
            sim.Channel.Blackout = false;
            Thread.Sleep(20000);
            var us = sim.Upper!.GetSnapshot(); var ls = sim.Lower!.GetSnapshot();
            long f3 = us.Stats.FramesReceived + ls.Stats.FramesReceived;
            Log($"[reconnect] 阶段3(恢复,20s): U.state={us.State} L.state={ls.State} 总收帧={f3}(中断时={f2}) " +
                $"重连 U={us.Stats.ReconnectCount} L={ls.Stats.ReconnectCount} | 数据是否恢复={(f3 > f2 + 5 ? "是✓" : "否✗")}");
        }
        catch (Exception ex) { Log($"[reconnect] 异常: {ex.Message}"); }
        finally { sim.Stop(); }
    }
}
