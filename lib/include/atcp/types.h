#ifndef ATCP_TYPES_H
#define ATCP_TYPES_H

#include <stdint.h>
#include <stddef.h>

/* DLL导出宏 */
#if defined(_WIN32) || defined(_WIN64)
  #ifdef ATCP_BUILDING_DLL
    #define ATCP_API __declspec(dllexport)
  #else
    #define ATCP_API __declspec(dllimport)
  #endif
#elif defined(__GNUC__) && __GNUC__ >= 4
  #define ATCP_API __attribute__((visibility("default")))
#else
  #define ATCP_API
#endif

/* 静态库模式下清除导出宏 */
#ifdef ATCP_STATIC
  #undef ATCP_API
  #define ATCP_API
#endif

/* 布尔类型 */
typedef int atcp_bool_t;
#define ATCP_TRUE  1
#define ATCP_FALSE 0

/* 复数类型 */
typedef struct {
    float re;
    float im;
} atcp_complex_t;

/* 状态/错误码 */
typedef enum {
    ATCP_OK = 0,
    ATCP_ERR_INVALID_PARAM = -1,
    ATCP_ERR_NO_MEMORY = -2,
    ATCP_ERR_TIMEOUT = -3,
    ATCP_ERR_CRC_FAIL = -4,
    ATCP_ERR_RS_DECODE_FAIL = -5,
    ATCP_ERR_SYNC_FAIL = -6,
    ATCP_ERR_HANDSHAKE_FAIL = -7,
    ATCP_ERR_DISCONNECTED = -8,
    ATCP_ERR_BUSY = -9,
    ATCP_ERR_BUFFER_FULL = -10,
    ATCP_ERR_BUFFER_EMPTY = -11,
    ATCP_ERR_NOT_CONNECTED = -12,
    ATCP_ERR_QUALITY_LOW = -13,
    ATCP_ERR_IO = -14,       /* 音频回调出错或返回了超出请求范围的采样数 */
    ATCP_ERR_PROFILE = -15,  /* 已解出对端参数，但物理配置或协议版本不兼容 */
} atcp_status_t;

/* 唯一支持的空口协议版本。 */
#define ATCP_PROTOCOL_VERSION 1
#define ATCP_FEATURE_PIGGYBACK_ACK 0x0001u
#define ATCP_SUPPORTED_FEATURES ATCP_FEATURE_PIGGYBACK_ACK

/* 连接状态 */
typedef enum {
    ATCP_STATE_IDLE = 0,
    ATCP_STATE_CONNECTING,
    ATCP_STATE_CONNECTED,
    ATCP_STATE_DISCONNECTED,
    ATCP_STATE_RECONNECTING,   /* 自动重连中 */
} atcp_state_t;

/* 统计信息 */
typedef struct {
    float snr_db;             /* 信噪比(dB) */
    float snr_ema;            /* SNR指数移动平均 */
    float throughput_bps;     /* 有效吞吐率(bps) */
    float rtt_ms_avg;         /* 平均往返时延(ms) */
    uint32_t frames_sent;
    uint32_t frames_received;
    uint32_t retransmit_count;
    uint32_t ack_miss_count;
    uint32_t consecutive_data_failures;  /* 连续未通过 RS 或 CRC 的数据码字 */
    uint32_t reconnect_count;       /* 重连次数 */
    uint32_t link_uptime_ms;        /* 连接持续时间 */
    int qam_order_current;          /* 本端当前发送档位，短包实际阶数可更低 */
    int link_quality_score;         /* 链路质量评分(0-100) */
} atcp_stats_t;

/* 链路诊断。计数器在 atcp_reset 时清零。 */
typedef struct {
    int protocol_version;         /* 未建链为 0，建链后为 ATCP_PROTOCOL_VERSION */
    int peer_protocol_version;    /* 本轮收到的对端版本，未收到为 0 */
    uint32_t negotiated_features; /* 双方支持的功能位交集 */
    uint32_t session_id;          /* 未建链为 0，变化表示开始了新的字节流 */
    int max_qam_order;
    int max_codewords;
    int tx_credit;                /* 接收窗口与拥塞窗口共同允许的新码字数 */
    int last_error;               /* 最近一次握手/平台错误 */
    float clock_offset_ppm;       /* 接收采样相对发送采样的步进偏差估计 */
    uint32_t sync_failures;       /* 训练匹配后信令无效 */
    uint32_t data_failures;       /* 可辨认的数据码字解码失败 */
    uint32_t control_failures;    /* 可辨认的控制码字解码失败 */
    uint32_t handshake_failures;   /* 可辨认的握手码字解码失败 */
    uint32_t session_drops;       /* 通过 RS 但会话或 CRC 校验失败 */
    uint32_t window_probes;
    uint32_t data_bursts;         /* 物理数据帧，含重传 */
    uint32_t control_bursts;      /* 含握手 */
    uint32_t rate_changes;
    uint32_t max_ack_wait_ms;
    uint32_t max_tx_wait_ms;      /* 提交至开始调制的最大等待 */
    uint64_t data_samples;        /* 本地实际写出的每声道采样数 */
    uint64_t control_samples;
    uint64_t instance_bytes;      /* 整块实例分配，不含栈、FFT 共享区和分配器开销 */
    int last_data_order;          /* 当前会话最近调制的数据帧阶数 */
    uint32_t piggyback_acks;      /* 本端编码到 DATA 中的 ACK */
} atcp_diagnostics_t;

#endif /* ATCP_TYPES_H */
