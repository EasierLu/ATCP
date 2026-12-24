/*
 * LoopbackSimulator.cs - 进程内环回仿真编排器（合并后的单一仿真核心）
 *
 * 在“一个进程、一个线程”内同时运行上位机(atcp.dll)与下位机(atcp2.dll 隔离副本)两个 ATCP 实例，
 * 经共享 InMemoryChannel 直接在内存中互联（不使用任何 socket / 子进程 / 文件 IPC）。
 *
 * 为什么可行：ATCP 库为“单实例/单进程”设计（共享 FFT 工作区 等进程级可变状态）。
 *   - 通过加载“不同文件名的 DLL 副本”(atcp.dll / atcp2.dll)，Windows 视为不同模块 →
 *     各自拥有独立全局数据段，等效于进程隔离，但仍在同一进程内，便于统一编排与遥测。
 *   - 共享 FFT 工作区 非线程安全，故两个实例的 create/tick/destroy 全部在同一后台线程顺序执行。
 */

using System;
using System.IO;
using System.Threading;

namespace SimCommon;

/// <summary>进程内环回仿真：单线程驱动上/下位机两实例 + 共享内存信道。</summary>
public sealed class LoopbackSimulator : IDisposable
{
    /// <summary>共享内存信道（承载物理层损伤，GUI 可实时调参）。</summary>
    public InMemoryChannel Channel { get; }

    private readonly AtcpConfig _config;
    private readonly int _prbsOrder;
    private sealed record Traffic(RoleMode Mode, int Payload);
    private volatile Traffic _traffic;
    private readonly string _saveDir;

    private AtcpLib? _libUpper, _libLower;
    private Thread? _thread;
    private volatile bool _running;

    /// <summary>驱动间隔（ms）。较小值提高吞吐/降低时延，代价是更高 CPU 占用。</summary>
    public int TickMs { get; set; } = 8;

    /// <summary>每轮推进的虚拟音频毫秒数，0 为不限速的逻辑回环。</summary>
    public int SampleClockStepMs { get; init; }

    /// <summary>连续时钟模式的固定偏差，下位机相对上位机，范围 ±200 ppm。</summary>
    public int ClockOffsetPpm { get; init; }
    public int PrbsPayloadBytes => _traffic.Payload;
    public RoleMode Mode => _traffic.Mode;
    public SimulatorOutbox Downlink { get; } = new(trackReceipts: true);
    public SimulatorOutbox Uplink { get; } = new(trackReceipts: true);
    public Action<TextReceipt>? TextReceived { get; init; }
    public int SampleRate => _config.SampleRate;
    public int CarrierCount => _config.SubHigh - _config.SubLow + 1;

    public Action<string>? Logger { get; set; }

    /// <summary>上位机引擎（就绪后非空）。</summary>
    public UpperEngine? Upper { get; private set; }
    /// <summary>下位机引擎（就绪后非空）。</summary>
    public LowerEngine? Lower { get; private set; }
    /// <summary>两实例是否已创建并进入 tick 循环。</summary>
    public volatile bool Ready;
    /// <summary>启动/运行期间的错误信息（null 表示无）。</summary>
    public string? Error { get; private set; }

    public LoopbackSimulator(ChannelConfig channel, RoleMode mode, AtcpConfig config,
        int prbsOrder = 15, int prbsPayload = 64, string? saveDir = null)
    {
        Channel = new InMemoryChannel(channel);
        _config = config;
        channel.SampleRate = config.SampleRate;
        // 仿真链路可恢复：加快断链检测与重连收敛, 避免指数退避膨胀导致恢复缓慢/停滞。
        if (_config.HeartbeatTimeoutMs <= 0 || _config.HeartbeatTimeoutMs > 4000) _config.HeartbeatTimeoutMs = 4000;
        if (_config.HeartbeatIntervalMs <= 0 || _config.HeartbeatIntervalMs > 1000) _config.HeartbeatIntervalMs = 1000;
        _config.ReconnectBackoffMs = 500;
        _config.ReconnectMaxAttempts = 1000;   // 仿真中持续重试直至信道恢复
        _prbsOrder = prbsOrder;
        if (prbsPayload > 8184) throw new ArgumentOutOfRangeException(nameof(prbsPayload));
        _traffic = new(mode, Math.Max(16, prbsPayload));
        _saveDir = saveDir ?? Path.Combine(AppContext.BaseDirectory, "received");
    }

