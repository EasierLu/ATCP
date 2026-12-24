/*
 * ATCP - 公开API实现（集成层）
 * 封装所有底层模块为统一接口
 * 增强: 自动重连、自适应调制、链路质量监控、性能优化
 */

#include "../include/atcp/atcp.h"
#include "../include/atcp/types.h"
#include "../include/atcp/config.h"
#include "../include/atcp/platform.h"

/* 内部模块头文件 */
#include "common/ring_buffer.h"
#include "modulation/ofdm.h"
#include "modulation/burst.h"
#include "physical/sfo.h"
#include "modulation/qam.h"
#include "modulation/training.h"
#include "modulation/frame_sync.h"
#include "modulation/channel_est.h"
#include "coding/reed_solomon.h"
#include "coding/crc32.h"
#include "physical/diff_signal.h"
#include "physical/agc.h"
#include "link/frame.h"
#include "link/handshake.h"
#include "link/heartbeat.h"
#include "link/arq.h"
#include "link/ack.h"

#include <limits.h>
#include <math.h>
#include <stdlib.h>
#include <string.h>

/* 链路质量监控阈值 */
#define CRC_FAIL_DEGRADE_THRESHOLD  2   /* 连续CRC失败N次后降级 */
#define CONNECT_TIMEOUT_MS          5000 /* CONNECTING 握手停滞超时(ms)，超时则退避重连，防止卡死 */
#define HS_RETX_MS                   250 /* CONNECTING 期间握手帧停等重传间隔(ms)，抗衰落/丢帧 */
#define SUCCESS_UPGRADE_THRESHOLD    6  /* 连续成功N帧后尝试升阶 */
#define SNR_EMA_ALPHA              0.2f /* SNR EMA 平滑系数 */
#define ACK_DELAY_THRESHOLD          2  /* 延迟ACK：累计N帧或遇LAST_BLOCK才发送；需 ≤ 最小窗口(2)以免小窗口死锁 */
#define ATCP_MAX_SUBCARRIERS       256
#define ATCP_MAX_DATA_SYMBOLS       63  /* 限制单帧处理时间及缓存大小 */

/* ================================================================
 * 内部实例结构
 * ================================================================ */

struct atcp_instance {
    /* 配置 */
    atcp_config_t config;
    atcp_platform_t platform;
    atcp_diagnostics_t diagnostics;
    int max_order;
    int max_words;
    int pilot_interval;
    uint32_t session;
    uint32_t next_id;
    atcp_bool_t challenge_pending;

    /* 连接状态 */
    atcp_state_t state;
    atcp_bool_t is_initiator;

    /* 各层状态 */
    atcp_rs_t rs;
    atcp_frame_sync_t frame_sync;
    atcp_agc_t agc;
    atcp_handshake_t handshake;
    atcp_heartbeat_t heartbeat;
    atcp_arq_sender_t arq_sender;
    atcp_arq_receiver_t arq_receiver;
    atcp_ack_dedup_t ack_dedup;

    /* 信道状态 */
    atcp_complex_t channel_h[ATCP_MAX_SUBCARRIERS];
    atcp_frame_plan_t rx_plan;
    uint8_t rx_coded[ATCP_MAX_CODEWORDS * ATCP_CODEWORD_BYTES];
    int rx_symbol;
    int rx_bit;
    int rx_skip;
    float rx_phase_step;
    float rx_sample_error;
    float rx_clock_ppm;
    int clock_observations;
    int snr_ready;

    /* 发送缓冲区 */
    uint8_t tx_data_buf[ATCP_MAX_SEND_BYTES];
    int tx_data_len;
    int tx_data_pos;

    /* 接收缓冲区 */
    uint8_t rx_data_buf[ATCP_ARQ_RX_WINDOW * ATCP_ARQ_MAX_BLOCK_SIZE];
    int rx_data_len;
    int rx_data_pos;

    /* 音频I/O缓冲区 */
    atcp_ringbuf_t audio_in;
    int read_budget;
    float *audio_out_buf;
    atcp_frame_plan_t tx_plan;
    uint8_t tx_coded[ATCP_MAX_CODEWORDS * ATCP_CODEWORD_BYTES];
    int tx_symbol;
    int tx_bit;
    int silence_samples;
    int tail_pending;
    int audio_out_len;
    int audio_out_pos;
    atcp_frame_type_t audio_out_type;
    uint16_t audio_out_seq;

    /* 单帧输出缓冲不能被新到的控制帧覆盖，等短写完成后再编码。 */
    atcp_bool_t ack_pending;
    uint16_t ack_seq;
    uint16_t advertised_base;
    uint8_t advertised_bitmap;
    uint32_t ack_started;
    uint32_t probe_time;
    uint32_t ack_queued;
    uint32_t tx_queued;
    int ack_repeats;
    uint32_t ack_sent;
    atcp_bool_t hs_pending;

    /* 自动重连 */
    int reconnect_attempts;
    uint32_t reconnect_timer;
    uint32_t connecting_since;   /* 进入 CONNECTING 的时间戳，用于握手超时重试(防卡死) */
    /* 握手停等重传。链路层保留握手状态，实际输出完毕才开始计时。 */
    uint32_t hs_tx_time;
    uint32_t hs_retx_ms;
    uint32_t hs_timeout_ms;

    /* 自适应调制 */
    int current_qam_order;    /* 本端“发送”所用QAM阶数(仅TX)，由对端RATE_CHANGE反馈驱动 */
    int rx_recommended_order; /* 本端(作为接收方)依据入站SNR建议对端发送所用的阶数 */
    int consecutive_success;  /* 连续成功帧计数 */
    int pending_rate_notify;  /* 待通知对端的建议发送阶数（0=无） */
    /* 升阶探测惩罚(抗 64<->16 振荡)：SNR 估计可能高估高阶可解性(多径/衰落/实现EVM),
     * 仅靠 SNR 升阶会“升->解码失败->降->SNR又够->再升”反复振荡。故记住最近失败阶,
     * 在退避期内不再升回该阶; 反复失败则退避翻倍, 从而收敛到实际可靠的阶数。 */
    int rate_probe_fail_order;       /* 最近因解码失败降级的阶数(0=无) */
    uint32_t rate_probe_ms;          /* 当前升阶探测退避时长 */
    uint32_t rate_probe_block_until; /* 在此时刻前不升回失败阶 */

    /* 链路质量监控 */
    float snr_ema;
    uint32_t connect_time_ms; /* 连接建立时间 */
    uint64_t total_rx_bytes;  /* 本次连接中应用层实际读出的字节数 */

    /* 统计 */
    atcp_stats_t stats;
};

/* ================================================================
 * 音频缓冲区大小计算
 * ================================================================ */
static int min_int(int a, int b)
{
    return a < b ? a : b;
}

static uint32_t max_ms(uint32_t a, uint32_t b)
{
    return a > b ? a : b;
}

/* 按最长单码字 QPSK 帧预算。多码字打包受 atcp_frame_word_limit 限制。 */
typedef struct {
    size_t bytes;
    int read_budget;
    int samples;
    uint32_t hs_retx_ms;
    uint32_t ack_timeout_ms;
} inst_layout_t;

static atcp_status_t inst_layout(const atcp_config_t *cfg, inst_layout_t *layout)
{
    int samples = atcp_ofdm_symbol_samples(cfg);
    int n_subs = atcp_ofdm_num_subcarriers(cfg);
    if (!samples || !cfg->cp_len || cfg->n_train < 1 || cfg->n_train > UINT16_MAX ||
        n_subs < 4 || n_subs > ATCP_MAX_SUBCARRIERS ||
        atcp_qam_code(cfg->qam_order) < 0 || atcp_qam_code(cfg->max_qam_order) < 0 ||
        cfg->qam_order > cfg->max_qam_order ||
        cfg->rs_nsym < 1 || atcp_frame_capacity(cfg) < ATCP_HS_MSG_SIZE ||
        cfg->sample_rate <= 0 || cfg->ack_timeout_ms <= 0 ||
        cfg->heartbeat_interval_ms <= 0 || cfg->heartbeat_timeout_ms <= 0 ||
        cfg->reconnect_backoff_ms < 0 || cfg->reconnect_max_attempts < 0 ||
        !isfinite(cfg->snr_margin_db) ||
        (cfg->supported_features & ~ATCP_SUPPORTED_FEATURES) ||
        (cfg->required_features & ~cfg->supported_features) ||
        cfg->max_codewords < 1 || cfg->max_codewords > ATCP_MAX_CODEWORDS ||
        cfg->tx_channels < 1 || cfg->tx_channels > 2 ||
        cfg->window_size < 0 || cfg->window_size > ATCP_MAX_SUBCARRIERS ||
        cfg->pilot_interval < 0 || cfg->pilot_interval > 256 ||
        !isfinite(cfg->amplitude) || cfg->amplitude <= 0.0f || cfg->amplitude > 1.0f ||
        cfg->lead_in < 0 || cfg->lead_out < 0 ||
        cfg->ack_repeat < 0 || cfg->ack_repeat > 16 || cfg->max_ack_miss < 0)
        return ATCP_ERR_INVALID_PARAM;

    atcp_config_t worst = *cfg;
    worst.qam_order = 4;
    int n_data = atcp_frame_calc_ofdm_symbols(ATCP_CODEWORD_BYTES, &worst);
    if (n_data < 1 || n_data > ATCP_MAX_DATA_SYMBOLS) return ATCP_ERR_INVALID_PARAM;

    /* 先在宽类型中计算，收发样本下标用 int，分配字节数用 size_t。 */
    uint64_t capacity = ((uint64_t)cfg->n_train + 1 + n_data) * samples;
    /* 入口 3 个符号、出口每声道 1 个、同步延迟线和已知训练波形各 1 个。 */
    uint64_t floats = (uint64_t)(5 + cfg->tx_channels) * samples;
    uint64_t bytes = sizeof(atcp_instance_t) + floats * sizeof(float);
    uint64_t frame_ms = (capacity * 1000u + cfg->sample_rate - 1) / cfg->sample_rate;
    uint64_t guard_ms = ((uint64_t)cfg->lead_in * 1000u + cfg->sample_rate - 1) / cfg->sample_rate;
    if (capacity > INT_MAX || bytes > SIZE_MAX ||
        4 * frame_ms + 40 > INT_MAX || 3 * (frame_ms + 100 + guard_ms) > INT_MAX)
        return ATCP_ERR_INVALID_PARAM;

    layout->bytes = (size_t)bytes;
    layout->read_budget = (int)capacity;
    layout->samples = samples;
    layout->hs_retx_ms = max_ms(HS_RETX_MS, (uint32_t)(frame_ms + 100 + guard_ms));
    layout->ack_timeout_ms = max_ms((uint32_t)cfg->ack_timeout_ms, (uint32_t)(4 * frame_ms + 40));
    return ATCP_OK;
}

