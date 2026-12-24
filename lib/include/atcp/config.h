#ifndef ATCP_CONFIG_H
#define ATCP_CONFIG_H

#include "types.h"

/* 创建实例时复制。改变物理配置需要两端重建实例。 */
typedef struct {
    /* OFDM 参数 */
    int n_fft;              /* 2 的幂，最大 1024，默认 512 */
    int cp_len;             /* 循环前缀长度 1 到 n_fft，默认 32 */
    int sub_low;            /* 最低可用子载波索引，默认 2 */
    int sub_high;           /* 最高可用子载波索引，默认 200 */

    /* 训练序列 */
    int n_train;            /* 训练符号数，默认 2 */
    uint32_t train_seed;    /* 训练序列 PRNG 种子，默认 42 */

    /* 前导/尾导 */
    int lead_in;            /* 每次握手首个本地帧前的静音采样数，默认 0 */
    int lead_out;           /* 每次握手本地最终确认后的静音采样数，默认 0 */

    /* 发射 */
    float amplitude;        /* IFFT 输出的线性增益 (0,1]，默认 0.85f */

    /* 纠错编码 */
    int rs_nsym;            /* RS 校验字节数 1..208，默认 48 */

    /* 调制 */
    int qam_order;          /* 起始或固定阶数 4/16/64/256/512/1024/2048/4096，默认 16 */

    /* 采样率 */
    int sample_rate;        /* 采样率(Hz)，默认 44100 */

    /* 均衡 / 导频 */
    int window_size;        /* 信道平滑窗口 0..256，0/1 关闭，默认 4 取奇数 5 */
    int pilot_interval;     /* 空余子载波上的导频目标间隔 0..256，0 关闭，默认 10 */

    /* ACK / 重传 */
    int ack_timeout_ms;     /* ACK 基础超时(ms)，考虑帧时长下限和 RTT，默认 500 */
    int max_ack_miss;       /* 自适应模式超时达到该数后用 QPSK 重传，0 关闭，默认 3 */
    int ack_repeat;         /* 重复块和满窗恢复时的 ACK 总次数上限 0..16，0/1 不重复，默认 2 */

    /* 心跳 */
    int heartbeat_interval_ms;  /* 心跳发送间隔(ms)，默认 3000 */
    int heartbeat_timeout_ms;   /* 心跳超时(ms)，默认 10000 */

    /* 自动重连 */
    int reconnect_max_attempts;   /* 最大重连次数，默认 5 */
    int reconnect_backoff_ms;     /* 重连退避基数(ms)，默认 2000，指数退避 */

    /* 自适应调制 */
    int adaptive_modulation;      /* 非零启用自适应调制，默认 1 */
    float snr_margin_db;          /* SNR余量(dB)，默认 3.0 */

    /* 本端能力和平台 */
    int max_qam_order;      /* 接收及自适应上限，须 >= qam_order，默认 1024 */
    int max_codewords;      /* 每帧最多 1..3 个独立 RS 码字，默认 3 */
    int tx_channels;        /* 1 单声道，2 差分交错双声道，默认 2 */
    uint32_t session_seed;  /* 建议每次开机取不同值，降低会话标识重复概率 */
    uint16_t supported_features; /* 可用功能位，默认 ATCP_SUPPORTED_FEATURES */
    uint16_t required_features;  /* 必须同时启用的功能位，默认为 0 */
} atcp_config_t;

/* 返回包含所有默认值的配置 */
static inline atcp_config_t atcp_config_default(void)
{
    atcp_config_t cfg;
    cfg.n_fft               = 512;
    cfg.cp_len              = 32;
    cfg.sub_low             = 2;
    cfg.sub_high            = 200;
    cfg.n_train             = 2;
    cfg.train_seed          = 42;
    cfg.lead_in             = 0;
    cfg.lead_out            = 0;
    cfg.amplitude           = 0.85f;
    cfg.rs_nsym             = 48;
    cfg.qam_order           = 16;
    cfg.sample_rate         = 44100;
    cfg.window_size         = 4;
    cfg.pilot_interval      = 10;
    cfg.ack_timeout_ms      = 500;
    cfg.max_ack_miss        = 3;
    cfg.ack_repeat          = 2;
    cfg.heartbeat_interval_ms = 3000;
    cfg.heartbeat_timeout_ms  = 10000;
    cfg.reconnect_max_attempts  = 5;
    cfg.reconnect_backoff_ms    = 2000;
    cfg.adaptive_modulation     = 1;
    cfg.snr_margin_db           = 3.0f;
    cfg.max_qam_order       = 1024;
    cfg.max_codewords       = 3;
    cfg.tx_channels         = 2;
    cfg.session_seed        = 0;
    cfg.supported_features  = ATCP_SUPPORTED_FEATURES;
    cfg.required_features   = 0;
    return cfg;
}

#endif /* ATCP_CONFIG_H */
