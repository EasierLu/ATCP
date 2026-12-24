#include "arq.h"
#include "frame.h"
#include <string.h>

/* ========== 发送端 ========== */

void atcp_arq_sender_init(atcp_arq_sender_t *s, int window_size,
                        uint32_t ack_timeout_ms, int max_ack_miss)
{
    if (!s) return;
    memset(s, 0, sizeof(*s));
    if (window_size > ATCP_ARQ_RX_WINDOW)
        window_size = ATCP_ARQ_RX_WINDOW;
    if (window_size < ATCP_ARQ_MIN_WINDOW)
        window_size = ATCP_ARQ_MIN_WINDOW;
    s->window_size     = window_size;
    s->max_window_size = window_size;
    s->min_window_size = ATCP_ARQ_MIN_WINDOW;
    s->ssthresh        = window_size;  /* 初始慢启动阈值=最大窗口 */
    s->ack_timeout_ms  = ack_timeout_ms;
    s->base_timeout_ms = ack_timeout_ms;
    s->max_ack_miss    = max_ack_miss;
    s->rtt_ema         = (float)ack_timeout_ms * 0.5f; /* 初始RTT估算 */
    s->rtt_dev         = 0.0f;
    s->rtt_initialized = 0;
}

atcp_status_t atcp_arq_sender_submit(atcp_arq_sender_t *s, const uint8_t *data, int len, uint16_t seq)
{
    return atcp_arq_sender_submit_flags(s, data, len, seq, 0);
}

atcp_status_t atcp_arq_sender_submit_flags(atcp_arq_sender_t *s, const uint8_t *data, int len,
                                          uint16_t seq, uint8_t flags)
{
    if (!s || !data || len <= 0 || len > ATCP_ARQ_MAX_BLOCK_SIZE)
        return ATCP_ERR_INVALID_PARAM;

    int idx = (seq - s->base_seq) & 0xFFFF;
    if (idx >= s->window_size || (uint16_t)(seq - s->peer_base) >= ATCP_ARQ_RX_WINDOW)
        return ATCP_ERR_BUFFER_FULL;

    int slot = seq % ATCP_ARQ_MAX_WINDOW;
    if (s->window[slot].valid) return ATCP_ERR_BUSY;
    memcpy(s->window[slot].data, data, len);
    s->window[slot].data_len   = len;
    s->window[slot].seq        = seq;
    s->window[slot].flags      = flags;
    s->window[slot].valid      = ATCP_TRUE;
    s->window[slot].retx_count = 0;
    s->window[slot].sent       = 0;
    s->send_time[slot]         = 0;

    return ATCP_OK;
}

int atcp_arq_sender_available(const atcp_arq_sender_t *s)
{
    if (!s) return 0;
    int slots = s->window_size - (uint16_t)(s->next_seq - s->base_seq);
    int credit = ATCP_ARQ_RX_WINDOW - (uint16_t)(s->next_seq - s->peer_base);
    if (credit < slots) slots = credit;
    return slots > 0 ? slots : 0;
}

atcp_bool_t atcp_arq_sender_window_full(const atcp_arq_sender_t *s)
{
    return atcp_arq_sender_available(s) == 0;
}

atcp_status_t atcp_arq_sender_get_next(atcp_arq_sender_t *s, atcp_arq_block_t *block_out)
{
    if (!s || !block_out)
        return ATCP_ERR_INVALID_PARAM;

    if (atcp_arq_sender_window_full(s))
        return ATCP_ERR_BUFFER_EMPTY;

    int slot = s->next_seq % ATCP_ARQ_MAX_WINDOW;
    if (!s->window[slot].valid)
        return ATCP_ERR_BUFFER_EMPTY;

    s->window[slot].sent = 1;
    *block_out = s->window[slot];
    s->send_time[slot] = 0; /* 标记已发送，时间起点0 */
    s->next_seq++;
    return ATCP_OK;
}

/* 更新RTT估算和自适应超时 */
static void update_rtt(atcp_arq_sender_t *s, float rtt_sample)
{
    if (!s->rtt_initialized) {
        s->rtt_ema = rtt_sample;
        s->rtt_dev = rtt_sample * 0.5f;
        s->rtt_initialized = 1;
    } else {
        /* Jacobson/Karels算法 */
        float err = rtt_sample - s->rtt_ema;
        s->rtt_ema += err * 0.125f;          /* alpha = 1/8 */
        float abs_err = (err >= 0) ? err : -err;
        s->rtt_dev += (abs_err - s->rtt_dev) * 0.25f;  /* beta = 1/4 */
    }

    /* timeout = RTT_EMA * 2 + RTT_DEV * 4 (至少为base_timeout的一半) */
    float timeout = s->rtt_ema * 2.0f + s->rtt_dev * 4.0f;
    uint32_t min_timeout = s->base_timeout_ms / 2;
    uint32_t max_timeout = s->base_timeout_ms > UINT32_MAX / 4 ? UINT32_MAX : s->base_timeout_ms * 4;
    uint32_t new_timeout = timeout >= (float)max_timeout ? max_timeout : (uint32_t)(timeout + 0.5f);
    if (min_timeout == 0) min_timeout = 1;
    if (new_timeout < min_timeout) new_timeout = min_timeout;
    if (new_timeout > max_timeout) new_timeout = max_timeout;
    s->ack_timeout_ms = new_timeout;
}