    private void Log(string m) => (Logger ?? Console.WriteLine).Invoke(m);

    /// <summary>在下一对 tick 前同时切换两端的后台流量，保留连接、在途记录和文件队列。</summary>
    public void SetTraffic(RoleMode mode, int prbsPayload)
    {
        if (prbsPayload is < 16 or > 8184) throw new ArgumentOutOfRangeException(nameof(prbsPayload));
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        _traffic = new(mode, prbsPayload);
    }

    /// <summary>启动仿真（立即返回；实例在后台线程内创建，就绪后 Ready=true）。</summary>
    public void Start()
    {
        if (_running) return;
        if (_thread?.IsAlive == true) throw new InvalidOperationException("模拟器仍在停止。");
        if (SampleClockStepMs is < 0 or > 100 || TickMs < 0) throw new ArgumentOutOfRangeException();
        if (SampleClockStepMs == 0 && ClockOffsetPpm != 0)
            throw new InvalidOperationException("固定时钟偏差需要启用连续采样。");
        Channel.Reset(ClockOffsetPpm);
        Downlink.Open();
        Uplink.Open();
        _running = true;
        Error = null;
        _thread = new Thread(RunLoop) { IsBackground = true, Name = "LoopbackSim" };
        _thread.Start();
    }

    private void RunLoop()
    {
        UpperEngine? up = null;
        LowerEngine? low = null;
        try
        {
            // 上位机用 atcp.dll；下位机用独立副本 atcp2.dll（隔离全局状态）
            _libUpper = new AtcpLib(Path.Combine(AppContext.BaseDirectory, "atcp.dll"));
            string atcp2 = AtcpLib.EnsureIsolatedCopy("atcp.dll", "atcp2.dll");
            _libLower = new AtcpLib(atcp2);
            Log($"[Sim] 已加载原生库: 上位机=atcp.dll, 下位机={Path.GetFileName(atcp2)}（隔离副本）");

            var traffic = _traffic;
            up = new UpperEngine(_libUpper, _config, traffic.Mode, Channel, _prbsOrder, traffic.Payload)
            {
                Logger = Logger, FileSaveDir = _saveDir, Outbox = Downlink,
                PeerOutbox = Uplink, TextReceived = TextReceived
            };
            low = new LowerEngine(_libLower, _config, traffic.Mode, Channel, _prbsOrder, traffic.Payload)
            {
                Logger = Logger, FileSaveDir = _saveDir, Outbox = Uplink,
                PeerOutbox = Downlink, TextReceived = TextReceived
            };

            // create/tick/destroy 必须同线程：在本线程内 Prepare 两实例
            Channel.BeginStep(SampleClockStepMs, _config.SampleRate);
            up.Prepare();
            low.Prepare();
            Channel.EndStep();
            Upper = up; Lower = low;
            Ready = true;
            Log("[Sim] 上/下位机进程内实例已就绪，内存信道已连通（无 socket）。");

            while (_running)
            {
                traffic = _traffic;
                up.SetTraffic(traffic.Mode, traffic.Payload);
                low.SetTraffic(traffic.Mode, traffic.Payload);
                Channel.BeginStep(SampleClockStepMs, _config.SampleRate);
                up.TickOnce();   // 上位机：写下行、读上行
                low.TickOnce();  // 下位机：读下行、写上行 → 天然形成 1-tick 流水
                Channel.EndStep();
                Thread.Sleep(TickMs);
            }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            Log($"[Sim] 运行异常: {ex.Message}");
        }
        finally
        {
            _running = false;
            Ready = false;
            try { up?.Stop(); } catch { /* ignore */ }
            try { low?.Stop(); } catch { /* ignore */ }
            Downlink.Close();
            Uplink.Close();
            Upper = null; Lower = null;
            try { _libUpper?.Dispose(); } catch { /* ignore */ }
            try { _libLower?.Dispose(); } catch { /* ignore */ }
            _libUpper = null; _libLower = null;
            Log("[Sim] 仿真已停止。");
        }
    }

    /// <summary>停止仿真（阻塞等待后台线程收尾，含实例销毁与库卸载）。</summary>
    public void Stop()
    {
        _running = false;
        var worker = _thread;
        if (worker == Thread.CurrentThread) return;
        worker?.Join();
        _thread = null;
    }

    public void Dispose()
    {
        Stop();
        GC.SuppressFinalize(this);
    }
}