atcp_status_t atcp_config_validate(const atcp_config_t *config)
{
    atcp_config_t cfg = config ? *config : atcp_config_default();
    inst_layout_t layout;
    return inst_layout(&cfg, &layout);
}

size_t atcp_memory_required(const atcp_config_t *config)
{
    atcp_config_t cfg = config ? *config : atcp_config_default();
    inst_layout_t layout;
    return inst_layout(&cfg, &layout) == ATCP_OK ? layout.bytes : 0;
}

static void inst_log(const atcp_platform_t *platform, atcp_status_t status, const char *message)
{
    if (platform->log) platform->log(status, message, platform->user_data);
}

static void inst_error(atcp_instance_t *inst, atcp_status_t status, const char *message)
{
    if (inst->diagnostics.last_error != status)
        inst_log(&inst->platform, status, message);
    inst->diagnostics.last_error = status;
}

/* ================================================================
 * 自适应调制辅助
 * ================================================================ */
/* 计算链路质量评分(0-100) */
static int calc_link_quality(const atcp_instance_t *inst)
{
    int score = 100;
    /* SNR 贡献 (0-50分) */
    if (inst->snr_ema < 6.0f) score -= 50;
    else if (inst->snr_ema < 12.0f) score -= 30;
    else if (inst->snr_ema < 18.0f) score -= 15;
    else if (inst->snr_ema < 25.0f) score -= 5;

    /* 重传率贡献 (0-30分) */
    uint32_t total = inst->stats.frames_sent + inst->stats.retransmit_count;
    if (total > 0) {
        float retx_ratio = (float)inst->stats.retransmit_count / (float)total;
        score -= (int)(retx_ratio * 30.0f);
    }

    /* CRC失败贡献 (0-20分) */
    if (inst->stats.consecutive_data_failures > 0) {
        score -= (int)(inst->stats.consecutive_data_failures * 2);
    }

    if (score < 0) score = 0;
    if (score > 100) score = 100;
    return score;
}

/* 仅保留加扰后的码字和当前输出符号。短写期间固定此帧的阶数和导频安排。 */
static atcp_status_t inst_queue_burst(atcp_instance_t *inst, const atcp_frame_plan_t *plan)
{
    if (inst->tx_plan.order) return ATCP_ERR_BUSY;
    int bytes = plan->bytes_per_word * plan->words;
    if (bytes < 1 || bytes > (int)sizeof(inst->tx_coded)) return ATCP_ERR_BUFFER_FULL;
    atcp_burst_scramble(inst->tx_coded, bytes, plan->signal);
    inst->tx_plan = *plan;
    inst->tx_symbol = -inst->config.n_train;
    inst->tx_bit = 0;
    return ATCP_OK;
}

/* 负序号为训练，0 为信令，1..data_symbols 为数据。全部声道共享一块符号缓冲。 */
static atcp_status_t inst_render_symbol(atcp_instance_t *inst)
{
    const atcp_config_t *cfg = &inst->config;
    const atcp_frame_plan_t *plan = &inst->tx_plan;
    int samples = inst->frame_sync.train_len;
    float *output = inst->audio_out_buf;
    if (inst->tx_symbol < 0) {
        memcpy(output, inst->frame_sync.train_time, (size_t)samples * sizeof(float));
    } else {
        atcp_complex_t *symbols = atcp_ofdm_bins(cfg, NULL);
        if (!symbols) return ATCP_ERR_INVALID_PARAM;
        int subs = atcp_ofdm_num_subcarriers(cfg);
        int bit = inst->tx_bit;
        if (inst->tx_symbol == 0) {
            atcp_signal_build(plan->signal, symbols, subs);
        } else {
            int bytes = plan->bytes_per_word * plan->words;
            atcp_burst_map(inst->tx_coded, bytes, &bit, atcp_qam_profile(plan->order),
                           plan->pilots, inst->tx_symbol - 1, symbols, subs);
            if (inst->tx_symbol == plan->data_symbols && bit != bytes * 8)
                return ATCP_ERR_BUFFER_FULL;
        }
        int len = 0;
        atcp_status_t rc = atcp_ofdm_modulate(symbols, subs, cfg, output, &len);
        if (rc != ATCP_OK) return rc;
        if (len != samples) return ATCP_ERR_BUFFER_FULL;
        inst->tx_bit = bit;
    }
    for (int i = 0; i < samples; i++) output[i] *= cfg->amplitude;
    if (cfg->tx_channels == 2) atcp_diff_encode_interleaved(output, samples, output);
    inst->audio_out_len = samples;
    inst->audio_out_pos = 0;
    return ATCP_OK;
}

/* 握手、控制及单个重传码字共用帧规划和调制。 */
static atcp_status_t inst_encode_single(atcp_instance_t *inst, const uint8_t *payload, int len,
                                        int order, atcp_burst_kind_t kind)
{
    atcp_frame_plan_t plan;
    atcp_status_t rc = atcp_frame_plan(&inst->config, kind, order, 1,
                                       len - ATCP_FRAME_HEADER_SIZE, inst->pilot_interval, &plan);
    if (rc != ATCP_OK) return rc;
    rc = atcp_rs_encode_short(&inst->rs, payload, len, inst->tx_coded, plan.bytes_per_word);
    if (rc != ATCP_OK) return rc;
    return inst_queue_burst(inst, &plan);
}

/* 会话切换时同步清空收发窗口、半帧和应用队列，避免把旧消息尾部交给新连接。 */
static void inst_reset_link_state(atcp_instance_t *inst)
{
    atcp_frame_sync_reset(&inst->frame_sync);
    atcp_agc_reset(&inst->agc);
    atcp_heartbeat_reset(&inst->heartbeat);
    atcp_arq_sender_reset(&inst->arq_sender);
    atcp_arq_receiver_reset(&inst->arq_receiver);
    atcp_ack_dedup_init(&inst->ack_dedup);
    inst->rx_plan.order = inst->tx_plan.order = 0;
    inst->tx_data_len = inst->tx_data_pos = 0;
    inst->rx_data_len = inst->rx_data_pos = 0;
    atcp_ringbuf_reset(&inst->audio_in);
    inst->rx_skip = 0;
    inst->audio_out_len = inst->audio_out_pos = 0;
    inst->audio_out_type = ATCP_FRAME_HANDSHAKE;
    inst->silence_samples = inst->tail_pending = 0;
    inst->diagnostics.last_data_order = 0;
    inst->ack_pending = ATCP_FALSE;
    inst->hs_pending = ATCP_FALSE;
    inst->consecutive_success = 0;
    inst->stats.consecutive_data_failures = 0;
    inst->pending_rate_notify = 0;
    inst->rate_probe_fail_order = 0;
    inst->rate_probe_ms = 0;
    inst->rate_probe_block_until = 0;
    inst->max_order = inst->config.max_qam_order;
    inst->max_words = 1;
    inst->pilot_interval = 0;
    inst->session = 0;
    inst->advertised_base = 0;
    inst->advertised_bitmap = 0;
    inst->ack_repeats = 0;
    inst->challenge_pending = ATCP_FALSE;
    inst->diagnostics.negotiated_features = 0;
    inst->diagnostics.peer_protocol_version = 0;
    inst->stats.snr_db = inst->stats.snr_ema = 0;
    inst->stats.link_quality_score = 0;
    inst->stats.rtt_ms_avg = 0;
    inst->stats.qam_order_current = 0;
    inst->stats.ack_miss_count = 0;
    inst->snr_ema = 0;
    inst->snr_ready = 0;
    inst->diagnostics.clock_offset_ppm = 0;
    inst->clock_observations = 0;
    inst->rx_clock_ppm = 0;
    inst->current_qam_order = inst->rx_recommended_order = inst->config.qam_order;
    inst->total_rx_bytes = 0;
    inst->stats.throughput_bps = 0;
    inst->stats.link_uptime_ms = 0;
}