atcp_status_t atcp_arq_sender_process_ack(atcp_arq_sender_t *s, uint8_t bitmap, uint16_t ack_base_seq, uint32_t current_time_ms)
{
    if (!s)
        return ATCP_ERR_INVALID_PARAM;

    /* 只确认真正发出的块。累计确认覆盖 [base, ack_base)，位图相对
     * ack_base 定位。所有距离按 uint16_t 计算，允许 65535 -> 0 回绕。 */
    int inflight = (uint16_t)(s->next_seq - s->base_seq);
    int gap = (uint16_t)(ack_base_seq - s->base_seq);
    /* 位图可释放发送副本，只有对端应用腾出空间后才会推进 peer_base。
     * 即使 inflight 为零也要处理纯窗口更新。忽略迟到、回退或超前的通告。 */
    if ((uint16_t)(ack_base_seq - s->peer_base) <= (uint16_t)(s->next_seq - s->peer_base))
        s->peer_base = ack_base_seq;
    int progress = 0;
    if (gap > inflight) {
        /* 较旧的 ACK 仍可能带有覆盖当前窗口的新位图。 */
        if ((uint16_t)(s->base_seq - ack_base_seq) >= ATCP_ARQ_RX_WINDOW)
            return ATCP_OK;
        gap = 0;
    }

    for (int i = 0; i < inflight; i++) {
        uint16_t seq = (uint16_t)(s->base_seq + i);
        int bit = (uint16_t)(seq - ack_base_seq);
        int slot = seq % ATCP_ARQ_MAX_WINDOW;
        atcp_arq_block_t *blk = &s->window[slot];
        if (!blk->valid || !blk->sent || blk->seq != seq)
            continue;
        if (i >= gap && (bit >= ATCP_ARQ_RX_WINDOW || !(bitmap & (1u << bit))))
            continue;

        /* Karn 算法：重传后无法确定 ACK 对应哪次发送。 */
        if (blk->retx_count == 0)
            update_rtt(s, (float)(current_time_ms - s->send_time[slot]));
        blk->valid = ATCP_FALSE;
        s->send_time[slot] = 0;
        progress = 1;
    }

    if (!progress) return ATCP_OK;
    while (s->base_seq != s->next_seq &&
           !s->window[s->base_seq % ATCP_ARQ_MAX_WINDOW].valid)
        s->base_seq++;

    s->ack_miss_count = 0;
    s->window_size += (s->window_size < s->ssthresh) ? 2 : 1;
    if (s->window_size > s->max_window_size)
        s->window_size = s->max_window_size;
    return ATCP_OK;
}

int atcp_arq_sender_check_timeout(atcp_arq_sender_t *s, uint32_t current_time_ms,
                                atcp_arq_block_t *retx_out, int max_retx)
{
    if (!s || !retx_out || max_retx <= 0)
        return 0;

    int retx_count = 0;
    int in_window = (s->next_seq - s->base_seq) & 0xFFFF;
    /* 缩窗只限制新提交，已在途的块仍需独立重传。 */

    for (int i = 0; i < in_window && retx_count < max_retx; i++) {
        int slot = (s->base_seq + i) % ATCP_ARQ_MAX_WINDOW;
        if (!s->window[slot].valid)
            continue;
        if (!s->window[slot].sent)
            continue; /* 未发送 */
        if (current_time_ms - s->send_time[slot] >= s->ack_timeout_ms) {
            /* 检查重传次数限制 */
            if (s->window[slot].retx_count >= ATCP_ARQ_MAX_RETX_PER_BLOCK) {
                /* 静默丢弃会让接收方的有序字节流永久缺块。 */
                s->retry_exhausted = ATCP_TRUE;
                break;
            }

            retx_out[retx_count++] = s->window[slot];
            s->window[slot].retx_count++;
            s->send_time[slot] = current_time_ms;
            s->ack_miss_count++;
        }
    }

    /* AIMD: 乘性减窗口 —— 每个丢包事件(约 1 RTT)仅减半一次。
     * check_timeout 每 tick 都会调用, 若持续超时时每 tick 都减半, 窗口会
     * 瞬间崩塌至最小值且无法随 ACK 恢复(实测吐吞 churn)。限制为每 ato 窗减一次。 */
    if (retx_count > 0) {
        if (!s->has_shrunk ||
            (uint32_t)(current_time_ms - s->last_shrink_ms) >= s->ack_timeout_ms) {
            s->ssthresh = s->window_size / 2;
            if (s->ssthresh < s->min_window_size)
                s->ssthresh = s->min_window_size;
            s->window_size = s->ssthresh;
            s->last_shrink_ms = current_time_ms;
            s->has_shrunk = ATCP_TRUE;
        }
    }

    return retx_count;
}

