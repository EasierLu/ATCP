/*
 * SimUpper — ATCP 上位机 (PC 端) 模拟器（控制台薄壳）
 *
 * 现基于 SimCommon.UpperEngine 实现，逻辑复用引擎。
 * 通过 TCP 中间件与下位机通信，替代真实声卡 I/O。
 *
 * 用法：
 *   SimUpper [host] [--prbs | --stress]
 *     host      中间件地址（默认 127.0.0.1）
 *     --prbs    启用 PRBS 性能测试模式（单向下行）
 *     --stress  启用双向压力测试模式（上下位机同时发送 PRBS，双向各自统计 BER）
 *
 *   1. 先启动 SimMiddleware
 *   2. 启动 SimUpper 和 SimLower（顺序无关）
 *   3. 确保 atcp.dll 在可执行文件目录或 PATH 中
 */

using System.Text;
using SimCommon;

Console.OutputEncoding = Encoding.UTF8;
DualWriter.Init("upper");

Console.WriteLine("╔══════════════════════════════════════════╗");
Console.WriteLine("║    ATCP Upper Computer Simulator (PC)    ║");
Console.WriteLine("╚══════════════════════════════════════════╝");
Console.WriteLine();

string host = "127.0.0.1";
bool prbs = false, stress = false;
string? telemetryPath = null;
foreach (var a in args)
{
    if (a == "--prbs") prbs = true;
    else if (a == "--stress") stress = true;
    else if (a.StartsWith("--telemetry=")) telemetryPath = a.Substring("--telemetry=".Length);
    else if (!a.StartsWith("--")) host = a;
}

RoleMode mode = stress ? RoleMode.Stress : (prbs ? RoleMode.Prbs : RoleMode.Text);
string modeName = stress ? "压力测试(双向)" : (prbs ? "PRBS 性能测试" : "文本回显");
Console.WriteLine($"[Upper] 中间件地址: {host}，模式: {modeName}");

var config = AtcpConfig.Default();
var lib = new AtcpLib("atcp");
using var engine = new UpperEngine(lib, config, mode, host);
engine.Logger = Console.WriteLine;

try
{
    engine.Start();
}
catch (Exception ex)
{
    Console.WriteLine($"[Upper] ✗ 启动失败: {ex.Message}");
    return 1;
}

bool running = true;
Console.CancelKeyPress += (_, e) => { e.Cancel = true; running = false; };
Console.WriteLine("[Upper] 主循环启动 (Ctrl+C 退出)...\n");

var lastStats = DateTime.UtcNow;
var lastTelem = DateTime.UtcNow;
while (running)
{
    var s = engine.GetSnapshot();

    if (telemetryPath != null && (DateTime.UtcNow - lastTelem).TotalMilliseconds >= 400)
    {
        RoleTelemetryDto.From(s).WriteToFile(telemetryPath);
        lastTelem = DateTime.UtcNow;
    }

    if ((DateTime.UtcNow - lastStats).TotalSeconds >= 10)
    {
        Console.WriteLine($"[Upper] 状态={s.State} 质量={s.LinkQuality} 发送={s.AppSent} 接收={s.AppReceived} " +
                          $"SNR={s.Stats.SnrDb:F1}dB 吞吐={s.GoodputBps / 1000.0:F1}kbps " +
                          $"重传={s.Stats.RetransmitCount} RxRMS={s.RxRms:F3}");
        if (s.PrbsMode)
        {
            var p = s.Prbs;
            Console.WriteLine($"[Upper] PRBS: 发送={p.FramesSent} 收帧={p.FramesReceived} 缺口={p.SeqGaps} " +
                              $"误比特={p.BitErrors}/{p.BitsChecked} 交付BER={p.DeliveredBer:E2}");
        }
        lastStats = DateTime.UtcNow;
    }
    Thread.Sleep(50);
}

Console.WriteLine("\n[Upper] 断开连接...");
engine.Stop();

var final = engine.GetSnapshot();
Console.WriteLine($"[Upper] 已退出。总计发送 {final.AppSent} 条，接收 {final.AppReceived} 条。");
return 0;
