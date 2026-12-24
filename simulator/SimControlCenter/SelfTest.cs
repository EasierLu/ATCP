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

public static partial class SelfTest
{
    public static bool Run(TimeSpan duration)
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
                if (sim.Error != null) throw new InvalidOperationException(sim.Error);
                var low = sim.Lower?.GetSnapshot();
                if (low is { State: AtcpState.Connected }) { connected = true; break; }
            }
            if (!connected) throw new TimeoutException("未建链");
            Log("--- 建链完成，开始 SNR 扫描 ---");

            double[] snrs = { 40, 30, 22, 16, 12 };
            foreach (var snr in snrs)
            {
                channel.SnrDb = snr;
                var d0 = sim.Lower?.GetSnapshot();
                long f0 = d0?.Prbs.FramesReceived ?? 0;
                long r0 = sim.Upper?.GetSnapshot().Stats.RetransmitCount ?? 0;
                long e0 = d0?.Prbs.BitErrors ?? 0, b0 = d0?.Prbs.BitsChecked ?? 0;

                Thread.Sleep(duration / snrs.Length);

                var d1 = sim.Lower?.GetSnapshot();
                var u1 = sim.Upper?.GetSnapshot();
                var m = sim.Channel.GetSnapshot();
                long df = (d1?.Prbs.FramesReceived ?? 0) - f0, dr = (u1?.Stats.RetransmitCount ?? 0) - r0;
                long dbe = (d1?.Prbs.BitErrors ?? 0) - e0, dbc = (d1?.Prbs.BitsChecked ?? 0) - b0;
                double ber = dbc > 0 ? (double)dbe / dbc : double.NaN;
                Log($"SWEEP 施加SNR={snr:F0}dB: state={d1?.State} 收帧+{df} 重传+{dr} " +
                    $"交付BER={ber:E1} 库SNR={d1?.Stats.SnrDb:F1}dB applSNR={m.DlAppliedSnrDb:F1}dB qam={u1?.Stats.QamOrderCurrent}");
                if (sim.Error != null || dbe != 0 || (snr >= 22 && (df <= 0 || dbc <= 0)))
                    throw new InvalidDataException($"SNR {snr} dB 下仿真异常、内容错误或未交付");
            }
            return true;
        }
        catch (Exception ex) { Log($"EXCEPTION: {ex}"); return false; }
        finally
        {
            try { sim.Stop(); } catch { }
            Log("=== SelfTest 结束 ===");
        }
    }

    /// <summary>在 WPF 调度线程上无窗口运行布局、启停、采样时钟和扫描命令。</summary>
    public static bool RunUiTest()
    {
        using var log = new StreamWriter(Path.Combine(AppContext.BaseDirectory, "uitest.log"), false)
            { AutoFlush = true };
        var dispatcher = System.Windows.Application.Current.Dispatcher;
        MainWindow? window = null;
        MainViewModel vm = null!;
        void WaitFor(Func<bool> predicate, string step)
        {
            long until = Environment.TickCount64 + 12000;
            while (!dispatcher.Invoke(predicate))
            {
                if (Environment.TickCount64 > until) throw new TimeoutException(step);
                Thread.Sleep(25);
            }
            log.WriteLine(step);
        }
        try
        {
            dispatcher.Invoke(() =>
            {
                window = new MainWindow();
                vm = (MainViewModel)window.DataContext;
                var root = (System.Windows.FrameworkElement)window.Content;
                foreach (var size in new[] { new System.Windows.Size(930, 610), new System.Windows.Size(1260, 780) })
                {
                    for (int i = 0; i < window.MainTabs.Items.Count; i++)
                    {
                        window.MainTabs.SelectedIndex = i;
                        root.Measure(size);
                        root.Arrange(new System.Windows.Rect(size));
                        root.UpdateLayout();
                        if (window.MainTabs.ActualHeight <= 0 || window.MainTabs.ActualWidth > size.Width + 1)
                            throw new InvalidOperationException($"标签页 {i} 布局无效");
                    }
                }
                window.MainTabs.SelectedIndex = 2;
                vm.ModeIsPrbs = true;
                vm.SampleClock = true;
                vm.SelectedQamOrder = 1024;
                vm.SelectedCarriers = 204;
                vm.PrbsPayloadBytes = 2040;
                vm.ClockOffsetPpm = -100;
                vm.AdcBits = 12;
                vm.AdcGain = 4;
                vm.AdaptiveRate = false;
                vm.SnrDb = 42;
                vm.StartCommand.Execute(null);
            });
            WaitFor(() => vm.Metrics.UpperConnected && vm.Metrics.LowerConnected, "双端已连接");
            dispatcher.Invoke(() =>
            {
                vm.SweepStartDb = 40;
                vm.SweepStopDb = 42;
                vm.SweepStepDb = 2;
                vm.SweepDwellSec = 0.8;
                vm.RunSweepCommand.Execute(null);
            });
            WaitFor(() => !vm.IsSweeping, "完成两档扫描");
            dispatcher.Invoke(() =>
            {
                if (vm.SweepResults.Count != 2 || !vm.ExportCsvCommand.CanExecute(null))
                    throw new InvalidOperationException("扫描结果缺失");
                foreach (var row in vm.SweepResults)
                {
                    log.WriteLine(row);
                    if (row.ElapsedMs < 800 || !row.SampleClock || row.QamOrder != 1024 ||
                        row.LowerPpm != -100 || row.Carriers != 204 || row.SampleRate != 44100 ||
                        row.PayloadBytes != 2040 || row.PayloadKbps <= 0 || row.AdcBits != 12 ||
                        row.AdcGain != 4 || row.ClippedSamples != 0 ||
                        !(row.GoodputKbps > 0 && row.GoodputKbps < 80) || row.DeliveredBer != 0)
                        throw new InvalidOperationException("时钟、调制阶数、吞吐量或误码统计异常");
                }
                vm.RunSweepCommand.Execute(null);
                vm.StopSweepCommand.Execute(null);
            });
            WaitFor(() => !vm.IsSweeping && vm.SweepResults.Count == 0, "取消扫描不发布不完整的行");
            dispatcher.Invoke(() => vm.StopCommand.Execute(null));
            WaitFor(() => !vm.IsRunning && vm.StartCommand.CanExecute(null), "后台停止完成");
            return true;
        }
        catch (Exception ex) { log.WriteLine(ex); return false; }
        finally { dispatcher.Invoke(() => window?.Close()); }
    }

    private static void CheckPrbsParser()
    {
        var p = new PrbsTester(15, 512);
        byte[] first = p.BuildFrame();
        p.Feed(first, first.Length);
        p.Feed(p.BuildFrame(), 197);
        p.DiscardPartial();
        byte[] next = p.BuildFrame();
        p.Feed([0x50, 1, 2, 3, 4], 5);
        foreach (byte b in next) p.Feed([b], 1);
        p.Feed(next, next.Length);
        byte[] damaged = p.BuildFrame();
        damaged[^1] ^= 0x81;
        p.Feed(damaged, damaged.Length);
        var stats = p.Snapshot();
        if (stats.FramesReceived != 4 || stats.SeqGaps != 1 || stats.RepeatedOrLate != 1 ||
            stats.BitErrors != 2 || stats.BitsChecked != 4 * 512 * 8)
            throw new InvalidDataException($"PRBS 跨会话、重复或误码计数错误 {stats}");
    }

    private static void CheckResampling(int ppm)
    {
        const int n = 44100;
        var channel = new InMemoryChannel(new ChannelConfig { Enabled = false });
        var src = new float[n * 2];
        for (int i = 0; i < n; i++)
        {
            src[2 * i] = (float)Math.Sin(0.274 * i);
            src[2 * i + 1] = -src[2 * i];
        }
        var whole = new float[n + 10];
        var split = new float[n + 10];
        channel.Reset(ppm);
        channel.WriteFromUpper(src, n);
        int count = channel.ReadToLower(whole, whole.Length);
        int expected = (int)(((long)n * (1_000_000 + ppm) + 999_999) / 1_000_000);
        if (count != expected) throw new InvalidDataException("重采样输出长度异常");
        channel.Reset(ppm);
        var small = new float[18];
        for (int pos = 0; pos < n;)
        {
            int len = Math.Min(n - pos, 1 + pos % 9);
            Array.Copy(src, 2 * pos, small, 0, len * 2);
            channel.WriteFromUpper(small, len);
            pos += len;
        }
        if (channel.ReadToLower(split, split.Length) != count || !split.AsSpan().SequenceEqual(whole))
            throw new InvalidDataException("时钟偏差分块不一致");
    }

    private static void CheckClocks(TextWriter log)
    {
        foreach (int ppm in new[] { -200, 200 })
        {
            CheckResampling(ppm);
            foreach (var (carriers, order, rate) in new[]
            {
                (227, 512, 44100), (204, 1024, 44100), (199, 4096, 44100),
                (199, 4, 48000), (204, 1024, 96000), (199, 4, 192000), (199, 4096, 192000)
            })
            {
                var cfg = AtcpConfig.Default();
                cfg.SampleRate = rate;
                cfg.AdaptiveModulation = 0;
                cfg.SubHigh = cfg.SubLow + carriers - 1;
                cfg.QamOrder = order;
                cfg.MaxQamOrder = Math.Max(cfg.MaxQamOrder, order);
                using var sim = new LoopbackSimulator(new ChannelConfig { SnrDb = 45 },
                    RoleMode.Stress, cfg, prbsPayload: 2040)
                {
                    TickMs = 0, SampleClockStepMs = 10, ClockOffsetPpm = ppm, Logger = _ => { }
                };
                sim.Start();
                if (!WaitConnected(sim, 10000)) throw new TimeoutException(sim.Error ?? "时钟测试未建链");
                long deadline = Environment.TickCount64 + 10000;
                while (sim.Upper!.GetSnapshot().Prbs.FramesReceived < 16 ||
                       sim.Lower!.GetSnapshot().Prbs.FramesReceived < 16)
                {
                    if (Environment.TickCount64 >= deadline) throw new TimeoutException(sim.Error ?? "时钟测试未交付");
                    Thread.Sleep(5);
                }
                CheckDelivery(sim, true);
                var u = sim.Upper.GetSnapshot();
                var l = sim.Lower!.GetSnapshot();
                log.WriteLine($"{rate} Hz，{carriers} 子载波 {order}-QAM，设置 {ppm} ppm，接收估算 " +
                    $"{u.Diagnostics.ClockOffsetPpm:F1}/{l.Diagnostics.ClockOffsetPpm:F1} ppm，" +
                    $"重传 {u.Stats.RetransmitCount}/{l.Stats.RetransmitCount}");
                if (Math.Abs(u.Diagnostics.ClockOffsetPpm - ppm) > 12 ||
                    Math.Abs(l.Diagnostics.ClockOffsetPpm + ppm) > 12 ||
                    u.Stats.ReconnectCount + l.Stats.ReconnectCount != 0 ||
                    u.Diagnostics.LastDataOrder != order || l.Diagnostics.LastDataOrder != order ||
                    u.Diagnostics.InstanceBytes <= l.Diagnostics.InstanceBytes || u.Diagnostics.PiggybackAcks + l.Diagnostics.PiggybackAcks == 0)
                    throw new InvalidDataException("调制阶数、时钟估算、上行单声道或会话异常");
            }
        }
    }

    /// <summary>跨块历史、分配量、连续采样与 AFT1 边界。</summary>
    public static bool RunChannelTest()
    {
        using var sw = new StreamWriter(Path.Combine(AppContext.BaseDirectory, "channeltest.log"), false)
            { AutoFlush = true };
        try
        {
            CheckPrbsParser();
            CheckClocks(sw);
            var adc = new InMemoryChannel(new ChannelConfig { AdcBits = 8, AdcGain = 2, AwgnEnabled = false });
            float[] pairs = [1, -1, -1, 1, 1f / 512, -1f / 512, -1f / 512, 1f / 512];
            float[] codes = new float[4];
            adc.WriteFromUpper(pairs, 4);
            if (adc.ReadToLower(codes, 4) != 4 || !codes.AsSpan().SequenceEqual(
                    new float[] { 127f / 128, -1, 1f / 128, -1f / 128 }) ||
                adc.GetSnapshot().DlClippedSamples != 2 || adc.GetSnapshot().UlClippedSamples != 0)
                throw new InvalidDataException("ADC 正负饱和、半量化步长或削波统计错误");
            adc.Reset();
            if (adc.GetSnapshot().DlClippedSamples != 0) throw new InvalidDataException("ADC 削波计数未重置");
            sw.WriteLine("ADC 量化边界、削波统计和重置通过");
            var input = new float[3264];
            var rng = new Random(31);
            for (int i = 0; i < input.Length; i++) input[i] = (float)(rng.NextDouble() * 0.3 - 0.15);
            foreach (int factor in new[] { 1, 2, 4 })
            {
                var cfg = new ChannelConfig();
                cfg.ApplyPreset(ChannelPreset.Harsh);
                cfg.JitterEnabled = cfg.PhaseNoiseEnabled = cfg.MultipathEnabled = true;
                cfg.OversampleFactor = factor;
                var whole = new ChannelModel(cfg, 121).Process(input, input.Length);
                var split = new ChannelModel(cfg, 121);
                for (int pos = 0, k = 0; pos < input.Length; k++)
                {
                    int n = Math.Min(input.Length - pos, 1 + k % 9);
                    var block = split.Process(input[pos..(pos + n)], n);
                    if (!whole.AsSpan(pos, n).SequenceEqual(block))
                        throw new InvalidDataException($"分块结果不一致，过采样 {factor}，位置 {pos}");
                    pos += n;
                }
                sw.WriteLine($"{factor} 倍过采样，1 至 9 采样分块与整块一致");
            }
            foreach (bool enabled in new[] { false, true })
            {
                var channel = new InMemoryChannel(new ChannelConfig { Enabled = enabled });
                var interleaved = new float[2 * input.Length];
                var output = new float[input.Length];
                for (int i = 0; i < input.Length; i++)
                {
                    interleaved[i * 2] = input[i];
                    interleaved[i * 2 + 1] = -input[i];
                }
                void Roundtrip()
                {
                    channel.WriteFromUpper(interleaved, input.Length);
                    if (channel.ReadToLower(output, output.Length) != output.Length)
                        throw new InvalidDataException("FIFO 样本丢失");
                }
                Roundtrip();
                float[] reference = (float[])output.Clone();
                channel.Reset();
                Roundtrip();
                if (!reference.AsSpan().SequenceEqual(output))
                    throw new InvalidDataException("重启后带噪输出不可复现");
                for (int i = 0; i < 10; i++) Roundtrip();
                long start = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 100; i++) Roundtrip();
                long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
                sw.WriteLine($"模型 {enabled}，100 轮 3264 采样的信道分配 {allocated} 字节");
                if (allocated > 1024) throw new InvalidOperationException("信道热路径发生重复分配");
                for (int i = 0; i < 100; i++) channel.WriteFromUpper(interleaved, input.Length);
                if (channel.GetSnapshot().DlDroppedSamples != 100 * input.Length - (1 << 18))
                    throw new InvalidOperationException("FIFO 丢样计数不符");
            }
            using var tx = new FileTxState();
            using var rx = new FileRxState();
            tx.Begin("空.bin", []);
            var empty = tx.NextChunk(1024)!;
            tx.Begin("data.bin", [1, 2, 3]);
            var good = tx.NextChunk(1024)!;
            var bad = (byte[])good.Clone();
            bad[^1] ^= 1;
            byte[] combined = [.. empty, .. bad, .. good];
            rx.Feed(combined, combined.Length);
            if (rx.CompletedCount != 3 || !rx.Verified || rx.Payload is not [1, 2, 3])
                throw new InvalidDataException("连续文件解析错误");
            foreach (byte b in bad) rx.Feed([b], 1);
            if (rx.Verified || rx.Payload != null) throw new InvalidDataException("错误摘要被接受");
            try
            {
                rx.Feed(new byte[10], 10);
                throw new InvalidOperationException("畸形文件头未拒绝");
            }
            catch (InvalidDataException) { }
            if (rx.Active) throw new InvalidDataException("错误文件头仍占用解析器");

            using var sim = new LoopbackSimulator(new ChannelConfig { Enabled = false },
                RoleMode.Stress, AtcpConfig.Default(), prbsPayload: 512) { TickMs = 0, SampleClockStepMs = 10 };
            sim.Start();
            if (!WaitConnected(sim, 10000)) throw new TimeoutException(sim.Error ?? "连续时钟未建链");
            long deadline = Environment.TickCount64 + 15000;
            while (sim.Upper!.GetSnapshot().Prbs.FramesReceived < 10 ||
                   sim.Lower!.GetSnapshot().Prbs.FramesReceived < 10)
            {
                if (Environment.TickCount64 >= deadline)
                    throw new TimeoutException($"连续时钟双向交付超时 {sim.Upper?.GetSnapshot()} {sim.Lower?.GetSnapshot()}");
                Thread.Sleep(10);
            }
            CheckDelivery(sim, true);
            var sample = sim.Upper.GetSnapshot();
            if (sample.TimeMs < 500 || !(sample.GoodputBps > 0 && sample.GoodputBps <= 65000))
                throw new InvalidDataException($"虚拟采样时钟计量异常 {sample.TimeMs} ms {sample.GoodputBps} bps");
            var diag = sample.Diagnostics;
            if (diag.ProtocolVersion != AtcpNative.ProtocolVersion || diag.SessionId == 0 || diag.InstanceBytes < 8192 || diag.DataSamples == 0 ||
                sim.Channel.GetSnapshot().BackpressureWrites == 0)
                throw new InvalidDataException("诊断接口或采样限速失效");
            sw.WriteLine($"连续时钟双向 PRBS 通过，v{diag.ProtocolVersion}，实例 {diag.InstanceBytes} 字节");
            return true;
        }
        catch (Exception ex) { sw.WriteLine(ex); return false; }
    }

    /// <summary>双向文件及断线后的会话隔离。--filetest 失败时返回非零退出码。</summary>
    public static bool RunFileTest(int sizeBytes = 8192)
    {
        string logPath = Path.Combine(AppContext.BaseDirectory, "filetest.log");
        using var sw = new StreamWriter(logPath, false) { AutoFlush = true };
        void Log(string m) { lock (sw) sw.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {m}"); }

        var channel = new ChannelConfig { SnrDb = 40, AwgnEnabled = true };
        string root = Path.Combine(AppContext.BaseDirectory, "received", $"test-{Guid.NewGuid():N}");
        using var sim = new LoopbackSimulator(channel, RoleMode.File, AtcpConfig.Default(), saveDir: root)
            { Logger = Log };
        void WaitFor(Func<bool> condition, int timeoutMs, string failure)
        {
            long deadline = Environment.TickCount64 + timeoutMs;
            while (!condition())
            {
                if (sim.Error != null) throw new InvalidOperationException(sim.Error);
                if (Environment.TickCount64 >= deadline) throw new TimeoutException(failure);
                Thread.Sleep(20);
            }
        }

        void Verify(RoleEngine receiver, string name, byte[] expected)
        {
            var rx = receiver.GetFileSnapshot();
            if (!rx.RxComplete || !rx.RxVerified || rx.RxName != name ||
                !File.Exists(rx.RxSavedPath) || !File.ReadAllBytes(rx.RxSavedPath).AsSpan().SequenceEqual(expected))
                throw new InvalidDataException($"文件校验失败 {name}");
            Log($"[{receiver.Role}] {name} 已落盘并逐字节校验通过，{expected.Length} 字节");
        }

        try
        {
            sim.Start();
            if (!WaitConnected(sim, 10000)) throw new TimeoutException(sim.Error ?? "双端未建链");
            var upper = sim.Upper!;
            var lower = sim.Lower!;
            var up2low = new byte[sizeBytes];
            var low2up = new byte[sizeBytes];
            for (int i = 0; i < sizeBytes; i++) { up2low[i] = (byte)(i * 31 + 7); low2up[i] = (byte)(i * 17 + 3); }

            upper.SendFile(up2low, "up2low.bin");
            lower.SendFile(low2up, "low2up.bin");
            WaitFor(() => lower.GetFileSnapshot().RxComplete && upper.GetFileSnapshot().RxComplete,
                    60000, "双向传输超时");
            Verify(lower, "up2low.bin", up2low);
            Verify(upper, "low2up.bin", low2up);

            // 先让一个磁盘文件进入接收端，再连续提交八项，避免依赖线程调度时机。
            string dir = lower.FileSaveDir;
            string prefix = $"fifo-{Guid.NewGuid():N}";
            string source = Path.Combine(dir, $"{prefix}.bin");
            byte[] streamed = new byte[128 * 1024 + 17];
            new Random(71).NextBytes(streamed);
            File.WriteAllBytes(source, streamed);
            int startCount = lower.GetFileSnapshot().RxCompletedCount;
            if (upper.TrySendFile(source) != FileQueueResult.Queued)
                throw new InvalidDataException("磁盘文件未入队");
            WaitFor(() => lower.GetFileSnapshot() is { RxActive: true, RxReceived: > 0 },
                    10000, "流式发送没有启动");
            for (int i = 0; i < RoleEngine.FileQueueLimit; i++)
            {
                var data = Enumerable.Repeat((byte)i, i * 31).ToArray();
                var result = upper.TrySendFile(data, $"{prefix}-{i}.bin");
                if (result != FileQueueResult.Queued) throw new InvalidDataException($"文件 {i} 未入队");
                Array.Fill(data, (byte)0xff);
            }
            if (upper.TrySendFile([], "overflow.bin") != FileQueueResult.Full)
                throw new InvalidDataException("队列满未返回 Full");
            WaitFor(() => lower.GetFileSnapshot().RxCompletedCount == startCount + 1 + RoleEngine.FileQueueLimit,
                    60000, "多文件排队超时");
            if (lower.GetFileSnapshot().RxName != $"{prefix}-{RoleEngine.FileQueueLimit - 1}.bin" ||
                !File.ReadAllBytes(Path.Combine(dir, $"recv_L_{prefix}.bin")).AsSpan().SequenceEqual(streamed))
                throw new InvalidDataException("磁盘文件内容或队列顺序错误");
            for (int i = 0; i < RoleEngine.FileQueueLimit; i++)
            {
                var saved = File.ReadAllBytes(Path.Combine(dir, $"recv_L_{prefix}-{i}.bin"));
                if (saved.Length != i * 31 || saved.Any(b => b != (byte)i))
                    throw new InvalidDataException($"排队文件 {i} 内容错误");
            }
            upper.SendFile([42], $"{prefix}-0.bin");
            WaitFor(() => lower.GetFileSnapshot().RxCompletedCount == startCount + 2 + RoleEngine.FileQueueLimit,
                    10000, "同名文件超时");
            Verify(lower, $"{prefix}-0.bin", [42]);
            if (new FileInfo(Path.Combine(dir, $"recv_L_{prefix}-0.bin")).Length != 0)
                throw new InvalidDataException("同名文件覆盖了已有文件");
            Log("流式文件、FIFO、队满拒绝、空文件和同名保存通过");

            // 中断时两端的取块位置不同。新连接必须从新文件头开始。
            string interrupted = $"interrupted-{Guid.NewGuid():N}.bin";
            if (sim.Downlink.TrySendFile(new byte[128 * 1024], interrupted, out var partial) != FileQueueResult.Queued)
                throw new InvalidDataException("中断测试文件未入队");
            WaitFor(() => lower.GetFileSnapshot() is { RxActive: true, RxReceived: >= 8192 },
                    10000, "未观察到部分文件");
            var next = new byte[32 * 1024];
            new Random(42).NextBytes(next);
            if (sim.Downlink.TrySendFile(next, "after-reconnect.bin", out var queued) != FileQueueResult.Queued)
                throw new InvalidDataException("等待重连的文件未入队");
            sim.Channel.Blackout = true;
            WaitFor(() => upper.GetSnapshot().State != AtcpState.Connected &&
                          lower.GetSnapshot().State != AtcpState.Connected, 10000, "中断未被检测");
            if (partial?.Progress.Stage != TransferStage.Interrupted || queued?.Progress.Stage != TransferStage.Queued ||
                upper.GetFileSnapshot().TxActive || lower.GetFileSnapshot().RxActive)
                throw new InvalidDataException("中断时未正确隔离在途文件与排队文件");
            sim.Channel.Blackout = false;
            if (!WaitConnected(sim, 15000)) throw new TimeoutException("中断后未重新建链");
            WaitFor(() => lower.GetFileSnapshot() is { RxComplete: true, RxName: "after-reconnect.bin" },
                    30000, "重连后文件未完成");
            if (queued.Progress.Stage != TransferStage.Completed)
                throw new InvalidDataException("排队文件缺少接收校验结果");
            Verify(lower, "after-reconnect.bin", next);
            if (File.Exists(Path.Combine(lower.FileSaveDir, $"recv_L_{interrupted}")))
                throw new InvalidDataException("中断文件被保存");
            if (Directory.EnumerateFiles(dir, ".aft-*.part").Any())
                throw new InvalidDataException("仍有未清理的接收临时文件");
            Log("断线会话隔离通过");
            return true;
        }
        catch (Exception ex)
        {
            Log($"文件自检失败 {ex}");
            return false;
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

    private static void CheckDelivery(LoopbackSimulator sim, bool bidirectional)
    {
        if (sim.Error != null) throw new InvalidOperationException(sim.Error);
        var channel = sim.Channel.GetSnapshot();
        if (channel.DlDroppedSamples != 0 || channel.UlDroppedSamples != 0)
            throw new InvalidDataException("信道 FIFO 溢出");
        CheckRole(sim.Lower!.GetSnapshot());
        if (bidirectional) CheckRole(sim.Upper!.GetSnapshot());

        static void CheckRole(RoleSnapshot s)
        {
            if (s.State != AtcpState.Connected || s.Prbs.BitsChecked == 0 ||
                s.Prbs.BitErrors != 0 || s.Prbs.SeqGaps != 0 || s.Prbs.RepeatedOrLate != 0 ||
                s.AppReceived != s.Prbs.FramesReceived || s.AppSent != s.Prbs.FramesSent)
                throw new InvalidDataException($"[{s.Role}] 断线、未交付、内容错误或序号不连续");
        }
    }

    private static void CheckFile(FileTransferSnapshot snapshot, byte[] expected)
    {
        if (!snapshot.RxVerified || !snapshot.RxComplete || !File.Exists(snapshot.RxSavedPath) ||
            !File.ReadAllBytes(snapshot.RxSavedPath).AsSpan().SequenceEqual(expected))
            throw new InvalidDataException($"文件未正确交付 {snapshot.RxName}");
    }

    private static void DiagLink(Action<string> Log, string label, bool chEnabled, double snr, int seconds)
    {
        var ch = new ChannelConfig { Enabled = chEnabled, AwgnEnabled = chEnabled, SnrDb = snr };
        var sim = new LoopbackSimulator(ch, RoleMode.Prbs, AtcpConfig.Default());
        try
        {
            sim.Start();
            if (!WaitConnected(sim, 10000)) throw new TimeoutException(sim.Error ?? "未建链");
            int minQ = 9999, maxQ = 0;
            long t0 = Environment.TickCount64;
            while (Environment.TickCount64 - t0 < seconds * 1000)
            {
                Thread.Sleep(200);
                var u = sim.Upper?.GetSnapshot();
                if (u.HasValue) { int q = u.Value.Stats.QamOrderCurrent; if (q > 0) { minQ = Math.Min(minQ, q); maxQ = Math.Max(maxQ, q); } }
            }
            CheckDelivery(sim, false);
            var up = sim.Upper!.GetSnapshot(); var lo = sim.Lower!.GetSnapshot();
            long sent = up.Stats.FramesSent, retx = up.Stats.RetransmitCount;
            double rate = sent > 0 ? (double)retx / sent : 0;
            Log($"[{label}] U发帧={sent} U重传={retx} 重传率={rate:P2} | L收帧={lo.Stats.FramesReceived} " +
                $"重连 U={up.Stats.ReconnectCount} L={lo.Stats.ReconnectCount} | U.QAM=[{minQ}..{maxQ}] 库SNR L={lo.Stats.SnrDb:F1}dB " +
                $"| 交付BER={lo.Prbs.DeliveredBer:E1}");
        }
        catch (Exception ex) { Log($"[{label}] 异常: {ex.Message}"); throw; }
        finally { sim.Stop(); }
    }

    private static void DiagFileSeq(Action<string> Log, string label, bool chEnabled, double snr, int count, int size)
    {
        var ch = new ChannelConfig { Enabled = chEnabled, AwgnEnabled = chEnabled, SnrDb = snr };
        var sim = new LoopbackSimulator(ch, RoleMode.File, AtcpConfig.Default());
        try
        {
            sim.Start();
            if (!WaitConnected(sim, 10000)) throw new TimeoutException(sim.Error ?? "未建链");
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
                if (!done) throw new TimeoutException(label);
                CheckFile(f, data);
                var us = sim.Upper!.GetSnapshot();
                Log($"[file {label} #{k}] {(done ? "完成" : "超时")} 已完成数={f.RxCompletedCount} name={f.RxName} " +
                    $"{f.RxTotal}字节 完整性={(f.RxVerified ? "一致✓" : "不一致✗")} | U发帧累计={us.Stats.FramesSent} " +
                    $"U重传累计={us.Stats.RetransmitCount} U.QAM={us.Stats.QamOrderCurrent} 重连 U={us.Stats.ReconnectCount}");
            }
        }
        catch (Exception ex) { Log($"[file {label}] 异常: {ex.Message}"); throw; }
        finally { sim.Stop(); }
    }

    /// <summary>单次文件传输(自定义信道), 跟踪 QAM 阶数波动/切换次数与重传率(检验抗振荡)。</summary>
    private static void DiagFileChan(Action<string> Log, string label, ChannelConfig ch, int size)
    {
        var sim = new LoopbackSimulator(ch, RoleMode.File, AtcpConfig.Default());
        try
        {
            sim.Start();
            if (!WaitConnected(sim, 10000)) throw new TimeoutException(sim.Error ?? "未建链");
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
            if (!done) throw new TimeoutException(label);
            CheckFile(f, data);
            double rate = us.Stats.FramesSent > 0 ? (double)us.Stats.RetransmitCount / us.Stats.FramesSent : 0;
            Log($"[filechan {label}] {(done ? "完成" : "超时")} {f.RxTotal}字节 完整性={(f.RxVerified ? "一致✓" : "不一致✗")} | " +
                $"U发帧={us.Stats.FramesSent} 重传={us.Stats.RetransmitCount} 重传率={rate:P2} " +
                $"U.QAM=[{minQ}..{maxQ}] 阶数切换={flips}次 库SNR={sim.Lower!.GetSnapshot().Stats.SnrDb:F1}dB 用时={(Environment.TickCount64 - t0) / 1000.0:F1}s");
        }
        catch (Exception ex) { Log($"[filechan {label}] 异常: {ex.Message}"); throw; }
        finally { sim.Stop(); }
    }

    private static void DiagStress(Action<string> Log, string label, double snr, int seconds)
    {
        var ch = new ChannelConfig { Enabled = true, AwgnEnabled = true, SnrDb = snr };
        var sim = new LoopbackSimulator(ch, RoleMode.Stress, AtcpConfig.Default());
        try
        {
            sim.Start();
            if (!WaitConnected(sim, 10000)) throw new TimeoutException(sim.Error ?? "未建链");
            long t0 = Environment.TickCount64;
            long up = 0, low = 0, lastUp = t0, lastLow = t0, longest = 0;
            while (Environment.TickCount64 - t0 < seconds * 1000)
            {
                Thread.Sleep(100);
                long t = Environment.TickCount64;
                var u = sim.Upper!.GetSnapshot(); var l = sim.Lower!.GetSnapshot();
                longest = Math.Max(longest, Math.Max(t - lastUp, t - lastLow));
                if (u.Prbs.FramesReceived > up) lastUp = t;
                if (l.Prbs.FramesReceived > low) lastLow = t;
                up = u.Prbs.FramesReceived;
                low = l.Prbs.FramesReceived;
                if (sim.Error != null || longest > 5000) throw new TimeoutException("双向压力测试停滞");
            }
            CheckDelivery(sim, true);
            var uf = sim.Upper!.GetSnapshot(); var lf = sim.Lower!.GetSnapshot();
            long fsent = uf.Stats.FramesSent + lf.Stats.FramesSent;
            long fretx = uf.Stats.RetransmitCount + lf.Stats.RetransmitCount;
            Log($"[stress {label}] 汇总({seconds}s): 发帧={fsent} 重传={fretx} 重传率={(fsent > 0 ? (double)fretx / fsent : 0):P2} " +
                $"重连={uf.Stats.ReconnectCount + lf.Stats.ReconnectCount} 最长交付间隔上界={longest}ms 调度间隔最大={sim.Channel.GetSnapshot().MaxTickGapMs}ms");
        }
        catch (Exception ex) { Log($"[stress {label}] 异常: {ex.Message}"); throw; }
        finally { sim.Stop(); }
    }

    private static void DiagReconnect(Action<string> Log)
    {
        var ch = new ChannelConfig { Enabled = true, AwgnEnabled = true, SnrDb = 40 };
        var sim = new LoopbackSimulator(ch, RoleMode.Stress, AtcpConfig.Default());
        try
        {
            sim.Start();
            if (!WaitConnected(sim, 10000)) throw new TimeoutException(sim.Error ?? "未建链");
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
            if (sim.Error != null || f1 <= 0 || f3 <= f2 + 5 ||
                us.State != AtcpState.Connected || ls.State != AtcpState.Connected ||
                us.Stats.ReconnectCount + ls.Stats.ReconnectCount == 0 ||
                us.Prbs.BitErrors != 0 || ls.Prbs.BitErrors != 0)
                throw new InvalidDataException("重连后数据未恢复或交付出错");
            Log($"[reconnect] 阶段3(恢复,20s): U.state={us.State} L.state={ls.State} 总收帧={f3}(中断时={f2}) " +
                $"重连 U={us.Stats.ReconnectCount} L={ls.Stats.ReconnectCount} | 数据是否恢复={(f3 > f2 + 5 ? "是✓" : "否✗")}");
        }
        catch (Exception ex) { Log($"[reconnect] 异常: {ex.Message}"); throw; }
        finally { sim.Stop(); }
    }
}