/* 同一进程按单线程契约分配标识，平台可用 session_seed 区分重启。 */
static uint32_t inst_new_id(atcp_instance_t *inst, uint32_t now)
{
    static uint32_t serial;
    if (!inst->next_id)
        inst->next_id = inst->config.session_seed + now * 65537u + (++serial * 40503u);
    if (++inst->next_id == 0) inst->next_id++;
    return inst->next_id;
}

static atcp_status_t inst_prepare_handshake(atcp_instance_t *inst)
{
    const atcp_handshake_t *hs = &inst->handshake;
    int probe = inst->challenge_pending;
    uint32_t id = probe ? hs->candidate_id : hs->id;
    uint32_t echo = probe ? hs->candidate.id : hs->peer.id;
    uint16_t step = (uint16_t)(probe ? ATCP_HS_CHALLENGE : atcp_handshake_reply(hs));
    uint8_t msg[ATCP_HS_MSG_SIZE], payload[ATCP_FRAME_HEADER_SIZE + ATCP_HS_MSG_SIZE];
    int len = 0;
    atcp_status_t rc = atcp_handshake_encode(&inst->config, id, echo, msg);
    if (rc != ATCP_OK) return rc;
    rc = atcp_frame_build_session(0, ATCP_FRAME_HANDSHAKE, step, msg, sizeof(msg), 0,
                                  payload, sizeof(payload), &len);
    if (rc != ATCP_OK) return rc;
    rc = inst_encode_single(inst, payload, len, 4, ATCP_BURST_HANDSHAKE);
    if (rc != ATCP_OK) return rc;
    if (probe) inst->challenge_pending = ATCP_FALSE;
    else inst->hs_pending = ATCP_FALSE;
    inst->audio_out_type = ATCP_FRAME_HANDSHAKE;
    inst->audio_out_seq = step;
    return ATCP_OK;
}

static atcp_status_t inst_start_handshake(atcp_instance_t *inst, uint32_t now)
{
    inst_reset_link_state(inst);
    atcp_handshake_init(&inst->handshake, inst->is_initiator, inst_new_id(inst, now));
    inst->state = ATCP_STATE_CONNECTING;
    inst->connecting_since = now;
    inst->silence_samples = inst->config.lead_in;
    inst->tail_pending = inst->config.lead_out;
    inst->hs_pending = inst->is_initiator;
    return ATCP_OK;
}

static atcp_status_t inst_schedule_reconnect(atcp_instance_t *inst, uint32_t now)
{
    if (inst->diagnostics.last_error == ATCP_OK)
        inst->diagnostics.last_error = ATCP_ERR_TIMEOUT;
    if (inst->reconnect_attempts >= inst->config.reconnect_max_attempts) {
        inst->state = ATCP_STATE_DISCONNECTED;
        inst_log(&inst->platform, inst->diagnostics.last_error, "Reconnect attempts exhausted");
        return ATCP_ERR_TIMEOUT;
    }
    inst->state = ATCP_STATE_RECONNECTING;
    inst->reconnect_timer = now;
    inst_log(&inst->platform, inst->diagnostics.last_error, "Reconnect scheduled");
    return ATCP_OK;
}

static void inst_connected(atcp_instance_t *inst, uint32_t now)
{
    const atcp_handshake_t *hs = &inst->handshake;
    const atcp_config_t *cfg = &inst->config;
    int order = min_int(cfg->qam_order, hs->peer.initial_order);
    inst->state = ATCP_STATE_CONNECTED;
    atcp_heartbeat_rx_update(&inst->heartbeat, now);
    atcp_heartbeat_tx_update(&inst->heartbeat, now);
    inst->session = hs->initiator ? atcp_hs_session_id(hs->id, hs->peer.id)
                                  : atcp_hs_session_id(hs->peer.id, hs->id);
    inst->max_order = min_int(cfg->max_qam_order, hs->peer.max_order);
    inst->max_words = min_int(cfg->max_codewords, hs->peer.max_words);
    inst->pilot_interval = min_int(cfg->pilot_interval, hs->peer.pilot_interval);
    inst->diagnostics.negotiated_features = cfg->supported_features & hs->peer.supported;
    inst->diagnostics.peer_protocol_version = ATCP_PROTOCOL_VERSION;
    if (inst->config.adaptive_modulation)
        order = atcp_rate_select(&inst->config, inst->snr_ema, order, inst->max_words);
    inst->diagnostics.last_error = ATCP_OK;
    inst->current_qam_order = inst->rx_recommended_order = order;
    inst->connect_time_ms = now;
    inst->probe_time = now;
    inst->reconnect_attempts = 0;
    inst_log(&inst->platform, ATCP_OK, "Session established");
}

static void inst_process_handshake(atcp_instance_t *inst, const atcp_frame_header_t *header,
                                   const uint8_t *data, int data_len, uint32_t now)
{
    atcp_handshake_t *hs = &inst->handshake;
    atcp_hs_caps_t peer;
    atcp_hs_action_t action;
    int connected = inst->state == ATCP_STATE_CONNECTED;
    if (!connected && inst->state != ATCP_STATE_CONNECTING) return;
    if (!connected) inst->diagnostics.peer_protocol_version = data[0];
    atcp_status_t rc = atcp_handshake_decode(&inst->config, data, data_len, &peer);
    if (rc != ATCP_OK) {
        if (!connected) inst_error(inst, rc, "Handshake parameters rejected");
        return;
    }
    atcp_hs_state_t previous = hs->state;
    uint32_t probe = connected && !hs->initiator && header->seq == ATCP_HS_HELLO ?
                     inst_new_id(inst, now) : 0;
    rc = atcp_handshake_process(hs, header->seq, &peer, probe, inst->snr_ema, &action);
    if (rc != ATCP_OK) {
        if (!connected) inst_error(inst, rc, "Handshake rejected");
        return;
    }
    if (action == ATCP_HS_IGNORE) return;
    if (action == ATCP_HS_PROBE) {
        inst->challenge_pending = ATCP_TRUE;
        return;
    }
    if (previous != hs->state) inst->connecting_since = now;
    if (action == ATCP_HS_REPLACE) {
        /* 新端已响应询问。丢弃前一会话的全部缓冲，保留刚收到的信道观测。 */
        float snr = inst->stats.snr_db;
        inst_reset_link_state(inst);
        inst->snr_ema = inst->stats.snr_ema = inst->stats.snr_db = snr;
        inst->snr_ready = 1;
        inst->tail_pending = inst->config.lead_out;
    }
    inst->hs_pending = action == ATCP_HS_SEND || !hs->initiator;
    if (action == ATCP_HS_OPEN || action == ATCP_HS_REPLACE)
        inst_connected(inst, now);
}

static void inst_request_ack(atcp_instance_t *inst, uint32_t now, int repeat)
{
    if (!inst->ack_pending) inst->ack_queued = now;
    inst->ack_pending = ATCP_TRUE;
    inst->ack_repeats = repeat && inst->config.ack_repeat > 1 ? inst->config.ack_repeat - 1 : 0;
}

/* ARQ 最多交付一个接收窗口，直接写入实例缓冲区。 */
static void inst_fill_rx_buffer(atcp_instance_t *inst)
{
    if (inst->rx_data_len == 0 && atcp_arq_receiver_has_complete(&inst->arq_receiver)) {
        atcp_arq_receiver_get_ordered(&inst->arq_receiver, inst->rx_data_buf, &inst->rx_data_len);
        inst->rx_data_pos = 0;
        /* 已经确认但尚未交付的码字占据接收槽位。应用读走后通告新边界。 */
        if (inst->advertised_bitmap &&
            ((inst->advertised_bitmap & 0x80u) ||
             (uint16_t)(inst->arq_receiver.expected_seq - inst->advertised_base) >= ATCP_ARQ_RX_WINDOW / 2)) {
            inst_request_ack(inst, inst->platform.get_time_ms(inst->platform.user_data),
                             inst->advertised_bitmap == 0xff);
        }
    }
}

static void inst_apply_rate(atcp_instance_t *inst, int order)
{
    if (!inst->config.adaptive_modulation || order == inst->current_qam_order ||
        atcp_qam_code(order) < 0 || order > inst->max_order) return;
    inst->current_qam_order = order;
    inst->diagnostics.rate_changes++;
}

static void inst_apply_ack(atcp_instance_t *inst, const uint8_t *data, uint32_t now)
{
    atcp_ack_data_t ack;
    if (atcp_ack_decode(data, ATCP_ACK_DATA_SIZE, &ack) == ATCP_OK &&
        atcp_ack_dedup_check(&inst->ack_dedup, &ack))
        atcp_arq_sender_process_ack(&inst->arq_sender, ack.bitmap, ack.base_seq, now);
}

