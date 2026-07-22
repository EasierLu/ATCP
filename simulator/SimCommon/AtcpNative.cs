/*
 * AtcpNative.cs - ATCP C 库 P/Invoke 绑定
 * 提供 C# 调用 ATCP 动态库 (atcp.dll) 的接口
 */

using System.Runtime.InteropServices;

namespace SimCommon;

/* ================================================================
 * 委托类型 — 匹配 atcp_platform_t 中的函数指针签名
 * ================================================================ */

/// <summary>写音频采样到输出设备 (Speaker/DAC)</summary>
/// <param name="samples">交错格式浮点采样数据指针</param>
/// <param name="nSamples">每通道采样数</param>
/// <param name="nChannels">通道数 (下行=2, 上行=1)</param>
/// <param name="userData">用户自定义数据指针</param>
/// <returns>实际写入的每通道采样数，负值表示错误</returns>
[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
public delegate int AudioWriteFunc(IntPtr samples, int nSamples, int nChannels, IntPtr userData);

/// <summary>从输入设备 (Mic/ADC) 读取音频采样</summary>
[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
public delegate int AudioReadFunc(IntPtr samples, int nSamples, int nChannels, IntPtr userData);

/// <summary>获取当前系统时间 (毫秒)</summary>
[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
public delegate uint GetTimeMsFunc(IntPtr userData);

/* ================================================================
 * 结构体 — 匹配 C 侧的内存布局
 * ================================================================ */

/// <summary>平台抽象接口 (对应 atcp_platform_t)</summary>
[StructLayout(LayoutKind.Sequential)]
public struct AtcpPlatform
{
    public IntPtr audio_write;   // AudioWriteFunc 的函数指针
    public IntPtr audio_read;    // AudioReadFunc 的函数指针
    public IntPtr get_time_ms;   // GetTimeMsFunc 的函数指针
    public IntPtr user_data;     // 用户自定义数据
}

/// <summary>
/// 统计信息 (对应 C 侧 atcp_stats_t，见 types.h)。
///
/// 重要：此结构体的字段顺序与数量必须与 C 侧 atcp_stats_t 完全一致。
/// 旧版本缺少 SnrEma / RttMsAvg 等字段，导致 atcp_get_stats 按值返回时
/// 字段错位，且 C 侧写入 56 字节而托管仅分配 28 字节造成越界。此处补齐全部字段。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct AtcpStats
{
    public float Ber;                  // 误码率(库估计值，非逐比特测量)
    public float SnrDb;                // 瞬时信噪比 (dB)
    public float SnrEma;               // SNR 指数移动平均
    public float ThroughputBps;        // 有效吞吐率 (bps)
    public float RttMsAvg;             // 平均往返时延 (ms)
    public uint FramesSent;
    public uint FramesReceived;
    public uint RetransmitCount;
    public uint AckMissCount;
    public uint ConsecutiveCrcFail;    // 连续 CRC 失败计数
    public uint ReconnectCount;        // 重连次数
    public uint LinkUptimeMs;          // 连接持续时间 (ms)
    public int QamOrderCurrent;        // 当前使用的调制阶数
    public int LinkQualityScore;       // 链路质量评分 (0-100)
}

/// <summary>
/// 协议配置 (对应 C 侧 atcp_config_t，见 config.h)。
/// 字段顺序/类型必须与 C 结构体完全一致，通过 ref 传给 atcp_create。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct AtcpConfig
{
    /* OFDM 参数 */
    public int NFft;              // FFT 点数，默认 512
    public int CpLen;             // 循环前缀长度，默认 32
    public int SubLow;            // 最低可用子载波索引，默认 2
    public int SubHigh;           // 最高可用子载波索引，默认 200

    /* 训练序列 */
    public int NTrain;            // 训练符号数，默认 2
    public uint TrainSeed;        // 训练序列 PRNG 种子，默认 42

    /* 前导/尾导 */
    public int LeadIn;            // 前导静音采样数，默认 1024
    public int LeadOut;           // 尾导静音采样数，默认 1024

    /* 发射 */
    public float Amplitude;       // 发射幅度，默认 0.85

    /* 纠错编码 */
    public int RsNsym;            // RS 校验符号数，默认 48

    /* 调制 */
    public int QamOrder;          // QAM 阶数，默认 16

    /* 采样率 */
    public int SampleRate;        // 采样率(Hz)，默认 44100

    /* 均衡 / 导频 */
    public int WindowSize;        // 信道均衡窗口大小，默认 4
    public int PilotInterval;     // 导频插入间隔(子载波数)，默认 10

    /* ACK / 重传 */
    public int AckTimeoutMs;      // ACK 超时(ms)，默认 500
    public int MaxAckMiss;        // 最大连续 ACK 丢失次数，默认 3
    public int AckRepeat;         // ACK 帧重复发送次数，默认 2

    /* 心跳 */
    public int HeartbeatIntervalMs;  // 心跳发送间隔(ms)，默认 3000
    public int HeartbeatTimeoutMs;   // 心跳超时(ms)，默认 10000

    /* 自动重连 */
    public int ReconnectMaxAttempts; // 最大重连次数，默认 5
    public int ReconnectBackoffMs;   // 重连退避基数(ms)，默认 2000

    /* 自适应调制 */
    public int AdaptiveModulation;   // 是否启用自适应调制，默认 1
    public float SnrMarginDb;        // SNR 余量(dB)，默认 3.0

    /// <summary>返回与 C 侧 atcp_config_default() 一致的默认配置。</summary>
    public static AtcpConfig Default() => new AtcpConfig
    {
        NFft = 512,
        CpLen = 32,
        SubLow = 2,
        SubHigh = 200,
        NTrain = 2,
        TrainSeed = 42,
        LeadIn = 1024,
        LeadOut = 1024,
        Amplitude = 0.85f,
        RsNsym = 48,
        QamOrder = 16,
        SampleRate = 44100,
        WindowSize = 4,
        PilotInterval = 10,
        AckTimeoutMs = 500,
        MaxAckMiss = 3,
        AckRepeat = 2,
        HeartbeatIntervalMs = 3000,
        HeartbeatTimeoutMs = 10000,
        ReconnectMaxAttempts = 5,
        ReconnectBackoffMs = 2000,
        AdaptiveModulation = 1,
        SnrMarginDb = 3.0f,
    };
}

/* ================================================================
 * 枚举 — 匹配 C 侧定义
 * ================================================================ */

/// <summary>连接状态 (对应 atcp_state_t)</summary>
public enum AtcpState
{
    Idle = 0,
    Connecting = 1,
    Connected = 2,
    Disconnecting = 3,
    Disconnected = 4,
    Reconnecting = 5,
}

/// <summary>状态/错误码 (对应 atcp_status_t)</summary>
public enum AtcpStatus
{
    Ok = 0,
    ErrInvalidParam = -1,
    ErrNoMemory = -2,
    ErrTimeout = -3,
    ErrCrcFail = -4,
    ErrRsDecodeFail = -5,
    ErrSyncFail = -6,
    ErrHandshakeFail = -7,
    ErrDisconnected = -8,
    ErrBusy = -9,
    ErrBufferFull = -10,
    ErrBufferEmpty = -11,
    ErrNotConnected = -12,
    ErrQualityLow = -13,
}

/* ================================================================
 * P/Invoke 导入 — ATCP 公开 API
 * ================================================================ */

public static class AtcpNative
{
    /// <summary>
    /// ATCP 动态库名称。
    /// 运行时需确保 atcp.dll 在可执行文件旁或系统 PATH 中。
    /// </summary>
    private const string DllName = "atcp";

    /* --- 生命周期 --- */

    /// <summary>创建 ATCP 实例</summary>
    /// <param name="config">配置指针 (IntPtr.Zero = 使用默认配置)</param>
    /// <param name="platform">平台回调接口</param>
    /// <returns>实例指针，失败返回 IntPtr.Zero</returns>
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr atcp_create(IntPtr config, ref AtcpPlatform platform);

    /// <summary>创建 ATCP 实例（使用自定义配置）。映射到同一个 C 导出 atcp_create。</summary>
    [DllImport(DllName, EntryPoint = "atcp_create", CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr atcp_create_cfg(ref AtcpConfig config, ref AtcpPlatform platform);

    /// <summary>销毁实例并释放所有资源</summary>
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void atcp_destroy(IntPtr inst);

    /* --- 连接管理 --- */

    /// <summary>发起连接 (主动端)</summary>
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int atcp_connect(IntPtr inst);

    /// <summary>等待连接 (被动端)</summary>
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int atcp_accept(IntPtr inst);

    /// <summary>断开连接</summary>
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int atcp_disconnect(IntPtr inst);

    /* --- 数据传输 --- */

    /// <summary>发送数据</summary>
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int atcp_send(IntPtr inst, byte[] data, nuint len);

    /// <summary>接收数据</summary>
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int atcp_recv(IntPtr inst, byte[] buf, nuint bufLen, out nuint received);

    /* --- 主循环 --- */

    /// <summary>事件驱动 tick，建议 10-15ms 周期调用</summary>
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int atcp_tick(IntPtr inst);

    /* --- 状态查询 --- */

    /// <summary>获取当前连接状态</summary>
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern AtcpState atcp_get_state(IntPtr inst);

    /// <summary>获取统计信息</summary>
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern AtcpStats atcp_get_stats(IntPtr inst);

    /// <summary>获取音频缓冲区大小（float 个数），平台层 audio_read 返回值不应超过此值</summary>
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int atcp_get_audio_buf_size(IntPtr inst);

    /// <summary>获取链路质量评分 (0-100)</summary>
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int atcp_get_link_quality(IntPtr inst);

    /// <summary>重置实例到 IDLE 状态（不销毁，可重新连接）</summary>
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int atcp_reset(IntPtr inst);
}