void atcp_arq_sender_reset(atcp_arq_sender_t *s)
{
    if (!s) return;
    atcp_arq_sender_init(s, s->max_window_size, s->base_timeout_ms, s->max_ack_miss);
}

void atcp_arq_sender_mark_sent(atcp_arq_sender_t *s, uint16_t seq, uint32_t now_ms) {
    if (!s) return;
    int idx = (seq - s->base_seq) & 0xFFFF;
    int slot = seq % ATCP_ARQ_MAX_WINDOW;
    if (idx >= s->max_window_size || !s->window[slot].valid || s->window[slot].seq != seq) return;
    s->window[slot].sent = 1;
    s->send_time[slot] = now_ms;

    /* 更新 next_seq */
    uint16_t next = (uint16_t)(seq + 1);
    int dist_next = (next - s->base_seq) & 0xFFFF;
    int dist_cur  = (s->next_seq - s->base_seq) & 0xFFFF;
    if (dist_next > dist_cur) {
        s->next_seq = next;
    }
}

float atcp_arq_sender_get_rtt(const atcp_arq_sender_t *s)
{
    if (!s || !s->rtt_initialized) return 0.0f;
    return s->rtt_ema;
}

/* ========== 接收端 ========== */

void atcp_arq_receiver_init(atcp_arq_receiver_t *r)
{
    if (!r) return;
    memset(r, 0, sizeof(*r));
}

atcp_status_t atcp_arq_receiver_process(atcp_arq_receiver_t *r, const uint8_t *data, int len, uint16_t seq, uint8_t flags)
{
    if (!r || !data || len <= 0 || len > ATCP_ARQ_MAX_BLOCK_SIZE)
        return ATCP_ERR_INVALID_PARAM;

    int offset = (seq - r->expected_seq) & 0xFFFF;
    if (offset >= ATCP_ARQ_RX_WINDOW)
        return ATCP_ERR_INVALID_PARAM; /* 超出接收窗口 */
    if (r->rx_bitmap & (1u << offset))
        return ATCP_OK; /* 重复块不覆盖已经缓存的数据和边界标志 */

    int slot = seq % ATCP_ARQ_MAX_WINDOW;
    memcpy(r->buffer[slot].data, data, len);
    r->buffer[slot].data_len = len;
    r->buffer[slot].seq      = seq;
    r->buffer[slot].flags    = flags;
    r->buffer[slot].valid    = ATCP_TRUE;

    r->rx_bitmap |= (1 << offset);
    r->pending_ack_count++;

    return ATCP_OK;
}

uint8_t atcp_arq_receiver_generate_bitmap(atcp_arq_receiver_t *r, uint16_t *base_seq_out)
{
    if (!r) return 0;
    if (base_seq_out)
        *base_seq_out = r->expected_seq;
    r->pending_ack_count = 0; /* 生成bitmap后重置计数 */
    return r->rx_bitmap;
}

atcp_bool_t atcp_arq_receiver_has_complete(const atcp_arq_receiver_t *r)
{
    if (!r) return ATCP_FALSE;
    return (r->rx_bitmap & 0x01) ? ATCP_TRUE : ATCP_FALSE;
}

atcp_status_t atcp_arq_receiver_get_ordered(atcp_arq_receiver_t *r, uint8_t *data_out, int *data_len)
{
    if (!r || !data_out || !data_len)
        return ATCP_ERR_INVALID_PARAM;

    int total = 0;
    int delivered = 0;

    while (r->rx_bitmap & 0x01) {
        int slot = r->expected_seq % ATCP_ARQ_MAX_WINDOW;
        if (!r->buffer[slot].valid)
            break;

        memcpy(data_out + total, r->buffer[slot].data, r->buffer[slot].data_len);
        total += r->buffer[slot].data_len;
        uint8_t blk_flags = r->buffer[slot].flags;
        r->buffer[slot].valid = ATCP_FALSE;
        delivered++;

        r->expected_seq++;
        r->rx_bitmap >>= 1;

        if (blk_flags & ATCP_FLAG_LAST_BLOCK)
            break;
    }

    *data_len = total;
    return (delivered > 0) ? ATCP_OK : ATCP_ERR_BUFFER_EMPTY;
}

void atcp_arq_receiver_reset(atcp_arq_receiver_t *r)
{
    if (!r) return;
    memset(r, 0, sizeof(*r));
}

atcp_bool_t atcp_arq_receiver_should_ack(const atcp_arq_receiver_t *r, int ack_threshold)
{
    if (!r) return ATCP_FALSE;
    /* 立即ACK条件: 累积帧数>=阈值 或 收到LAST_BLOCK */
    if (r->pending_ack_count >= ack_threshold)
        return ATCP_TRUE;
    /* 尾块可能先于缺失的中间块到达。 */
    for (int i = 0; i < ATCP_ARQ_RX_WINDOW; i++) {
        int slot = (r->expected_seq + i) % ATCP_ARQ_MAX_WINDOW;
        if ((r->rx_bitmap & (1u << i)) && (r->buffer[slot].flags & ATCP_FLAG_LAST_BLOCK))
            return ATCP_TRUE;
    }
    return ATCP_FALSE;
}
