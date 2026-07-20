#include "heartbeat.h"

void atcp_heartbeatcp_init(atcp_heartbeatcp_t *hb, uint32_t interval_ms, uint32_t timeout_ms)
{
    if (!hb) return;
    hb->last_rx_time_ms = 0;
    hb->last_tx_time_ms = 0;
    hb->interval_ms     = interval_ms;
    hb->timeout_ms      = timeout_ms;
    hb->miss_count      = 0;
    hb->probe_sent      = 0;
    hb->active_interval_ms = interval_ms;
    hb->idle_interval_ms   = interval_ms * 2; /* 空闲时间隔加倍 */
    hb->is_active       = 1;
}

void atcp_heartbeatcp_rx_update(atcp_heartbeatcp_t *hb, uint32_t current_time_ms)
{
    if (!hb) return;
    hb->last_rx_time_ms = current_time_ms;
    hb->miss_count = 0;    /* 收到任何帧，重置丢失计数 */
    hb->probe_sent = 0;    /* 重置探测标志 */
}

void atcp_heartbeatcp_tx_update(atcp_heartbeatcp_t *hb, uint32_t current_time_ms)
{
    if (!hb) return;
    hb->last_tx_time_ms = current_time_ms;
}

atcp_bool_t atcp_heartbeatcp_need_send(const atcp_heartbeatcp_t *hb, uint32_t current_time_ms)
{
    if (!hb) return ATCP_FALSE;
    uint32_t interval = hb->is_active ? hb->active_interval_ms : hb->idle_interval_ms;
    return (current_time_ms - hb->last_tx_time_ms >= interval) ? ATCP_TRUE : ATCP_FALSE;
}

atcp_bool_t atcp_heartbeatcp_is_timeout(const atcp_heartbeatcp_t *hb, uint32_t current_time_ms)
{
    if (!hb) return ATCP_FALSE;
    return (current_time_ms - hb->last_rx_time_ms >= hb->timeout_ms) ? ATCP_TRUE : ATCP_FALSE;
}

void atcp_heartbeatcp_reset(atcp_heartbeatcp_t *hb)
{
    if (!hb) return;
    hb->last_rx_time_ms = 0;
    hb->last_tx_time_ms = 0;
    hb->miss_count = 0;
    hb->probe_sent = 0;
}

atcp_bool_t atcp_heartbeatcp_need_probe(const atcp_heartbeatcp_t *hb, uint32_t current_time_ms)
{
    if (!hb) return ATCP_FALSE;
    /* 在 timeout 的 70% 时发送探测心跳 */
    uint32_t probe_threshold = (hb->timeout_ms * 7) / 10;
    uint32_t elapsed = current_time_ms - hb->last_rx_time_ms;

    if (elapsed >= probe_threshold && !hb->probe_sent) {
        return ATCP_TRUE;
    }
    return ATCP_FALSE;
}

void atcp_heartbeatcp_set_active(atcp_heartbeatcp_t *hb, int active)
{
    if (!hb) return;
    hb->is_active = active;
}

int atcp_heartbeatcp_get_miss_count(const atcp_heartbeatcp_t *hb)
{
    if (!hb) return 0;
    return hb->miss_count;
}
