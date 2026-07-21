/*
 * SelfTest.cs - 无头编排自检（与 MainViewModel 相同路径）
 *
 * 在本进程内启动 MiddlewareEngine（信道模型），并把上/下位机作为独立子进程启动，
 * 通过遥测 JSON 文件读取其指标。用于验证 GUI 控制中心所用的“进程隔离 + 文件 IPC”
 * 编排路径。结果写入 selftest.log。命令行：SimControlCenter.exe --selftest
 */

using System.Diagnostics;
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

        Log("=== SelfTest: 中间件进程内 + 上/下位机子进程 (PRBS + AWGN 20dB) ===");

        string upTelem = Path.Combine(dir, "upper.telemetry.json");
        string lowTelem = Path.Combine(dir, "lower.telemetry.json");
        TryDel(upTelem); TryDel(lowTelem);

        var channel = new ChannelConfig { SnrDb = 20, AwgnEnabled = true };
        var mid = new MiddlewareEngine(channel) { Logger = Log };
        Process? pUp = null, pLow = null;

        try
        {
            mid.Start();
            pLow = Launch("SimLower", lowTelem, Log);
            pUp = Launch("SimUpper", upTelem, Log);

            // 先在高 SNR 下等待建链
            channel.SnrDb = 40;
            for (int w = 0; w < 75; w++)
            {
                Thread.Sleep(200);
                var d = RoleTelemetryDto.TryReadFromFile(lowTelem);
                if (d != null && d.State == "Connected") break;
            }
            Log("--- 建链完成，开始 SNR 扫描（不同信噪比性能测试）---");

            double[] snrs = { 40, 30, 22, 16, 12 };
            foreach (var snr in snrs)
            {
                channel.SnrDb = snr;
                var d0 = RoleTelemetryDto.TryReadFromFile(lowTelem);
                long f0 = d0?.PrbsFramesReceived ?? 0, r0 = d0?.RetransmitCount ?? 0;
                long e0 = d0?.PrbsBitErrors ?? 0, b0 = d0?.PrbsBitsChecked ?? 0;
                for (int t = 0; t < 20; t++) Thread.Sleep(200); // 4s 驻留
                var d1 = RoleTelemetryDto.TryReadFromFile(lowTelem);
                var m = mid.GetSnapshot();
                long df = (d1?.PrbsFramesReceived ?? 0) - f0, dr = (d1?.RetransmitCount ?? 0) - r0;
                long dbe = (d1?.PrbsBitErrors ?? 0) - e0, dbc = (d1?.PrbsBitsChecked ?? 0) - b0;
                double ber = dbc > 0 ? (double)dbe / dbc : 0.0;
                bool alive = (pUp != null && !pUp.HasExited) && (pLow != null && !pLow.HasExited);
                Log($"SWEEP 施加SNR={snr:F0}dB: state={d1?.State} 收帧+{df} 重传+{dr} " +
                    $"交付BER={ber:E1} 库SNR={d1?.SnrDb:F1}dB applSNR={m.DlAppliedSnrDb:F1}dB alive={alive}");
            }
        }
        catch (Exception ex) { Log($"EXCEPTION: {ex}"); }
        finally
        {
            try { if (pUp != null && !pUp.HasExited) pUp.Kill(true); } catch { }
            try { if (pLow != null && !pLow.HasExited) pLow.Kill(true); } catch { }
            try { mid.Stop(); } catch { }
            Log("=== SelfTest 结束 ===");
        }
    }

    private static Process Launch(string project, string telem, Action<string> log)
    {
        string baseDir = AppContext.BaseDirectory;
        string config = baseDir.Contains(@"\Release\", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
        string exe = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..",
            project, "bin", config, "net9.0", project + ".exe"));

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        psi.ArgumentList.Add("127.0.0.1");
        psi.ArgumentList.Add("--prbs");
        psi.ArgumentList.Add($"--telemetry={telem}");

        var p = new Process { StartInfo = psi };
        p.OutputDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) log($"[{project}] {e.Data}"); };
        p.Start();
        p.BeginOutputReadLine();
        log($"[{project}] PID {p.Id} exe={exe}");
        return p;
    }

    private static void TryDel(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }
}