static void inst_process_received_frame(atcp_instance_t *inst,
                                        const atcp_frame_header_t *header,
                                        const uint8_t *data, int data_len,
                                        uint32_t now)
{
    if (header->type == ATCP_FRAME_HANDSHAKE) {
        inst_process_handshake(inst, header, data, data_len, now);
        return;
    }
    if (inst->state != ATCP_STATE_CONNECTED) return;

    switch (header->type) {
    case ATCP_FRAME_DATA: {
        atcp_arq_receiver_t *rx = &inst->arq_receiver;
        int offset = (uint16_t)(header->seq - rx->expected_seq);
        int duplicate = offset >= ATCP_ARQ_RX_WINDOW || (rx->rx_bitmap & (1u << offset));
        if (header->flags & ATCP_FLAG_DATA_ACK) {
            if (!(inst->diagnostics.negotiated_features & ATCP_FEATURE_PIGGYBACK_ACK)) return;
            inst_apply_ack(inst, data, now);
            if (header->flags & ATCP_FLAG_DATA_RATE)
                inst_apply_rate(inst, atcp_qam_order((header->flags >> 4) & 7));
            data += ATCP_ACK_DATA_SIZE;
            data_len -= ATCP_ACK_DATA_SIZE;
        }
        if (!duplicate && atcp_arq_receiver_process(rx, data, data_len, header->seq, header->flags) == ATCP_OK) {
            if (rx->pending_ack_count == 1) inst->ack_started = now;
            inst->stats.frames_received++;
            if (inst->consecutive_success < SUCCESS_UPGRADE_THRESHOLD * 2)
                inst->consecutive_success++;
        }
        /* 短写期间合并 ACK，真正发送时再读取最新的累计序号与位图。 */
        if (duplicate || atcp_arq_receiver_should_ack(rx, ACK_DELAY_THRESHOLD)) {
            inst_request_ack(inst, now, duplicate);
            inst->ack_seq = header->seq;
        }
        inst_fill_rx_buffer(inst);
        inst->stats.consecutive_data_failures = 0;
        break;
    }
    case ATCP_FRAME_ACK: {
        if (header->flags & ATCP_FLAG_RATE_VALID)
            inst_apply_rate(inst, atcp_qam_order(header->flags & 7));
        inst_apply_ack(inst, data, now);
        break;
    }
    case ATCP_FRAME_RATE_CHANGE: {
        int order = atcp_qam_order(data[0]);
        if (atcp_qam_code(order) < 0 || order > inst->max_order) return;
        inst_apply_rate(inst, order);
        break;
    }
    case ATCP_FRAME_HEARTBEAT:
        if (header->flags & ATCP_FLAG_WINDOW_PROBE)
            inst_request_ack(inst, now, 0);
        break;
    default:
        return;
    }
    /* 心跳或 ACK 解码成功不能掩盖连续的数据帧失败。 */
    atcp_heartbeat_rx_update(&inst->heartbeat, now);
}

/* ================================================================
 * 公开API实现
 * ================================================================ */

atcp_status_t atcp_check_abi(uint32_t version, size_t config_size, size_t platform_size,
                             size_t stats_size, size_t diagnostics_size)
{
    if (version != ATCP_ABI_VERSION || config_size != sizeof(atcp_config_t) ||
        platform_size != sizeof(atcp_platform_t) || stats_size != sizeof(atcp_stats_t) ||
        diagnostics_size != sizeof(atcp_diagnostics_t)) return ATCP_ERR_INVALID_PARAM;
    return ATCP_OK;
}

atcp_instance_t *atcp_create(const atcp_config_t *config, const atcp_platform_t *platform)
{
    if (!platform) return NULL;
    atcp_config_t cfg = config ? *config : atcp_config_default();
    inst_layout_t layout;
    if (inst_layout(&cfg, &layout) != ATCP_OK) {
        inst_log(platform, ATCP_ERR_INVALID_PARAM, "Invalid ATCP configuration");
        return NULL;
    }
    if (!platform->audio_write || !platform->audio_read || !platform->get_time_ms ||
        (!!platform->allocate != !!platform->deallocate)) {
        inst_log(platform, ATCP_ERR_INVALID_PARAM, "Invalid ATCP platform callbacks");
        return NULL;
    }

    void *memory;
    if (platform->allocate) {
        memory = platform->allocate(layout.bytes, platform->user_data);
    } else {
#ifdef ATCP_NO_HEAP
        inst_log(platform, ATCP_ERR_INVALID_PARAM, "ATCP_NO_HEAP requires platform allocators");
        return NULL;
#else
        memory = malloc(layout.bytes);
#endif
    }
    if (!memory) {
        inst_log(platform, ATCP_ERR_NO_MEMORY, "ATCP instance allocation failed");
        return NULL;
    }

    /* 实例包含 float，尾部有足够的对齐。音频区先写后读，无需清零整个内存池。 */
    atcp_instance_t *inst = (atcp_instance_t *)memory;
    memset(inst, 0, sizeof(*inst));
    inst->config = cfg;
    inst->platform = *platform;
    inst->diagnostics.instance_bytes = layout.bytes;
    inst->hs_retx_ms = layout.hs_retx_ms;
    inst->hs_timeout_ms = max_ms(CONNECT_TIMEOUT_MS, 3u * inst->hs_retx_ms);
    inst->read_budget = layout.read_budget;
    float *storage = (float *)(inst + 1);
    inst->audio_out_buf = storage + 3 * layout.samples;
    float *sync = inst->audio_out_buf + layout.samples * cfg.tx_channels;

    atcp_status_t rc = atcp_ringbuf_init(&inst->audio_in, storage, 3 * layout.samples);
    if (rc == ATCP_OK) rc = atcp_rs_init(&inst->rs, cfg.rs_nsym);
    if (rc == ATCP_OK)
        rc = atcp_frame_sync_init(&inst->frame_sync, &cfg, sync, 2 * (size_t)layout.samples);
    if (rc != ATCP_OK) {
        inst_log(platform, rc, "ATCP initialization failed");
        atcp_destroy(inst);
        return NULL;
    }
    atcp_crc32_init();
    atcp_agc_init(&inst->agc, 0.5f);
    atcp_heartbeat_init(&inst->heartbeat, (uint32_t)cfg.heartbeat_interval_ms,
                        (uint32_t)cfg.heartbeat_timeout_ms);
    atcp_arq_sender_init(&inst->arq_sender, ATCP_ARQ_RX_WINDOW, layout.ack_timeout_ms,
                         cfg.max_ack_miss);
    inst_reset_link_state(inst);
    inst->state = ATCP_STATE_IDLE;
    return inst;
}

void atcp_destroy(atcp_instance_t *inst)
{
    if (!inst) return;
    if (inst->platform.deallocate)
        inst->platform.deallocate(inst, inst->platform.user_data);
#ifndef ATCP_NO_HEAP
    else
        free(inst);
#endif
}

static atcp_status_t inst_begin(atcp_instance_t *inst, atcp_bool_t initiator)
{
    if (!inst) return ATCP_ERR_INVALID_PARAM;
    if (inst->state != ATCP_STATE_IDLE && inst->state != ATCP_STATE_DISCONNECTED)
        return ATCP_ERR_BUSY;
    inst->is_initiator = initiator;
    inst->diagnostics.last_error = ATCP_OK;
    inst->reconnect_attempts = 0;
    return inst_start_handshake(inst, inst->platform.get_time_ms(inst->platform.user_data));
}

atcp_status_t atcp_connect(atcp_instance_t *inst)
{
    return inst_begin(inst, ATCP_TRUE);
}

atcp_status_t atcp_accept(atcp_instance_t *inst)
{
    return inst_begin(inst, ATCP_FALSE);
}

atcp_status_t atcp_disconnect(atcp_instance_t *inst)
{
    if (!inst) return ATCP_ERR_INVALID_PARAM;
    inst_reset_link_state(inst);
    inst->state = ATCP_STATE_DISCONNECTED;
    return ATCP_OK;
}

atcp_status_t atcp_reset(atcp_instance_t *inst)
{
    if (!inst) return ATCP_ERR_INVALID_PARAM;
    inst_reset_link_state(inst);
    inst->reconnect_attempts = 0;
    memset(&inst->stats, 0, sizeof(inst->stats));
    uint64_t bytes = inst->diagnostics.instance_bytes;
    memset(&inst->diagnostics, 0, sizeof(inst->diagnostics));
    inst->diagnostics.instance_bytes = bytes;
    inst->state = ATCP_STATE_IDLE;
    return ATCP_OK;
}

atcp_status_t atcp_send(atcp_instance_t *inst, const uint8_t *data, size_t len)
{
    if (!inst || !data || len == 0) return ATCP_ERR_INVALID_PARAM;
    if (inst->state != ATCP_STATE_CONNECTED) return ATCP_ERR_NOT_CONNECTED;
    if (len > sizeof(inst->tx_data_buf)) return ATCP_ERR_BUFFER_FULL;
    if (inst->tx_data_len > 0) return ATCP_ERR_BUSY;

    memcpy(inst->tx_data_buf, data, len);
    inst->tx_queued = inst->platform.get_time_ms(inst->platform.user_data);
    inst->tx_data_len = (int)len;
    inst->tx_data_pos = 0;
    return ATCP_OK;
}

atcp_status_t atcp_recv(atcp_instance_t *inst, uint8_t *buf, size_t buf_len, size_t *received)
{
    if (!received) return ATCP_ERR_INVALID_PARAM;
    *received = 0;
    if (!inst || !buf || !buf_len) return ATCP_ERR_INVALID_PARAM;
    if (inst->state != ATCP_STATE_CONNECTED) return ATCP_ERR_NOT_CONNECTED;

    inst_fill_rx_buffer(inst);
    size_t avail = (size_t)(inst->rx_data_len - inst->rx_data_pos);
    if (!avail) return ATCP_ERR_BUFFER_EMPTY;

    size_t copy = avail < buf_len ? avail : buf_len;
    memcpy(buf, &inst->rx_data_buf[inst->rx_data_pos], copy);
    inst->rx_data_pos += (int)copy;
    inst->total_rx_bytes += copy;
    *received = copy;

    if (inst->rx_data_pos >= inst->rx_data_len) {
        inst->rx_data_len = 0;
        inst->rx_data_pos = 0;
        inst_fill_rx_buffer(inst);
    }

    return ATCP_OK;
}

