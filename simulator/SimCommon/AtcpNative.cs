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
/// <param name="nChannels">tx_channels 指定的交错声道数 (1 或 2)</param>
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

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
public delegate IntPtr AtcpAllocateFunc(nuint bytes, IntPtr userData);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
public delegate void AtcpDeallocateFunc(IntPtr memory, IntPtr userData);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
public delegate void AtcpLogFunc(AtcpStatus status, IntPtr message, IntPtr userData);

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
    public IntPtr allocate;      // AtcpAllocateFunc，和 deallocate 配对
    public IntPtr deallocate;
    public IntPtr log;
}

/// <summary>与 atcp_stats_t 按字段顺序、类型及大小对齐。</summary>
[StructLayout(LayoutKind.Sequential)]
public struct AtcpStats
{
    public float SnrDb;                // 瞬时信噪比 (dB)
    public float SnrEma;               // SNR 指数移动平均
    public float ThroughputBps;        // 有效吞吐率 (bps)
    public float RttMsAvg;             // 平均往返时延 (ms)
    public uint FramesSent;
    public uint FramesReceived;
    public uint RetransmitCount;
    public uint AckMissCount;
    public uint ConsecutiveDataFailures;
    public uint ReconnectCount;        // 重连次数
    public uint LinkUptimeMs;          // 连接持续时间 (ms)
    public int QamOrderCurrent;        // 当前使用的调制阶数
    public int LinkQualityScore;       // 链路质量评分 (0-100)
}

/// <summary>与 atcp_diagnostics_t 对齐。</summary>
[StructLayout(LayoutKind.Sequential)]
public struct AtcpDiagnostics
{
    public int ProtocolVersion, PeerProtocolVersion;
    public uint NegotiatedFeatures, SessionId;
    public int MaxQamOrder, MaxCodewords, TxCredit, LastError;
    public float ClockOffsetPpm;
    public uint SyncFailures, DataFailures, ControlFailures, HandshakeFailures, SessionDrops;
    public uint WindowProbes, DataBursts, ControlBursts, RateChanges, MaxAckWaitMs, MaxTxWaitMs;
    public ulong DataSamples, ControlSamples, InstanceBytes;
    public int LastDataOrder;
    public uint PiggybackAcks;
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
    public int LeadIn;            // 握手前导静音采样数
    public int LeadOut;           // 握手尾导静音采样数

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
    public int MaxAckMiss;        // 自适应重传转为 QPSK 的门限
    public int AckRepeat;         // 重复块和满窗恢复时 ACK 次数上限

    /* 心跳 */
    public int HeartbeatIntervalMs;  // 心跳发送间隔(ms)，默认 3000
    public int HeartbeatTimeoutMs;   // 心跳超时(ms)，默认 10000

    /* 自动重连 */
    public int ReconnectMaxAttempts; // 最大重连次数，默认 5
    public int ReconnectBackoffMs;   // 重连退避基数(ms)，默认 2000

    /* 自适应调制 */
    public int AdaptiveModulation;   // 是否启用自适应调制，默认 1
    public float SnrMarginDb;        // SNR 余量(dB)，默认 3.0

    public int MaxQamOrder, MaxCodewords, TxChannels;
    public uint SessionSeed;
    public ushort SupportedFeatures, RequiredFeatures;

    /// <summary>返回与 C 侧 atcp_config_default() 一致的默认配置。</summary>
    public static AtcpConfig Default() => new AtcpConfig
    {
        NFft = 512,
        CpLen = 32,
        SubLow = 2,
        SubHigh = 200,
        NTrain = 2,
        TrainSeed = 42,
        LeadIn = 0,
        LeadOut = 0,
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
        MaxQamOrder = 1024,
        MaxCodewords = 3,
        TxChannels = 2,
        SupportedFeatures = AtcpNative.PiggybackAck,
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
    Disconnected = 3,
    Reconnecting = 4,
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
    ErrIo = -14,
    ErrProfile = -15,
}

/// <summary>原生布局和线路协议单独编号。函数入口统一由 AtcpLib 加载。</summary>
public static class AtcpNative
{
    public const uint AbiVersion = 1;
    public const int ProtocolVersion = 1;
    public const ushort PiggybackAck = 1;
}
