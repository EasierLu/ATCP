#ifndef ATCP_HEARTBEAT_H
#define ATCP_HEARTBEAT_H
#include "../../include/atcp/types.h"

typedef struct {
    uint32_t last_rx_time_ms;    /* 上次收到任何帧的时间 */
    uint32_t last_tx_time_ms;    /* 上次发送心跳的时间 */
    uint32_t interval_ms;        /* 心跳发送间隔（基础） */
    uint32_t timeout_ms;         /* 超时断开门限 */
    int miss_count;              /* 连续心跳丢失计数 */
    int probe_sent;              /* 是否已发送探测心跳 */
    uint32_t active_interval_ms; /* 活跃时的间隔（较短） */
    uint32_t idle_interval_ms;   /* 空闲时的间隔（较长） */
    int is_active;               /* 链路是否活跃（有数据传输） */
} atcp_heartbeat_t;

void atcp_heartbeat_init(atcp_heartbeat_t *hb, uint32_t interval_ms, uint32_t timeout_ms);
void atcp_heartbeat_rx_update(atcp_heartbeat_t *hb, uint32_t current_time_ms);
void atcp_heartbeat_tx_update(atcp_heartbeat_t *hb, uint32_t current_time_ms);
atcp_bool_t atcp_heartbeat_need_send(const atcp_heartbeat_t *hb, uint32_t current_time_ms);
atcp_bool_t atcp_heartbeat_is_timeout(const atcp_heartbeat_t *hb, uint32_t current_time_ms);
void atcp_heartbeat_reset(atcp_heartbeat_t *hb);

/* 增强接口 */
/* 检查是否需要发送探测心跳（在timeout的70%时主动探测） */
atcp_bool_t atcp_heartbeat_need_probe(const atcp_heartbeat_t *hb, uint32_t current_time_ms);
/* 设置链路活跃状态（影响心跳间隔） */
void atcp_heartbeat_set_active(atcp_heartbeat_t *hb, int active);
/* 获取连续丢失计数 */
int atcp_heartbeat_get_miss_count(const atcp_heartbeat_t *hb);

#endif