/* 保持最后一个训练符号、信令和数据的增益一致。逐采样跟踪数据峰值
 * 会改变帧内星座幅度，导致即使无噪声，256-QAM 也可能无法解码。 */
static int inst_fft_guard(const atcp_config_t *cfg)
{
    /* FFT 窗口略提前，给重采样取整及帧尾时钟漂移留出余量。 */
    return min_int(4, cfg->cp_len / 4);
}

static atcp_status_t inst_demodulate(const atcp_instance_t *inst, const float *samples,
                                     atcp_complex_t *rx, int n_subs)
{
    float gain = atcp_agc_get_gain(&inst->agc);
    atcp_config_t cfg = inst->config;
    cfg.cp_len -= inst_fft_guard(&cfg);
    atcp_status_t rc = atcp_ofdm_demodulate_clock(samples, &cfg, rx, n_subs, inst->rx_sample_error);
    if (rc != ATCP_OK) return rc;
    for (int i = 0; i < n_subs; i++) {
        rx[i].re *= gain;
        rx[i].im *= gain;
    }
    return ATCP_OK;
}

/* 同步后不再更新相关器。环形区内至多一个符号跨越末尾，
 * 只在这个符号上复用同步延迟线作连续 FFT 输入。 */
static const float *inst_symbol(atcp_instance_t *inst, int offset, int length)
{
    const float *data;
    if (atcp_ringbuf_read_span(&inst->audio_in, offset, &data) >= length) return data;
    float *scratch = inst->frame_sync.delay_buf;
    if (atcp_ringbuf_peek(&inst->audio_in, scratch, length, offset) != ATCP_OK) return NULL;
    return scratch;
}

/* 镜像区在 FFT 完成后才可写。每次先解调训练、再解调信令，最后把
 * 对齐前的两份信道观测分别留在实例和 FFT 正频区。细化时沿用已验证的信令。 */
static atcp_status_t inst_observe_channel(atcp_instance_t *inst, const float *training,
                                          const float *sig, atcp_complex_t *rx,
                                          atcp_complex_t *ref, int n_subs, uint8_t *header)
{
    const atcp_config_t *cfg = &inst->config;
    atcp_status_t rc = inst_demodulate(inst, training, rx, n_subs);
    if (rc != ATCP_OK) return rc;
    atcp_training_generate(cfg->train_seed, n_subs, ref);
    rc = atcp_channel_estimate(rx, ref, n_subs, inst->channel_h);
    if (rc != ATCP_OK) return rc;
    rc = inst_demodulate(inst, sig, rx, n_subs);
    if (rc != ATCP_OK) return rc;
    if (!inst->rx_plan.order) {
        float confidence = atcp_signal_read(rx, inst->channel_h, n_subs, header);
        if (confidence < 0.50f || (!inst->session && *header != ATCP_SIGNAL_HANDSHAKE) ||
            atcp_frame_plan_decode(cfg, *header, inst->max_order, inst->max_words,
                                   inst->pilot_interval, &inst->rx_plan) != ATCP_OK)
            return ATCP_ERR_SYNC_FAIL;
    }
    atcp_signal_build(*header, ref, n_subs);
    return atcp_channel_estimate(rx, ref, n_subs, rx);
}

static atcp_status_t inst_read_signal(atcp_instance_t *inst, int symbol_samples, int n_subs)
{
    const atcp_config_t *cfg = &inst->config;
    int n_train = min_int(cfg->n_train, 2);
    /* 窄带时用更长的观测间隔，避免噪声诱发的微小斜率在几十个数据符号上累积。 */
    int separation = n_train >= 2 && n_subs < 128 && cfg->sub_high <= 200 ? 2 : 1;
    const float *first = inst_symbol(inst, 0, symbol_samples);
    const float *training = n_train == separation ? first :
                            inst_symbol(inst, (n_train - separation) * symbol_samples, symbol_samples);
    const float *sig = inst_symbol(inst, n_train * symbol_samples, symbol_samples);
    if (!first || !training || !sig) return ATCP_ERR_BUFFER_EMPTY;
    atcp_complex_t *ref;
    atcp_complex_t *rx = atcp_ofdm_bins(cfg, &ref);
    if (!rx) return ATCP_ERR_INVALID_PARAM;
    atcp_complex_t *h = inst->channel_h;
    uint8_t header = 0;
    /* 在整帧内冻结增益，训练、信令和数据使用完全相同的尺度。 */
    inst->rx_sample_error = 0;
    atcp_agc_track(&inst->agc, first, symbol_samples);
    atcp_status_t rc = inst_observe_channel(inst, training, sig, rx, ref, n_subs, &header);
    if (rc != ATCP_OK) return rc;
    float slope = atcp_sfo_fit(h, rx, n_subs, cfg->sub_low) / separation;
    float ppm = slope * 1e6f * cfg->n_fft / (6.283185307f * symbol_samples);
    if (fabsf(ppm) > 400.0f) return ATCP_ERR_SYNC_FAIL;
    /* 在高阶数据或干净链路上细化估计。低阶、低 SNR 下避免把测量噪声变成采样抖动。 */
    if (fabsf(ppm) >= 8.0f && (inst->rx_plan.order >= 256 ||
        (inst->config.adaptive_modulation && inst->snr_ema > 24.0f))) {
        inst->rx_sample_error = ppm * 1e-6f;
        rc = inst_observe_channel(inst, training, sig, rx, ref, n_subs, &header);
        if (rc != ATCP_OK) return rc;
        slope = atcp_sfo_fit(h, rx, n_subs, cfg->sub_low) / separation;
        ppm = slope * 1e6f * cfg->n_fft / (6.283185307f * symbol_samples);
        if (fabsf(ppm) > 400.0f) return ATCP_ERR_SYNC_FAIL;
        inst->rx_sample_error = ppm * 1e-6f;
    }
    if (n_subs < 128) {
        int n = min_int(inst->clock_observations + 1, 8);
        inst->rx_clock_ppm += (ppm - inst->rx_clock_ppm) / n;
        inst->clock_observations = n;
        ppm = inst->rx_clock_ppm;
        slope = ppm * (6.283185307f * symbol_samples) / (1e6f * cfg->n_fft);
        if (inst->rx_sample_error != 0) inst->rx_sample_error = ppm * 1e-6f;
    }
    inst->rx_phase_step = slope;
    atcp_sfo_rotate(h, n_subs, cfg->sub_low, slope * separation);
    float snr = atcp_channel_combine(h, rx, n_subs);
    if (!isfinite(snr) || snr < 0) return ATCP_ERR_SYNC_FAIL;
    if (cfg->window_size > 1 && snr < 38.0f) {
        /* 消除提前开窗引起的确定性相位，再平滑低信噪比观测，最后复原相位。 */
        float phase = 6.283185307f * inst_fft_guard(cfg) / cfg->n_fft;
        atcp_sfo_rotate(h, n_subs, cfg->sub_low, phase);
        rc = atcp_channel_smooth(h, n_subs, cfg->window_size, ref);
        if (rc != ATCP_OK) return rc;
        atcp_sfo_rotate(h, n_subs, cfg->sub_low, -phase);
    }
    float alpha = inst->snr_ready ? SNR_EMA_ALPHA : 1.0f;
    inst->diagnostics.clock_offset_ppm += alpha * (ppm - inst->diagnostics.clock_offset_ppm);
    inst->snr_ema += alpha * (snr - inst->snr_ema);
    inst->snr_ready = 1;
    inst->stats.snr_db = snr;
    inst->stats.snr_ema = inst->snr_ema;
    return ATCP_OK;
}

/* 逐符号解调，跨符号保留位游标，9 位和 11 位星座不插入字节填充。 */
static atcp_status_t inst_read_symbol(atcp_instance_t *inst, const float *data, int subs)
{
    const atcp_config_t *cfg = &inst->config;
    const atcp_frame_plan_t *plan = &inst->rx_plan;
    int bytes = plan->words * plan->bytes_per_word;
    int i = inst->rx_symbol;
    atcp_complex_t *rx = atcp_ofdm_bins(cfg, NULL);
    if (!rx) return ATCP_ERR_INVALID_PARAM;
    atcp_status_t rc = inst_demodulate(inst, data, rx, subs);
    if (rc != ATCP_OK) return rc;
    rc = atcp_channel_equalize(rx, inst->channel_h, subs, rx);
    if (rc != ATCP_OK) return rc;
    atcp_sfo_rotate(rx, subs, cfg->sub_low, -(i + 1) * inst->rx_phase_step);
    atcp_burst_track_pilots(rx, subs, cfg->sub_low, plan->pilots, i);
    atcp_burst_slice(rx, subs, atcp_qam_profile(plan->order), plan->pilots,
                     inst->rx_coded, bytes, &inst->rx_bit);
    if (++inst->rx_symbol == plan->data_symbols) {
        if (inst->rx_bit != bytes * 8) return ATCP_ERR_SYNC_FAIL;
        atcp_burst_scramble(inst->rx_coded, bytes, plan->signal);
    }
    return ATCP_OK;
}

