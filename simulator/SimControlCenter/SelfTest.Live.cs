using System.Collections.Concurrent;
using System.IO;
using SimCommon;

namespace SimControlCenter;

public static partial class SelfTest
{
    /// <summary>同一会话内混合收发、切换流量、暂停、取消和失败隔离。</summary>
    public static bool RunLiveTest()
    {
        using var log = new StreamWriter(Path.Combine(AppContext.BaseDirectory, "livetest.log"), false)
            { AutoFlush = true };
        string dir = Path.Combine(AppContext.BaseDirectory, "received", $"live-{Guid.NewGuid():N}");
        var received = new ConcurrentQueue<TextReceipt>();
        using var sim = new LoopbackSimulator(new ChannelConfig { Enabled = false },
            RoleMode.Text, AtcpConfig.Default(), saveDir: dir)
        {
            SampleClockStepMs = 10, TickMs = 1, TextReceived = received.Enqueue,
            Logger = line => { lock (log) log.WriteLine(line); }
        };

        void WaitFor(Func<bool> done, string operation)
        {
            long until = Environment.TickCount64 + 15000;
            while (!done())
            {
                if (sim.Error != null) throw new InvalidOperationException(sim.Error);
                if (Environment.TickCount64 > until) throw new TimeoutException(operation);
                Thread.Sleep(5);
            }
            lock (log) log.WriteLine($"通过 · {operation}");
        }

        static TransferTicket Queue(SimulatorOutbox port, byte[] bytes, string name)
        {
            if (port.TrySendFile(bytes, name, out var t) != FileQueueResult.Queued || t == null)
                throw new InvalidOperationException($"未入队 {name}");
            return t;
        }

        static void CheckSaved(TransferTicket t, byte[] bytes)
        {
            var p = t.Progress;
            if (p.Stage != TransferStage.Completed || p.Total != bytes.Length || p.Received != bytes.Length ||
                p.Submitted != bytes.Length || !File.ReadAllBytes(p.SavedPath).AsSpan().SequenceEqual(bytes))
                throw new InvalidDataException($"未正确交付 {t.Name} {p}");
        }

        try
        {
            sim.Channel.Blackout = true;
            sim.Start();
            var initial = Queue(sim.Downlink, [], "握手期间.bin");
            var discarded = Queue(sim.Downlink, [1], "不应发送.bin");
            if (!discarded.Cancel() || sim.Downlink.WaitingCount != 1)
                throw new InvalidOperationException("撤销排队项未释放容量");
            sim.Channel.Blackout = false;
            WaitFor(() => initial.Progress.Finished, "启动时排队，连接后发送空文件");
            CheckSaved(initial, []);
            var up = sim.Upper!;
            var low = sim.Lower!;
            uint session = up.GetSnapshot().Diagnostics.SessionId;
            WaitFor(() => received.Any(x => x.IsEcho), "自动回显");

            sim.SetTraffic(RoleMode.Prbs, 8184);
            WaitFor(() => low.GetSnapshot().Prbs.BitsChecked >= 8184 * 8, "在线切到 8192 B 满长提交");
            sim.SetTraffic(RoleMode.Stress, 56);
            WaitFor(() => up.GetSnapshot().Prbs.FramesReceived >= 2, "双向 PRBS 和变长在途帧");

            var large = Queue(sim.Downlink, new byte[128 * 1024], "cancel.bin");
            WaitFor(() => large.Progress.Received > 0, "压测期间开始传文件");
            string partial = Directory.EnumerateFiles(dir, "*.part").Single();
            if (!large.SetPaused(true)) throw new InvalidOperationException("无法暂停");
            long paused = large.Progress.Submitted;
            const string message = "中文回显 🎧 / PR / FD";
            string boundary = new('x', SimulatorOutbox.MaxTextBytes);
            if (!sim.Downlink.TrySendText(message) || !sim.Uplink.TrySendText(boundary) ||
                sim.Uplink.TrySendText(boundary + "x") || sim.Uplink.TrySendText(" "))
                throw new InvalidOperationException("文本长度或入队处理异常");
            WaitFor(() => received.Contains(new TextReceipt('U', message, true)) &&
                          received.Contains(new TextReceipt('L', boundary, true)), "暂停期间双向 UTF-8 回显");
            if (large.Progress.Submitted != paused || !large.SetPaused(false))
                throw new InvalidOperationException("暂停期间发送偏移改变或恢复失败");
            WaitFor(() => large.Progress.Submitted > paused, "恢复分块");
            string gonePath = Path.Combine(dir, "gone.txt");
            File.WriteAllText(gonePath, "queued");
            if (sim.Downlink.TrySendFile(gonePath, out var gone) != FileQueueResult.Queued || gone == null)
                throw new InvalidOperationException("磁盘文件排队失败");
            File.Delete(gonePath);

            var bytes = new byte[8193];
            new Random(812).NextBytes(bytes);
            var next = Queue(sim.Downlink, bytes, "next.bin");
            var back = Queue(sim.Uplink, bytes, "next.bin");
            if (!large.Cancel()) throw new InvalidOperationException("取消失败");
            sim.SetTraffic(RoleMode.Interactive, 2040);
            WaitFor(() => large.Progress.Finished, "对端确认取消");
            if (large.Progress.Stage != TransferStage.Cancelled || File.Exists(partial))
                throw new InvalidDataException("取消结束后仍有临时文件");
            WaitFor(() => next.Progress.Finished && back.Progress.Finished, "取消当前文件，跳过已消失的源文件，双向完成");
            CheckSaved(next, bytes);
            CheckSaved(back, bytes);
            low.FileSaveDir = next.Progress.SavedPath; // 用普通文件模拟无法创建的目录
            var rejected = Queue(sim.Downlink, bytes, "no-output.bin");
            var reverse = Queue(sim.Uplink, [1, 2, 3], "reverse.bin");
            WaitFor(() => rejected.Progress.Finished && reverse.Progress.Finished, "接收目录不可用时保留反向传输");
            low.FileSaveDir = dir;
            if (rejected.Progress.Stage != TransferStage.Failed || rejected.Progress.Error.Length == 0)
                throw new InvalidDataException("写盘失败未反馈给对应任务");
            CheckSaved(reverse, [1, 2, 3]);
            var recovered = Queue(sim.Downlink, [4], "retry.bin");
            WaitFor(() => recovered.Progress.Finished, "目录恢复后继续同方向发送");
            CheckSaved(recovered, [4]);
            string longName = new string('文', 155) + "🎧超长文件名.bin";
            var extended = Queue(sim.Downlink, [5], longName);
            var duplicate = Queue(sim.Downlink, [6], longName);
            WaitFor(() => duplicate.Progress.Finished, "超长文件名截断时保留扩展名，同名接收自动编号");
            CheckSaved(extended, [5]);
            CheckSaved(duplicate, [6]);
            if (!extended.Progress.SavedPath.EndsWith("文.bin") || !duplicate.Progress.SavedPath.EndsWith("文 (2).bin"))
                throw new InvalidDataException("长文件名或同名文件的保存路径异常");
            var u = up.GetSnapshot();
            var d = low.GetSnapshot();
            if (large.Progress.Stage != TransferStage.Cancelled || gone.Progress.Stage != TransferStage.Failed ||
                File.Exists(Path.Combine(dir, "recv_L_cancel.bin")) || File.Exists(Path.Combine(dir, "recv_L_不应发送.bin")) ||
                Directory.EnumerateFiles(dir, "*.part").Any() || session == 0 ||
                u.Diagnostics.SessionId != session || d.Diagnostics.SessionId != session ||
                u.Prbs.BitErrors + d.Prbs.BitErrors + u.Prbs.SeqGaps + d.Prbs.SeqGaps != 0)
                throw new InvalidDataException("取消、失败、会话或 PRBS 校验异常");

            var active = Queue(sim.Uplink, new byte[128 * 1024], "stop.bin");
            var waiting = Queue(sim.Uplink, [2], "waiting.bin");
            WaitFor(() => active.Progress.Received > 0, "停止前已部分接收");
            sim.Stop();
            if (active.Progress.Stage != TransferStage.Interrupted || waiting.Progress.Stage != TransferStage.Cancelled ||
                sim.Uplink.TrySendText(message) || Directory.EnumerateFiles(dir, "*.part").Any())
                throw new InvalidDataException("停止后未收尾");
            log.WriteLine("同会话混合业务和停止清理通过");
            return true;
        }
        catch (Exception ex) { lock (log) log.WriteLine(ex); return false; }
    }
}
