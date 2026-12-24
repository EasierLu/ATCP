#ifndef ATCP_ARQ_H
#define ATCP_ARQ_H
#include "../../include/atcp/types.h"

#define ATCP_ARQ_MAX_WINDOW 8
#define ATCP_ARQ_RX_WINDOW 8      /* 接收端窗口(受 8 位 rx_bitmap 限制)；发送窗口不得超过它，否则超窗块会被接收端持续拒收→重传耗尽被丢弃→接收序列永久空洞→交付停滞 */
#define ATCP_ARQ_MAX_BLOCK_SIZE 256
#define ATCP_ARQ_MIN_WINDOW 2
#define ATCP_ARQ_MAX_RETX_PER_BLOCK 32   /* 持久重传：避免短暂窗口塌缩期间过早丢块造成有序交付断流与双方失步；真死链由心跳超时->重连兜底 */

/* 数据块 */
typedef struct {
    uint8_t data[ATCP_ARQ_MAX_BLOCK_SIZE];
    int data_len;
    uint16_t seq;
    uint8_t flags;       /* 帧标志位（含 ATCP_FLAG_LAST_BLOCK 等） */
    atcp_bool_t valid;
    uint8_t retx_count;  /* 该块的重传次数 */
    uint8_t sent;        /* 时间戳的全部 32 位均可用，包括 UINT32_MAX */
} atcp_arq_block_t;

/* 发送端ARQ（AIMD窗口 + 自适应超时） */
typedef struct {
    atcp_arq_block_t window[ATCP_ARQ_MAX_WINDOW];
    int window_size;           /* 当前窗口大小 */
    int max_window_size;       /* 配置的最大窗口大小 */
    int min_window_size;       /* 最小窗口大小 */
    int ssthresh;              /* 慢启动阈值 */
    uint16_t base_seq;         /* 窗口起始序号 */
    uint16_t next_seq;         /* 下一个要发送的序号 */
    uint16_t peer_base;        /* 已通告的接收窗口左边界，独立于选择确认 */
    uint32_t send_time[ATCP_ARQ_MAX_WINDOW];  /* 各块的发送时间 */
    int ack_miss_count;        /* 连续ACK超时计数 */
    uint32_t ack_timeout_ms;   /* 当前ACK超时（自适应） */
    uint32_t base_timeout_ms;  /* 配置的基础超时 */
    int max_ack_miss;

    /* RTT估算（自适应超时） */
    float rtt_ema;             /* RTT指数移动平均 */
    float rtt_dev;             /* RTT偏差 */
    int rtt_initialized;       /* RTT是否已初始化 */
    uint32_t last_shrink_ms;   /* 上次AIMD减窗时刻: 每丢包事件(约1 RTT)仅减半一次 */
    atcp_bool_t has_shrunk;
    atcp_bool_t retry_exhausted; /* 未确认块已达上限，通知集成层重建链路 */
} atcp_arq_sender_t;

/* 接收端ARQ */
typedef struct {
    atcp_arq_block_t buffer[ATCP_ARQ_MAX_WINDOW];
    uint16_t expected_seq;     /* 期望的下一个序号 */
    uint8_t rx_bitmap;         /* 接收位图（8位对应8个块） */
    int pending_ack_count;     /* 待确认帧计数（延迟ACK用） */
} atcp_arq_receiver_t;

/* 发送端 */
void atcp_arq_sender_init(atcp_arq_sender_t *s, int window_size,
                        uint32_t ack_timeout_ms, int max_ack_miss);
atcp_status_t atcp_arq_sender_submit(atcp_arq_sender_t *s, const uint8_t *data, int len, uint16_t seq);
atcp_status_t atcp_arq_sender_submit_flags(atcp_arq_sender_t *s, const uint8_t *data, int len,
                                          uint16_t seq, uint8_t flags);
int atcp_arq_sender_available(const atcp_arq_sender_t *s);
atcp_bool_t atcp_arq_sender_window_full(const atcp_arq_sender_t *s);
atcp_status_t atcp_arq_sender_get_next(atcp_arq_sender_t *s, atcp_arq_block_t *block_out);
/* 处理 ACK：滑动窗口并基于被确认块采样 RTT（current_time_ms 用于 RTT 估算） */
atcp_status_t atcp_arq_sender_process_ack(atcp_arq_sender_t *s, uint8_t bitmap, uint16_t ack_base_seq, uint32_t current_time_ms);
int atcp_arq_sender_check_timeout(atcp_arq_sender_t *s, uint32_t current_time_ms,
                                atcp_arq_block_t *retx_out, int max_retx);
void atcp_arq_sender_reset(atcp_arq_sender_t *s);
/* 标记某个块已发送，记录发送时间 */
void atcp_arq_sender_mark_sent(atcp_arq_sender_t *s, uint16_t seq, uint32_t now_ms);
/* 获取当前RTT估算值(ms) */
float atcp_arq_sender_get_rtt(const atcp_arq_sender_t *s);

/* 接收端 */
void atcp_arq_receiver_init(atcp_arq_receiver_t *r);
atcp_status_t atcp_arq_receiver_process(atcp_arq_receiver_t *r, const uint8_t *data, int len, uint16_t seq, uint8_t flags);
uint8_t atcp_arq_receiver_generate_bitmap(atcp_arq_receiver_t *r, uint16_t *base_seq_out);
atcp_bool_t atcp_arq_receiver_has_complete(const atcp_arq_receiver_t *r);
atcp_status_t atcp_arq_receiver_get_ordered(atcp_arq_receiver_t *r, uint8_t *data_out, int *data_len);
void atcp_arq_receiver_reset(atcp_arq_receiver_t *r);
/* 检查是否应该发送ACK（延迟ACK: 累积pending_ack_count>=threshold或遇到LAST_BLOCK） */
atcp_bool_t atcp_arq_receiver_should_ack(const atcp_arq_receiver_t *r, int ack_threshold);

#endif