static void inst_decode_failed(atcp_instance_t *inst, uint32_t now)
{
    if (inst->stats.consecutive_data_failures < 100) inst->stats.consecutive_data_failures++;
    inst->consecutive_success = 0;
    if (inst->config.adaptive_modulation &&
        inst->stats.consecutive_data_failures >= CRC_FAIL_DEGRADE_THRESHOLD && inst->rx_recommended_order > 4) {
        int failed = inst->rx_recommended_order;
        int ceiling = atcp_qam_order(atcp_qam_code(failed) - 1);
        inst->rx_recommended_order = atcp_rate_select(&inst->config, inst->snr_ema, ceiling, inst->max_words);
        inst->pending_rate_notify = inst->rx_recommended_order;
        inst->stats.consecutive_data_failures = 0;
        /* 记住失败阶，重复失败时延长再次探测的退避时间。 */
        if (failed == inst->rate_probe_fail_order && inst->rate_probe_ms > 0) {
            inst->rate_probe_ms *= 2;
            if (inst->rate_probe_ms > 60000) inst->rate_probe_ms = 60000;
        } else {
            inst->rate_probe_fail_order = failed;
            inst->rate_probe_ms = 8000;
        }
        inst->rate_probe_block_until = now + inst->rate_probe_ms;
    }
}

static void inst_process_words(atcp_instance_t *inst, const atcp_frame_plan_t *plan,
                               const uint8_t *coded, uint32_t now)
{
    for (int i = 0; i < plan->words; i++) {
        atcp_frame_header_t header;
        uint8_t decoded[ATCP_CODEWORD_BYTES];
        int len = 0;
        atcp_status_t rc = atcp_rs_decode_short(&inst->rs, coded + i * plan->bytes_per_word,
                                                plan->bytes_per_word, decoded, &len);
        int handshake = plan->kind == ATCP_BURST_HANDSHAKE;
        if (rc == ATCP_OK) {
            uint32_t session = handshake ? 0 : inst->session;
            rc = atcp_frame_parse_session(session, decoded, len, &header);
            if (rc == ATCP_ERR_CRC_FAIL && session) inst->diagnostics.session_drops++;
        }
        if (rc == ATCP_OK) {
            if (handshake != (header.type == ATCP_FRAME_HANDSHAKE) ||
                (plan->kind == ATCP_BURST_DATA) != (header.type == ATCP_FRAME_DATA))
                continue;
            inst_process_received_frame(inst, &header, decoded + ATCP_FRAME_HEADER_SIZE, header.payload_len, now);
        } else if (handshake) {
            inst->diagnostics.handshake_failures++;
        } else if (inst->state == ATCP_STATE_CONNECTED) {
            if (plan->kind == ATCP_BURST_CONTROL) inst->diagnostics.control_failures++;
            else {
                inst->diagnostics.data_failures++;
                inst_decode_failed(inst, now);
            }
        }
    }
}

/* 同步器的 sample_count 以当前队首为基准。跨环形区末尾时分段输入，
 * 没有命中时只保留最后一个符号，不移动也不重新扫描已检查的采样。 */
static atcp_status_t inst_find_training(atcp_instance_t *inst)
{
    atcp_ringbuf_t *rb = &inst->audio_in;
    atcp_frame_sync_t *sync = &inst->frame_sync;
    const float *data;
    int length;
    while ((length = atcp_ringbuf_read_span(rb, sync->sample_count, &data)) > 0) {
        atcp_status_t rc = atcp_frame_sync_feed_batch(sync, data, length);
        if (rc != ATCP_OK) return rc;
        if (atcp_frame_sync_detected(sync)) {
            /* 估计只需信令前最近的一至两个训练符号。更长的训练可分批跳过。 */
            int n = inst->config.n_train;
            inst->rx_skip = (n - min_int(n, 2)) * sync->train_len;
            return atcp_ringbuf_discard(rb, atcp_frame_sync_get_offset(sync));
        }
    }
    return atcp_ringbuf_discard(rb, atcp_frame_sync_trim(sync));
}

/* 每次循环消费一段采样，或等待下一批。最多保留两个训练符号和一个信令符号。 */
static atcp_status_t inst_process_input(atcp_instance_t *inst, uint32_t now)
{
    const atcp_config_t *cfg = &inst->config;
    atcp_ringbuf_t *rb = &inst->audio_in;
    int samples = inst->frame_sync.train_len;
    int subs = atcp_ofdm_num_subcarriers(cfg);
    int prefix = (min_int(cfg->n_train, 2) + 1) * samples;
    while (rb->count) {
        atcp_status_t rc;
        if (!atcp_frame_sync_detected(&inst->frame_sync)) {
            rc = inst_find_training(inst);
            if (rc != ATCP_OK || !atcp_frame_sync_detected(&inst->frame_sync)) return rc;
        }
        if (inst->rx_skip) {
            int skip = min_int(rb->count, inst->rx_skip);
            atcp_ringbuf_discard(rb, skip);
            inst->rx_skip -= skip;
            continue;
        }
        if (!inst->rx_plan.order) {
            if (rb->count < prefix) return ATCP_OK;
            rc = inst_read_signal(inst, samples, subs);
            if (rc != ATCP_OK) {
                inst->rx_plan.order = 0;
                atcp_ringbuf_discard(rb, samples);
                atcp_frame_sync_reset(&inst->frame_sync);
                if (rc != ATCP_ERR_SYNC_FAIL) return rc;
                inst->diagnostics.sync_failures++;
                continue;
            }
            inst->rx_bit = inst->rx_symbol = 0;
            atcp_ringbuf_discard(rb, prefix);
            continue;
        }

        int length = samples;
        if (inst->rx_symbol + 1 == inst->rx_plan.data_symbols) length -= inst_fft_guard(cfg);
        if (rb->count < length) return ATCP_OK;
        const float *data = inst_symbol(inst, 0, length);
        if (!data) return ATCP_ERR_BUFFER_EMPTY;
        rc = inst_read_symbol(inst, data, subs);
        atcp_ringbuf_discard(rb, length);
        if (rc != ATCP_OK || inst->rx_symbol == inst->rx_plan.data_symbols) {
            atcp_frame_plan_t plan = inst->rx_plan;
            inst->rx_plan.order = 0;
            atcp_frame_sync_reset(&inst->frame_sync);
            if (rc != ATCP_OK) return rc;
            inst_process_words(inst, &plan, inst->rx_coded, now);
        }
    }
    return ATCP_OK;
}

static atcp_status_t inst_receive(atcp_instance_t *inst, uint32_t now)
{
    int budget = inst->read_budget;
    /* 每轮最多接收一个最长物理帧。连续区满时可继续读，遇到短读立即让出。 */
    for (int reads = 0; budget > 0 && reads < 128; reads++) {
        float *dst;
        int space = min_int(budget, atcp_ringbuf_write_span(&inst->audio_in, &dst));
        if (!space) return ATCP_ERR_BUFFER_FULL;
        int got = inst->platform.audio_read(dst, space, 1, inst->platform.user_data);
        if (got < 0 || got > space) return ATCP_ERR_IO;
        if (!got) break;
        for (int i = 0; i < got; i++)
            if (!isfinite(dst[i])) return ATCP_ERR_IO;
        atcp_status_t rc = atcp_ringbuf_commit(&inst->audio_in, got);
        if (rc != ATCP_OK) return rc;
        rc = inst_process_input(inst, now);
        if (rc != ATCP_OK) return rc;
        budget -= got;
        if (got < space) break;
    }
    return ATCP_OK;
}

static atcp_status_t inst_encode_frame(atcp_instance_t *inst, atcp_frame_type_t type, uint16_t seq,
                                       const uint8_t *data, int len, uint8_t flags)
{
    uint8_t payload[ATCP_CODEWORD_BYTES];
    int size = 0;
    atcp_status_t rc = atcp_frame_build_session(inst->session, type, seq, data, (uint16_t)len, flags,
                                                payload, (int)sizeof(payload), &size);
    if (rc != ATCP_OK) return rc;
    /* 控制帧也必须在数据阶数过高、需要反馈降阶时可解。 */
    int order = 4;
    atcp_burst_kind_t kind = ATCP_BURST_CONTROL;
    if (type == ATCP_FRAME_DATA) {
        atcp_arq_sender_t *sender = &inst->arq_sender;
        kind = ATCP_BURST_DATA;
        if (!inst->config.adaptive_modulation || !sender->max_ack_miss ||
            sender->ack_miss_count < sender->max_ack_miss)
            order = inst->current_qam_order;
    }
    rc = inst_encode_single(inst, payload, size, order, kind);
    if (rc != ATCP_OK) return rc;
    inst->audio_out_type = type;
    if (type == ATCP_FRAME_DATA) inst->diagnostics.last_data_order = order;
    inst->audio_out_seq = seq;
    return ATCP_OK;
}

static void inst_ack_encoded(atcp_instance_t *inst, uint32_t now)
{
    inst->advertised_bitmap = atcp_arq_receiver_generate_bitmap(&inst->arq_receiver, &inst->advertised_base);
    inst->ack_pending = ATCP_FALSE;
    inst->ack_sent = now;
    inst->pending_rate_notify = 0;
    uint32_t wait = now - inst->ack_queued;
    if (wait > inst->diagnostics.max_ack_wait_ms) inst->diagnostics.max_ack_wait_ms = wait;
}

static atcp_status_t inst_write_ack(const atcp_instance_t *inst, uint8_t *bytes)
{
    atcp_ack_data_t ack;
    int len = 0;
    ack.base_seq = inst->arq_receiver.expected_seq;
    ack.bitmap = inst->arq_receiver.rx_bitmap;
    return atcp_ack_encode(&ack, bytes, &len);
}

static atcp_status_t inst_prepare_data(atcp_instance_t *inst, uint32_t now, int piggyback)
{
    atcp_arq_sender_t *sender = &inst->arq_sender;
    int remaining = inst->tx_data_len - inst->tx_data_pos;
    int capacity = atcp_frame_capacity(&inst->config);
    int order = inst->current_qam_order;
    int words = min_int(atcp_frame_word_limit(&inst->config, order, inst->max_words),
                        atcp_arq_sender_available(sender));
    words = min_int(words, (remaining + capacity - 1) / capacity);
    if (words <= 0) return ATCP_OK;
    int prefix = piggyback ? ATCP_ACK_DATA_SIZE : 0;
    int carried = min_int(remaining + prefix, words * capacity);
    if (inst->config.adaptive_modulation)
        order = atcp_rate_for_payload(&inst->config, order, words, carried);
    atcp_frame_plan_t plan;
    atcp_status_t rc = atcp_frame_plan(&inst->config, ATCP_BURST_DATA,
                                       order, words, carried, inst->pilot_interval, &plan);
    if (rc != ATCP_OK) return rc;
    uint8_t payload[ATCP_CODEWORD_BYTES];
    int pos = inst->tx_data_pos;
    /* 只给首码字捎带 ACK，重传窗口始终仅保存原始应用数据。 */
    int sizes[ATCP_MAX_CODEWORDS];
    uint8_t marks[ATCP_MAX_CODEWORDS];
    for (int i = 0; i < words; i++) {
        uint8_t combined[ATCP_ARQ_MAX_BLOCK_SIZE];
        const uint8_t *body = inst->tx_data_buf + pos;
        int extra = i == 0 ? prefix : 0;
        int chunk = min_int(capacity - extra, inst->tx_data_len - pos);
        uint8_t flags = pos + chunk == inst->tx_data_len ? ATCP_FLAG_LAST_BLOCK : 0;
        sizes[i] = chunk;
        marks[i] = flags;
        if (extra) {
            rc = inst_write_ack(inst, combined);
            if (rc != ATCP_OK) return rc;
            memcpy(combined + extra, body, (size_t)chunk);
            body = combined;
            flags |= ATCP_FLAG_DATA_ACK;
            if (inst->config.adaptive_modulation)
                flags |= (uint8_t)(ATCP_FLAG_DATA_RATE | (atcp_qam_code(inst->rx_recommended_order) << 4));
        }
        int len = 0;
        rc = atcp_frame_build_session(inst->session, ATCP_FRAME_DATA, (uint16_t)(sender->next_seq + i),
                                      body, (uint16_t)(chunk + extra), flags, payload, (int)sizeof(payload), &len);
        if (rc != ATCP_OK) return rc;
        rc = atcp_rs_encode_short(&inst->rs, payload, len, inst->tx_coded + i * plan.bytes_per_word,
                                   plan.bytes_per_word);
        if (rc != ATCP_OK) return rc;
        pos += chunk;
    }
    rc = inst_queue_burst(inst, &plan);
    if (rc != ATCP_OK) return rc;
    inst->audio_out_type = ATCP_FRAME_DATA;
    inst->audio_out_seq = sender->next_seq;
    pos = inst->tx_data_pos;
    for (int i = 0; i < words; i++) {
        int chunk = sizes[i];
        uint8_t flags = marks[i];
        uint16_t seq = (uint16_t)(sender->next_seq + i);
        rc = atcp_arq_sender_submit_flags(sender, inst->tx_data_buf + pos, chunk, seq, flags);
        if (rc != ATCP_OK) {
            for (int j = 0; j < i; j++)
                sender->window[(sender->next_seq + j) % ATCP_ARQ_MAX_WINDOW].valid = ATCP_FALSE;
            inst->tx_plan.order = 0;
            return rc;
        }
        pos += chunk;
    }
    inst->diagnostics.last_data_order = order;
    if (piggyback) {
        inst_ack_encoded(inst, now);
        inst->diagnostics.piggyback_acks++;
    }
    if (!inst->tx_data_pos && now - inst->tx_queued > inst->diagnostics.max_tx_wait_ms)
        inst->diagnostics.max_tx_wait_ms = now - inst->tx_queued;
    inst->tx_data_pos = pos;
    if (pos == inst->tx_data_len) inst->tx_data_len = inst->tx_data_pos = 0;
    inst->stats.frames_sent += (uint32_t)words;
    return ATCP_OK;
}

/* 仅在输出缓冲空闲时选择一帧，重传保留原帧的 LAST_BLOCK 等标志。 */
static atcp_status_t inst_prepare_output(atcp_instance_t *inst, uint32_t now)
{
    atcp_arq_sender_t *sender = &inst->arq_sender;
    atcp_arq_block_t retx;
    atcp_status_t rc;

    if (inst->challenge_pending || inst->hs_pending ||
        (inst->state == ATCP_STATE_CONNECTING && inst->handshake.state != ATCP_HS_WAIT_HELLO &&
         now - inst->hs_tx_time >= inst->hs_retx_ms))
        return inst_prepare_handshake(inst);
    if (inst->state != ATCP_STATE_CONNECTED) return ATCP_OK;

    if (!inst->ack_pending && inst->arq_receiver.pending_ack_count > 0 &&
        now - inst->ack_started >= (uint32_t)min_int(120, inst->config.ack_timeout_ms / 4))
        inst_request_ack(inst, now, 0);
    if (!inst->ack_pending && inst->ack_repeats > 0 && now - inst->ack_sent >= 150u) {
        inst->ack_repeats--;
        inst->ack_pending = ATCP_TRUE;
        inst->ack_queued = now;
    }
    /* 双向饱和时，长 ACK 可能比一帧数据更久。相邻两个 ACK 间给可发数据一次机会。 */
    int defer_ack = inst->audio_out_type == ATCP_FRAME_ACK && inst->tx_data_len &&
                    !atcp_arq_sender_window_full(sender) &&
                    now - inst->ack_queued < sender->base_timeout_ms / 2;
    int piggyback = 0;
    if ((inst->diagnostics.negotiated_features & ATCP_FEATURE_PIGGYBACK_ACK) &&
        inst->ack_pending && inst->tx_data_len && !atcp_arq_sender_window_full(sender) &&
        now - inst->ack_queued < sender->base_timeout_ms / 2) {
        int capacity = atcp_frame_capacity(&inst->config);
        int remaining = inst->tx_data_len - inst->tx_data_pos;
        /* 不为捎带 ACK 给长度恰好填满码字的消息额外拆一个尾块。 */
        int tail = (remaining - 1) % capacity + 1;
        piggyback = tail + ATCP_ACK_DATA_SIZE <= capacity;
    }
    if (inst->ack_pending && !defer_ack && !piggyback) {
        uint8_t buf[ATCP_ACK_DATA_SIZE];
        rc = inst_write_ack(inst, buf);
        if (rc != ATCP_OK) return rc;
        /* 数据繁忙时在 ACK 中持续携带建议阶数，丢一帧反馈也能自愈。 */
        uint8_t flags = inst->config.adaptive_modulation ?
            (uint8_t)(ATCP_FLAG_RATE_VALID | atcp_qam_code(inst->rx_recommended_order)) : 0;
        rc = inst_encode_frame(inst, ATCP_FRAME_ACK, inst->ack_seq, buf, ATCP_ACK_DATA_SIZE, flags);
        if (rc == ATCP_OK) inst_ack_encoded(inst, now);
        return rc;
    }
    if (inst->pending_rate_notify && !piggyback) {
        uint8_t order = (uint8_t)atcp_qam_code(inst->pending_rate_notify);
        rc = inst_encode_frame(inst, ATCP_FRAME_RATE_CHANGE, 0, &order, 1, 0);
        if (rc == ATCP_OK) inst->pending_rate_notify = 0;
        return rc;
    }
    /* 对端暂停读取时不重发已确认数据。通告丢失后用心跳探测重新打开窗口。 */
    if (inst->tx_data_len && sender->base_seq == sender->next_seq &&
        atcp_arq_sender_window_full(sender) && now - inst->probe_time >= 500u) {
        rc = inst_encode_frame(inst, ATCP_FRAME_HEARTBEAT, 0, NULL, 0, ATCP_FLAG_WINDOW_PROBE);
        if (rc == ATCP_OK) {
            inst->probe_time = now;
            inst->diagnostics.window_probes++;
        }
        return rc;
    }
    if (atcp_heartbeat_need_probe(&inst->heartbeat, now) ||
        atcp_heartbeat_need_send(&inst->heartbeat, now)) {
        rc = inst_encode_frame(inst, ATCP_FRAME_HEARTBEAT, 0, NULL, 0, 0);
        if (rc == ATCP_OK && atcp_heartbeat_need_probe(&inst->heartbeat, now))
            inst->heartbeat.probe_sent = 1;
        return rc;
    }

    if (atcp_arq_sender_check_timeout(sender, now, &retx, 1)) {
        rc = inst_encode_frame(inst, ATCP_FRAME_DATA, retx.seq, retx.data, retx.data_len, retx.flags);
        if (rc == ATCP_OK) inst->stats.retransmit_count++;
        return rc;
    }
    if (sender->retry_exhausted) return inst_schedule_reconnect(inst, now);

    return inst->tx_data_len ? inst_prepare_data(inst, now, piggyback) : ATCP_OK;
}

/* 只有最后一个符号的最后一个采样被驱动接收，才启动超时和更新统计。 */
static void inst_finish_burst(atcp_instance_t *inst, uint32_t now)
{
    if (inst->audio_out_type == ATCP_FRAME_DATA) {
        inst->diagnostics.data_bursts++;
        for (int i = 0; i < inst->tx_plan.words; i++)
            atcp_arq_sender_mark_sent(&inst->arq_sender, (uint16_t)(inst->audio_out_seq + i), now);
    } else {
        inst->diagnostics.control_bursts++;
        if (inst->audio_out_type == ATCP_FRAME_HANDSHAKE) {
            inst->hs_tx_time = now;
            if (inst->audio_out_seq >= ATCP_HS_CONFIRM && inst->tail_pending) {
                inst->silence_samples = inst->tail_pending;
                inst->tail_pending = 0;
            }
        }
    }
    inst->tx_plan.order = 0;
    atcp_heartbeat_tx_update(&inst->heartbeat, now);
}

static atcp_status_t inst_transmit(atcp_instance_t *inst, uint32_t now)
{
    int channels = inst->config.tx_channels;
    /* 保持每轮至多发完三帧。限制极长前导静音或训练带来的单次工作量。
     * 驱动一旦短写就让出，下一轮仅续写尚未接收的后缀。 */
    for (int bursts = 0, writes = 0; bursts < 3 && writes < 128; writes++) {
        if (!inst->tx_plan.order && inst->silence_samples) {
            if (inst->handshake.state == ATCP_HS_WAIT_HELLO) return ATCP_OK;
            int count = min_int(inst->silence_samples, inst->frame_sync.train_len);
            memset(inst->audio_out_buf, 0, sizeof(float) * (size_t)count * channels);
            int written = inst->platform.audio_write(inst->audio_out_buf, count, channels, inst->platform.user_data);
            if (written < 0 || written > count) return ATCP_ERR_IO;
            inst->diagnostics.control_samples += written;
            inst->silence_samples -= written;
            if (written < count) return ATCP_OK;
            continue;
        }
        if (!inst->tx_plan.order) {
            atcp_status_t rc = inst_prepare_output(inst, now);
            if (rc != ATCP_OK || !inst->tx_plan.order) return rc;
        }
        if (!inst->audio_out_len) {
            atcp_status_t rc = inst_render_symbol(inst);
            if (rc != ATCP_OK) return rc;
        }
        int count = inst->audio_out_len - inst->audio_out_pos;
        int written = inst->platform.audio_write(inst->audio_out_buf + inst->audio_out_pos * channels,
                                                 count, channels, inst->platform.user_data);
        if (written < 0 || written > count) return ATCP_ERR_IO;
        if (inst->audio_out_type == ATCP_FRAME_DATA) inst->diagnostics.data_samples += written;
        else inst->diagnostics.control_samples += written;
        inst->audio_out_pos += written;
        if (written < count) return ATCP_OK;
        inst->audio_out_len = inst->audio_out_pos = 0;
        if (++inst->tx_symbol > inst->tx_plan.data_symbols) {
            inst_finish_burst(inst, now);
            bursts++;
        }
    }
    return ATCP_OK;
}

static void inst_update_rate(atcp_instance_t *inst, uint32_t now)
{
    if (!inst->config.adaptive_modulation) return;
    int rec = inst->rx_recommended_order;
    int desired = atcp_rate_select(&inst->config, inst->snr_ema, inst->max_order, inst->max_words);
    if (inst->rate_probe_fail_order && rec >= inst->rate_probe_fail_order &&
        inst->consecutive_success >= SUCCESS_UPGRADE_THRESHOLD * 2) {
        inst->rate_probe_fail_order = 0;
        inst->rate_probe_ms = 0;
    }
    if (desired > rec) {
        if (inst->consecutive_success < SUCCESS_UPGRADE_THRESHOLD) return;
        if (inst->rate_probe_fail_order && desired >= inst->rate_probe_fail_order &&
            (int32_t)(now - inst->rate_probe_block_until) < 0) {
            int cap = atcp_qam_order(atcp_qam_code(inst->rate_probe_fail_order) - 1);
            desired = atcp_rate_select(&inst->config, inst->snr_ema, cap, inst->max_words);
        }
    } else if (desired < rec) {
        /* 1 dB 回差，防止刚好位于切换门限时反复变档。 */
        int hold = atcp_rate_select(&inst->config, inst->snr_ema + 1.0f, rec, inst->max_words);
        if (hold == rec) return;
    }
    if (desired != rec) {
        inst->rx_recommended_order = desired;
        inst->consecutive_success = 0;
        inst->pending_rate_notify = desired;
    }
}

static atcp_status_t inst_tick(atcp_instance_t *inst)
{
    uint32_t now;
    atcp_status_t rc;
    if (inst->state == ATCP_STATE_IDLE || inst->state == ATCP_STATE_DISCONNECTED)
        return ATCP_OK;
    now = inst->platform.get_time_ms(inst->platform.user_data);

    if (inst->state == ATCP_STATE_RECONNECTING) {
        uint32_t backoff = (uint32_t)inst->config.reconnect_backoff_ms;
        for (int i = 0; i < inst->reconnect_attempts && backoff && backoff < 8000; i++)
            backoff *= 2;
        if (backoff > 8000) backoff = 8000;
        if (now - inst->reconnect_timer < backoff) return ATCP_OK;
        inst->reconnect_attempts++;
        inst->stats.reconnect_count++;
        return inst_start_handshake(inst, now);
    }

    rc = inst_receive(inst, now);
    if (rc != ATCP_OK) return rc;

    if (inst->state == ATCP_STATE_CONNECTING) {
        if (now - inst->connecting_since >= inst->hs_timeout_ms)
            return inst_schedule_reconnect(inst, now);
    }
    if (inst->state == ATCP_STATE_CONNECTED) {
        if (atcp_heartbeat_is_timeout(&inst->heartbeat, now))
            return inst_schedule_reconnect(inst, now);
        inst->stats.link_uptime_ms = now - inst->connect_time_ms;
        inst->stats.qam_order_current = inst->current_qam_order;
        inst->stats.link_quality_score = calc_link_quality(inst);
        inst->stats.rtt_ms_avg = atcp_arq_sender_get_rtt(&inst->arq_sender);
        inst->stats.ack_miss_count = (uint32_t)inst->arq_sender.ack_miss_count;
        if (inst->stats.link_uptime_ms > 0)
            inst->stats.throughput_bps = (float)inst->total_rx_bytes * 8000.0f / inst->stats.link_uptime_ms;
        inst_update_rate(inst, now);
    }
    return inst_transmit(inst, now);
}

atcp_status_t atcp_tick(atcp_instance_t *inst)
{
    if (!inst) return ATCP_ERR_INVALID_PARAM;
    atcp_status_t rc = inst_tick(inst);
    if (rc != ATCP_OK && (rc != ATCP_ERR_TIMEOUT || inst->diagnostics.last_error == ATCP_OK))
        inst_error(inst, rc, rc == ATCP_ERR_IO ? "Audio I/O failed" : "ATCP tick failed");
    return rc;
}

atcp_state_t atcp_get_state(const atcp_instance_t *inst)
{
    if (!inst) return ATCP_STATE_DISCONNECTED;
    return inst->state;
}

atcp_stats_t atcp_get_stats(const atcp_instance_t *inst)
{
    atcp_stats_t empty;
    memset(&empty, 0, sizeof(empty));
    if (!inst) return empty;
    return inst->stats;
}

int atcp_get_audio_buf_size(const atcp_instance_t *inst)
{
    if (!inst) return 0;
    /* 入口保留三个符号，出口一次最多两个声道各一个符号。 */
    return inst->audio_in.capacity;
}

int atcp_get_link_quality(const atcp_instance_t *inst)
{
    if (!inst) return 0;
    return calc_link_quality(inst);
}

atcp_status_t atcp_get_diagnostics(const atcp_instance_t *inst, atcp_diagnostics_t *out)
{
    if (!inst || !out) return ATCP_ERR_INVALID_PARAM;
    *out = inst->diagnostics;
    out->protocol_version = inst->state == ATCP_STATE_CONNECTED ? ATCP_PROTOCOL_VERSION : 0;
    out->session_id = inst->state == ATCP_STATE_CONNECTED ? inst->session : 0;
    if (!out->session_id) out->negotiated_features = 0;
    out->max_qam_order = inst->max_order;
    out->max_codewords = inst->max_words;
    out->tx_credit = inst->state == ATCP_STATE_CONNECTED ?
        atcp_arq_sender_available(&inst->arq_sender) : 0;
    return ATCP_OK;
}
