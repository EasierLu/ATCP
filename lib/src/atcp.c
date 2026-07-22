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
#include "modulation/ofdm.h"
#include "modulation/qam.h"
#include "modulation/training.h"
#include "modulation/frame_sync.h"
#include "modulation/channel_est.h"
#include "coding/reed_solomon.h"
#include "coding/crc32.h"
#include "physical/diff_signal.h"
#include "physical/agc.h"
#include "physical/cfo.h"
#include "physical/sfo.h"
#include "link/frame.h"
#include "link/handshake.h"
#include "link/heartbeat.h"
#include "link/arq.h"
#include "link/ack.h"
#include "common/ring_buffer.h"
#include "common/fft.h"

#include <stdlib.h>
#include <string.h>
#if defined(ATCP_DEBUG) || defined(ATCP_RECON_DEBUG)
#include <stdio.h>
#endif

/* ================================================================
 * 比特展开/打包查找表
 * ================================================================ */
static uint8_t s_bit_expand[256][8];
static int s_bit_tables_ready = 0;

static void init_bit_tables(void)
{
    if (s_bit_tables_ready) return;
    for (int v = 0; v < 256; v++) {
        for (int b = 0; b < 8; b++) {
            s_bit_expand[v][b] = (uint8_t)((v >> (7 - b)) & 1);
        }
    }
    s_bit_tables_ready = 1;
}

/* ================================================================
 * 自适应调制 SNR 阈值
 * ================================================================ */
/* 自适应调制 SNR 阈值
 * 说明: 阈值已计入本实现的实现损(无 CFO/SFO 跟踪、单训练符号信道估计)带来的
 * EVM 地板：即使标称 SNR 较高, 判决点处的有效 SNR 也更低。若按理论阈值(64需~18dB、
 * 256需~25dB)选阶, 会在 30dB 左右就贸然上 64/256QAM 而大量误码->重传。故加大实现
 * 余量: 30dB 附近稳定在 16QAM(几乎零重传), 仅很干净时才升至 64/256。 */
#define SNR_THRESHOLD_QAM256  40.0f
#define SNR_THRESHOLD_QAM64   30.0f
#define SNR_THRESHOLD_QAM16   12.0f
#define SNR_THRESHOLD_QPSK     6.0f

/* 链路质量监控阈值 */
#define CRC_FAIL_DEGRADE_THRESHOLD  5   /* 连续CRC失败N次后降级 */
#define CRC_FAIL_RECONNECT_THRESHOLD 15 /* 连续CRC失败N次后重连 */
#define CONNECT_TIMEOUT_MS          5000 /* CONNECTING 握手停滞超时(ms)，超时则退避重连，防止卡死 */
#define HS_RETX_MS                   250 /* CONNECTING 期间握手帧停等重传间隔(ms)，抗衰落/丢帧 */
#define SUCCESS_UPGRADE_THRESHOLD   20  /* 连续成功N帧后尝试升阶 */
#define SNR_EMA_ALPHA              0.2f /* SNR EMA 平滑系数 */
#define ACK_DELAY_THRESHOLD          2  /* 延迟ACK：累计N帧或遇LAST_BLOCK才发送；需 ≤ 最小窗口(2)以免小窗口死锁 */

/* ================================================================
 * 内部实例结构
 * ================================================================ */

struct atcp_instance {
    /* 配置 */
    atcp_config_t config;
    atcp_platform_t platform;

    /* 连接状态 */
    atcp_state_t state;
    atcp_bool_t is_initiator;

    /* 各层状态 */
    atcp_rs_t rs;
    atcp_frame_sync_t frame_sync;
    atcp_agc_t agc;
    atcp_handshake_t handshake;
    atcp_heartbeatcp_t heartbeat;
    atcp_arq_sender_t arq_sender;
    atcp_arq_receiver_t arq_receiver;
    atcp_ack_dedup_t ack_dedup;

    /* FFT plan（预计算旋转因子） */
    atcp_fft_plan_t fft_plan;

    /* 信道状态 */
    atcp_complex_t channel_h[256];
    atcp_bool_t channel_valid;

    /* 发送缓冲区 */
    uint8_t tx_data_buf[8192];
    int tx_data_len;
    int tx_data_pos;
    uint16_t tx_seq;

    /* 接收缓冲区 */
    uint8_t rx_data_buf[8192];
    int rx_data_len;
    int rx_data_pos;

    /* 音频I/O缓冲区 */
    float *audio_in_buf;
    float *audio_out_buf;
    int audio_buf_size;
    int audio_in_len;
    int audio_in_sync_pos;
    int audio_out_len;
    int audio_out_pos;

    /* 训练符号缓存 */
    float train_time_cache[1024];
    int train_time_len;

    /* 自动重连 */
    int reconnect_attempts;
    uint32_t reconnect_timer;
    atcp_bool_t auto_reconnect;
    atcp_bool_t was_initiator;   /* 初始角色(发起=TRUE/接受=FALSE)，重连时保持角色对称，避免双发起方无法收敛 */
    uint32_t connecting_since;   /* 进入 CONNECTING 的时间戳，用于握手超时重试(防卡死) */
    /* 握手停等 ARQ（抗衰落/丢帧）：缓存上次发出的握手帧，用于超时重传与重复帧幂等应答 */
    uint8_t hs_tx_buf[320];
    int hs_tx_len;
    uint32_t hs_tx_time;
    int hs_tx_step;   /* 本端握手发送步进（写入帧 seq） */
    int hs_rx_step;   /* 已处理的对端最高握手步进（去重用），初值 -1 */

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
    uint32_t total_rx_bytes;  /* 累计交付应用层的字节数（用于吞吐率） */

    /* 统计 */
    atcp_stats_t stats;
};

/* ================================================================
 * 音频缓冲区大小计算
 * ================================================================ */
static int calc_audio_buf_size(const atcp_config_t *cfg)
{
    int symbol_samples = cfg->n_fft + cfg->cp_len;
    int n_subs = cfg->sub_high - cfg->sub_low + 1;
    if (n_subs <= 0) n_subs = 1;

    int bps = 2;  /* QPSK */
    int rs_block = 255;
    int total_bits = rs_block * 8;
    int symbols_per_ofdm = n_subs;
    int bits_per_ofdm = symbols_per_ofdm * bps;
    int n_data = (total_bits + bits_per_ofdm - 1) / bits_per_ofdm;

    /* +1: 每帧在训练符号后额外插入 1 个 QPSK 自描述信令场符号 */
    int total_symbols = cfg->n_train + 1 + n_data;
    int out_size = total_symbols * symbol_samples * 2;
    return out_size;
}

/* ================================================================
 * 自适应调制辅助
 * ================================================================ */
static int snr_to_qam_order(float snr_db, float margin)
{
    float effective = snr_db - margin;
    if (effective >= SNR_THRESHOLD_QAM256) return 256;
    if (effective >= SNR_THRESHOLD_QAM64)  return 64;
    if (effective >= SNR_THRESHOLD_QAM16)  return 16;
    return 4; /* QPSK */
}

static int qam_order_downgrade(int order)
{
    if (order >= 256) return 64;
    if (order >= 64)  return 16;
    if (order >= 16)  return 4;
    return 4;
}

static int qam_order_upgrade(int order)
{
    if (order <= 4)   return 16;
    if (order <= 16)  return 64;
    if (order <= 64)  return 256;
    return 256;
}

/* 基于 SNR 的估计误码率（分档近似，与握手 Phase3 评估一致） */
static float estimate_ber_from_snr(float snr_db)
{
    if (snr_db >= 25.0f) return 1e-6f;
    if (snr_db >= 18.0f) return 1e-5f;
    if (snr_db >= 12.0f) return 1e-4f;
    if (snr_db >= 6.0f)  return 1e-2f;
    return 5e-2f;
}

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
    if (inst->stats.consecutive_crc_fail > 0) {
        score -= (int)(inst->stats.consecutive_crc_fail * 2);
    }

    if (score < 0) score = 0;
    if (score > 100) score = 100;
    return score;
}

/* ================================================================
 * 每帧调制自描述信令场 (QPSK, 强冗余多数表决)
 *  - 帧布局: [训练符号 x n_train][信令场(QPSK) x1][数据符号(data_order) x n_data]
 *  - 信令场携带 1 字节: bit7:6=阶数码(0=QPSK,1=16QAM,2=64QAM,3=256QAM),
 *    bit5:0=数据 OFDM 符号数(1..63)。
 *  - 接收端恒以 QPSK 解出信令场 -> 自动获知本帧数据阶数与符号数, 无需收发两端
 *    共享 current_qam_order, 从根本上消除“变速通知帧本身按新阶数发出→对端仍按旧阶
 *    数解调→解码失败→双方失步→降级/重连抖动”的架构缺陷 (变速可靠且可即时生效)。
 * ================================================================ */
#define ATCP_SIG_INV_SQRT2 0.70710678f

static int qam_order_to_code(int order)
{
    switch (order) { case 256: return 3; case 64: return 2; case 16: return 1; default: return 0; }
}
static int qam_code_to_order(int code)
{
    switch (code & 3) { case 3: return 256; case 2: return 64; case 1: return 16; default: return 4; }
}

/* 构建信令场频域 QPSK 符号: header 8bit 分 4 对(2bit/对), 按子载波(k&3)复制铺满整带
 * -> 约 n_subs/4 (~50) 重冗余, 远比数据鲁棒, 保证信令场几乎不会误判。 */
static void sig_field_build(uint8_t header, atcp_complex_t *sig, int n_subs)
{
    for (int k = 0; k < n_subs; k++) {
        int pair = k & 3;
        int b0 = (header >> (7 - 2 * pair)) & 1;
        int b1 = (header >> (7 - (2 * pair + 1))) & 1;
        sig[k].re = b0 ? ATCP_SIG_INV_SQRT2 : -ATCP_SIG_INV_SQRT2;
        sig[k].im = b1 ? ATCP_SIG_INV_SQRT2 : -ATCP_SIG_INV_SQRT2;
    }
}

/* 从均衡后的信令场符号多数表决还原 header 字节 */
static uint8_t sig_field_decode(const atcp_complex_t *eq, int n_subs)
{
    int vote[8] = { 0, 0, 0, 0, 0, 0, 0, 0 };
    for (int k = 0; k < n_subs; k++) {
        int pair = k & 3;
        vote[2 * pair]     += (eq[k].re > 0.0f) ? 1 : -1;
        vote[2 * pair + 1] += (eq[k].im > 0.0f) ? 1 : -1;
    }
    uint8_t h = 0;
    for (int b = 0; b < 8; b++) if (vote[b] > 0) h |= (uint8_t)(1 << (7 - b));
    return h;
}

/* ================================================================
 * 内部辅助函数
 * ================================================================ */

/* 将帧payload编码并调制为音频采样，写入audio_out_buf */
static atcp_status_t inst_encode_and_modulate(atcp_instance_t *inst,
                                            const uint8_t *payload, int payload_len,
                                            atcp_bool_t use_qpsk)
{
    atcp_status_t rc;
    const atcp_config_t *cfg = &inst->config;
    int qam_order = use_qpsk ? 4 : inst->current_qam_order;

    /* 1. RS编码 */
    uint8_t coded[512];
    int coded_len = 0;
    rc = atcp_rs_encode_blocks(&inst->rs, payload, payload_len, coded, &coded_len);
    if (rc != ATCP_OK) return rc;

    /* 2. 比特展开（查表法） */
    uint8_t bits[4096];
    int n_bits = coded_len * 8;
    for (int i = 0; i < coded_len; i++) {
        memcpy(&bits[i * 8], s_bit_expand[coded[i]], 8);
    }

    /* 3. QAM调制 */
    atcp_complex_t qam_symbols[2048];
    int n_qam = 0;
    rc = atcp_qam_modulate(bits, n_bits, qam_order, qam_symbols, &n_qam);
    if (rc != ATCP_OK) return rc;

    /* 4. 分配到OFDM符号并调制 */
    int n_subs = atcp_ofdm_num_subcarriers(cfg);
    int symbol_samples = atcp_ofdm_symbol_samples(cfg);
    int pos = 0;
    int audio_pos = 0;

    /* 先输出训练符号（使用缓存） */
    for (int t = 0; t < cfg->n_train; t++) {
        if (audio_pos + inst->train_time_len * 2 > inst->audio_buf_size) break;
        atcp_diff_encode_interleaved(inst->train_time_cache, inst->train_time_len,
                                   &inst->audio_out_buf[audio_pos]);
        audio_pos += inst->train_time_len * 2;
    }

    /* 信令场: 训练符号之后、数据符号之前, 以 QPSK 强冗余编码 (阶数码 + 数据符号数),
     * 使接收端自描述解调本帧, 无需两端共享阶数状态。 */
    {
        int n_data_sym = (n_qam + n_subs - 1) / n_subs;
        if (n_data_sym < 1) n_data_sym = 1;
        if (n_data_sym > 63) n_data_sym = 63;
        uint8_t header = (uint8_t)((qam_order_to_code(qam_order) << 6) | (n_data_sym & 0x3F));
        atcp_complex_t sig_sym[256];
        sig_field_build(header, sig_sym, n_subs);
        float sig_time[1024];
        int sig_len = 0;
        rc = atcp_ofdm_modulate(sig_sym, n_subs, cfg, sig_time, &sig_len);
        if (rc != ATCP_OK) return rc;
        if (audio_pos + sig_len * 2 <= inst->audio_buf_size) {
            atcp_diff_encode_interleaved(sig_time, sig_len, &inst->audio_out_buf[audio_pos]);
            audio_pos += sig_len * 2;
        }
    }

    /* 数据OFDM符号 */
    while (pos < n_qam) {
        atcp_complex_t sym_buf[256];
        int chunk = (n_qam - pos < n_subs) ? (n_qam - pos) : n_subs;
        memcpy(sym_buf, &qam_symbols[pos], chunk * sizeof(atcp_complex_t));
        for (int i = chunk; i < n_subs; i++) {
            sym_buf[i].re = 0.0f;
            sym_buf[i].im = 0.0f;
        }

        float time_out[1024];
        int time_len = 0;
        rc = atcp_ofdm_modulate(sym_buf, n_subs, cfg, time_out, &time_len);
        if (rc != ATCP_OK) return rc;

        if (audio_pos + time_len * 2 > inst->audio_buf_size) break;
        atcp_diff_encode_interleaved(time_out, time_len,
                                   &inst->audio_out_buf[audio_pos]);
        audio_pos += time_len * 2;
        pos += n_subs;
    }

    inst->audio_out_len = audio_pos;
    inst->audio_out_pos = 0;
    return ATCP_OK;
}

/* 内部重置链路层状态（重连时使用） */
static void inst_reset_link_state(atcp_instance_t *inst)
{
    atcp_frame_sync_reset(&inst->frame_sync);
    atcp_agc_reset(&inst->agc);
    atcp_heartbeatcp_reset(&inst->heartbeat);
    atcp_arq_sender_reset(&inst->arq_sender);
    atcp_arq_receiver_reset(&inst->arq_receiver);
    atcp_ack_dedup_init(&inst->ack_dedup);
    inst->channel_valid = ATCP_FALSE;
    inst->audio_in_len = 0;
    inst->audio_in_sync_pos = 0;
    inst->audio_out_len = 0;
    inst->audio_out_pos = 0;
    inst->consecutive_success = 0;
    inst->stats.consecutive_crc_fail = 0;
    inst->pending_rate_notify = 0;
    inst->rate_probe_fail_order = 0;
    inst->rate_probe_ms = 0;
    inst->rate_probe_block_until = 0;
    inst->hs_tx_len = 0;
    inst->hs_tx_step = 0;
    inst->hs_rx_step = -1;
}

/* 发送握手帧：帧 seq 携带本端握手步进(供对端去重)，并缓存以便超时重传/重复帧幂等应答（停等ARQ，抗衰落丢帧） */
static void inst_send_handshake(atcp_instance_t *inst, const uint8_t *hs_msg, int hs_len)
{
    uint8_t payload[320]; int payload_len = 0;
    atcp_frame_build_payload(ATCP_FRAME_HANDSHAKE, (uint16_t)inst->hs_tx_step,
                            hs_msg, (uint16_t)hs_len, 0, payload, (int)sizeof(payload), &payload_len);
    if (payload_len > 0 && payload_len <= (int)sizeof(inst->hs_tx_buf)) {
        memcpy(inst->hs_tx_buf, payload, (size_t)payload_len);
        inst->hs_tx_len = payload_len;
    }
    if (inst->platform.get_time_ms)
        inst->hs_tx_time = inst->platform.get_time_ms(inst->platform.user_data);
    inst->hs_tx_step++;
    inst_encode_and_modulate(inst, payload, payload_len, ATCP_TRUE);
}

/* 发起重连握手（保持初始角色：原发起方重发 Phase1，原接受方回到 accept 等待） */
static void inst_start_reconnect(atcp_instance_t *inst)
{
    inst_reset_link_state(inst);
    inst->state = ATCP_STATE_CONNECTING;
    inst->is_initiator = inst->was_initiator; /* 关键：保持角色对称，避免双方都成为发起方导致握手无法收敛 */
    inst->current_qam_order = inst->config.qam_order; /* 从基础调制重新协商，握手用 QPSK */
    inst->rx_recommended_order = inst->config.qam_order;
    atcp_handshake_init(&inst->handshake, &inst->config);

    if (inst->platform.get_time_ms)
        inst->connecting_since = inst->platform.get_time_ms(inst->platform.user_data);

    if (inst->was_initiator) {
        uint8_t hs_msg[256];
        int hs_len = 0;
        atcp_handshake_initiate(&inst->handshake, hs_msg, &hs_len);
        inst_send_handshake(inst, hs_msg, hs_len);
    }
    /* 原接受方：握手保持 IDLE，等待对端 Phase1(QPSK)，不主动发送 */
}

/* 处理接收到的帧数据 */
static void inst_process_received_frame(atcp_instance_t *inst,
                                        const atcp_frame_header_t *header,
                                        const uint8_t *data, int data_len,
                                        uint32_t now)
{
    switch (header->type) {
    case ATCP_FRAME_HANDSHAKE: {
        /* 对端在本端已 CONNECTED 后又发来握手帧 ⟹ 对端已重启/重连(其握手 seq 归零)。
         * 必须重新进入握手以对称重连——否则下面的停等ARQ去重会把重连 Phase1(seq=0)
         * 误判为重复帧而丢弃, 导致"发起方重连、接受方仍 CONNECTED → 握手无法收敛 →
         * 断链后不再收发数据"。用连接时长(>2s)与原握手的迟到重复帧区分(后者在建链后
         * 数百毫秒内到达)。 */
        if (inst->state == ATCP_STATE_CONNECTED &&
            (uint32_t)(now - inst->connect_time_ms) > 2000) {
            inst_reset_link_state(inst);   /* 复位 ARQ/心跳/握手步进(hs_rx_step=-1) */
            inst->state = ATCP_STATE_CONNECTING;
            inst->is_initiator = inst->was_initiator;
            inst->current_qam_order = inst->config.qam_order;
            inst->rx_recommended_order = inst->config.qam_order;
            atcp_handshake_init(&inst->handshake, &inst->config);
            if (inst->platform.get_time_ms)
                inst->connecting_since = now;
            /* 落到下面按新连接的 Phase1 处理本帧(hs_rx_step 已复位为 -1, 不会被去重) */
        }
        /* 停等ARQ去重：seq(对端步进) <= 已处理 → 重复/过期帧，重发上次响应且不推进(幂等，抗衰落丢帧) */
        if ((int)header->seq <= inst->hs_rx_step) {
            if (inst->hs_tx_len > 0) {
                inst_encode_and_modulate(inst, inst->hs_tx_buf, inst->hs_tx_len, ATCP_TRUE);
                inst->hs_tx_time = now;
            }
            break;
        }
        inst->hs_rx_step = (int)header->seq;
        uint8_t resp[256];
        int resp_len = 0;
        atcp_status_t rc = atcp_handshake_process(&inst->handshake, data, data_len,
                                              resp, &resp_len);
        if (rc == ATCP_OK && resp_len > 0) {
            inst_send_handshake(inst, resp, resp_len);
        }
        if (atcp_handshake_get_state(&inst->handshake) == ATCP_HS_CONNECTED) {
            inst->state = ATCP_STATE_CONNECTED;
            atcp_heartbeatcp_rx_update(&inst->heartbeat, now);
            atcp_handshake_get_config(&inst->handshake, &inst->config);
            inst->current_qam_order = inst->config.qam_order;
            inst->rx_recommended_order = inst->config.qam_order;
            inst->connect_time_ms = now;
            inst->reconnect_attempts = 0;
            inst->connecting_since = 0;
        }
        break;
    }

    case ATCP_FRAME_DATA: {
        atcp_heartbeatcp_rx_update(&inst->heartbeat, now);
        atcp_heartbeatcp_set_active(&inst->heartbeat, 1);
        uint16_t exp_before_ack = inst->arq_receiver.expected_seq;
        atcp_arq_receiver_process(&inst->arq_receiver, data, data_len, header->seq, header->flags);

        /* 延迟ACK：累计到阈值或遇LAST_BLOCK才发送，减少ACK帧开销。
         * 附加：收到“已交付过的重复帧”(seq 早于本次期望) 时立即回一个 ACK：
         * 告知发送端接收端真实进度，便其停止对已交付块的无休止重传
         * (修复 ACK 丢失后 base_seq 卡死、重传死循环)。仅针对真重复，避免ACK洪水。 */
        int is_dup_ack = ((int16_t)(header->seq - exp_before_ack) < 0);
        if (atcp_arq_receiver_should_ack(&inst->arq_receiver, ACK_DELAY_THRESHOLD) || is_dup_ack) {
            uint16_t ack_base = 0;
            uint8_t bitmap = atcp_arq_receiver_generate_bitmap(&inst->arq_receiver, &ack_base);
            atcp_ack_data_t ack_data;
            ack_data.base_seq = ack_base;
            ack_data.bitmap = bitmap;
            uint8_t ack_buf[ATCP_ACK_DATA_SIZE];
            int ack_len = 0;
            atcp_ack_encode(&ack_data, ack_buf, &ack_len);

            uint8_t ack_payload[64];
            int ack_payload_len = 0;
            atcp_frame_build_payload(ATCP_FRAME_ACK, header->seq,
                                   ack_buf, (uint16_t)ack_len, 0,
                                   ack_payload, (int)sizeof(ack_payload), &ack_payload_len);
            atcp_bool_t ack_qpsk = (inst->state == ATCP_STATE_CONNECTING) ? ATCP_TRUE : ATCP_FALSE;
            inst_encode_and_modulate(inst, ack_payload, ack_payload_len, ack_qpsk);
        }

        /* 提取有序数据 */
        if (inst->rx_data_len == 0 && atcp_arq_receiver_has_complete(&inst->arq_receiver)) {
            uint8_t ordered[ATCP_ARQ_MAX_BLOCK_SIZE * ATCP_ARQ_MAX_WINDOW];
            int ordered_len = 0;
            if (atcp_arq_receiver_get_ordered(&inst->arq_receiver,
                                            ordered, &ordered_len) == ATCP_OK) {
                int copy = (ordered_len < (int)sizeof(inst->rx_data_buf))
                         ? ordered_len : (int)sizeof(inst->rx_data_buf);
                if (copy > 0) {
                    memcpy(inst->rx_data_buf, ordered, copy);
                    inst->rx_data_len = copy;
                    inst->rx_data_pos = 0;
                    inst->total_rx_bytes += (uint32_t)copy;
                }
            }
        }
        inst->stats.frames_received++;
        inst->consecutive_success++;
        inst->stats.consecutive_crc_fail = 0;
        break;
    }

    case ATCP_FRAME_ACK: {
        atcp_heartbeatcp_rx_update(&inst->heartbeat, now);
        atcp_ack_data_t ack_data;
        if (atcp_ack_decode(data, data_len, &ack_data) == ATCP_OK) {
            if (atcp_ack_dedup_check(&inst->ack_dedup, &ack_data)) {
                atcp_arq_sender_process_ack(&inst->arq_sender,
                                          ack_data.bitmap, ack_data.base_seq, now);
            }
        }
        break;
    }

    case ATCP_FRAME_HEARTBEAT:
        atcp_heartbeatcp_rx_update(&inst->heartbeat, now);
        break;

    case ATCP_FRAME_RATE_CHANGE: {
        /* 对端通知速率变更 */
        atcp_heartbeatcp_rx_update(&inst->heartbeat, now);
        if (data_len >= 1) {
            int new_order = (int)data[0];
            if (new_order == 4 || new_order == 16 || new_order == 64 || new_order == 256) {
                inst->current_qam_order = new_order;
            }
        }
        break;
    }

    case ATCP_FRAME_EOS:
        atcp_heartbeatcp_rx_update(&inst->heartbeat, now);
        break;

    default:
        break;
    }
}

/* ================================================================
 * 公开API实现
 * ================================================================ */

atcp_instance_t *atcp_create(const atcp_config_t *config, const atcp_platform_t *platform)
{
    if (!platform) return NULL;

    /* 初始化全局查找表 */
    init_bit_tables();
    atcp_qam_init_tables();

    atcp_instance_t *inst = (atcp_instance_t *)malloc(sizeof(atcp_instance_t));
    if (!inst) return NULL;
    memset(inst, 0, sizeof(atcp_instance_t));

    if (config) {
        inst->config = *config;
    } else {
        inst->config = atcp_config_default();
    }

    /* 参数校验：子载波数不得超过内部固定缓冲区(256)，否则
     * channel_h / 信道平滑 tmp / rx_train 等栈数组会溢出 */
    {
        int n_subs_chk = inst->config.sub_high - inst->config.sub_low + 1;
        if (n_subs_chk <= 0 || n_subs_chk > 256) {
            free(inst);
            return NULL;
        }
    }

    inst->platform = *platform;

    /* 动态分配音频缓冲区 */
    inst->audio_buf_size = calc_audio_buf_size(&inst->config);
    inst->audio_in_buf = (float *)calloc((size_t)inst->audio_buf_size, sizeof(float));
    inst->audio_out_buf = (float *)calloc((size_t)inst->audio_buf_size, sizeof(float));
    if (!inst->audio_in_buf || !inst->audio_out_buf) {
        free(inst->audio_in_buf);
        free(inst->audio_out_buf);
        free(inst);
        return NULL;
    }

    /* 初始化FFT plan */
    if (atcp_fft_init_plan(&inst->fft_plan, inst->config.n_fft) != ATCP_OK) {
        free(inst->audio_in_buf);
        free(inst->audio_out_buf);
        free(inst);
        return NULL;
    }

    /* 初始化各层 */
    atcp_rs_init(&inst->rs, inst->config.rs_nsym);
    if (atcp_frame_sync_init(&inst->frame_sync, &inst->config) != ATCP_OK) {
        atcp_fft_free_plan(&inst->fft_plan);
        free(inst->audio_in_buf);
        free(inst->audio_out_buf);
        free(inst);
        return NULL;
    }
    atcp_agc_init(&inst->agc, 0.5f);
    atcp_heartbeatcp_init(&inst->heartbeat,
                      (uint32_t)inst->config.heartbeatcp_interval_ms,
                      (uint32_t)inst->config.heartbeatcp_timeout_ms);
    atcp_arq_sender_init(&inst->arq_sender, ATCP_ARQ_RX_WINDOW,
                       (uint32_t)inst->config.ack_timeout_ms,
                       inst->config.max_ack_miss);
    atcp_arq_receiver_init(&inst->arq_receiver);
    atcp_ack_dedup_init(&inst->ack_dedup);
    atcp_crc32_init();

    /* 预生成训练符号时域波形缓存 */
    inst->train_time_len = 0;
    atcp_training_generate_ofdm(&inst->config, inst->train_time_cache, &inst->train_time_len);

    inst->state = ATCP_STATE_IDLE;
    inst->channel_valid = ATCP_FALSE;
    inst->tx_seq = 0;
    inst->current_qam_order = inst->config.qam_order;
    inst->rx_recommended_order = inst->config.qam_order;
    inst->auto_reconnect = ATCP_TRUE;
    inst->reconnect_attempts = 0;
    inst->snr_ema = 30.0f; /* 初始假设良好 */
    inst->consecutive_success = 0;

    return inst;
}

void atcp_destroy(atcp_instance_t *inst)
{
    if (!inst) return;
    atcp_frame_sync_free(&inst->frame_sync);
    atcp_fft_free_plan(&inst->fft_plan);
    free(inst->audio_in_buf);
    free(inst->audio_out_buf);
    free(inst);
}

atcp_status_t atcp_connect(atcp_instance_t *inst)
{
    if (!inst) return ATCP_ERR_INVALID_PARAM;
    if (inst->state != ATCP_STATE_IDLE && inst->state != ATCP_STATE_DISCONNECTED)
        return ATCP_ERR_BUSY;

    inst->is_initiator = ATCP_TRUE;
    inst->was_initiator = ATCP_TRUE;
    atcp_handshake_init(&inst->handshake, &inst->config);
    inst->hs_tx_len = 0; inst->hs_tx_step = 0; inst->hs_rx_step = -1;

    uint8_t hs_msg[256];
    int hs_len = 0;
    atcp_status_t rc = atcp_handshake_initiate(&inst->handshake, hs_msg, &hs_len);
    if (rc != ATCP_OK) return rc;

    inst_send_handshake(inst, hs_msg, hs_len);

    inst->state = ATCP_STATE_CONNECTING;
    inst->reconnect_attempts = 0;
    if (inst->platform.get_time_ms)
        inst->connecting_since = inst->platform.get_time_ms(inst->platform.user_data);
    return ATCP_OK;
}

atcp_status_t atcp_accept(atcp_instance_t *inst)
{
    if (!inst) return ATCP_ERR_INVALID_PARAM;
    if (inst->state != ATCP_STATE_IDLE && inst->state != ATCP_STATE_DISCONNECTED)
        return ATCP_ERR_BUSY;

    inst->is_initiator = ATCP_FALSE;
    inst->was_initiator = ATCP_FALSE;
    atcp_handshake_init(&inst->handshake, &inst->config);
    inst->hs_tx_len = 0; inst->hs_tx_step = 0; inst->hs_rx_step = -1;
    inst->state = ATCP_STATE_CONNECTING;
    if (inst->platform.get_time_ms)
        inst->connecting_since = inst->platform.get_time_ms(inst->platform.user_data);
    return ATCP_OK;
}

atcp_status_t atcp_disconnect(atcp_instance_t *inst)
{
    if (!inst) return ATCP_ERR_INVALID_PARAM;

    inst->state = ATCP_STATE_DISCONNECTING;
    inst_reset_link_state(inst);
    inst->tx_data_len = 0;
    inst->tx_data_pos = 0;
    inst->rx_data_len = 0;
    inst->rx_data_pos = 0;
    inst->state = ATCP_STATE_DISCONNECTED;
    return ATCP_OK;
}

atcp_status_t atcp_reset(atcp_instance_t *inst)
{
    if (!inst) return ATCP_ERR_INVALID_PARAM;

    inst_reset_link_state(inst);
    inst->tx_data_len = 0;
    inst->tx_data_pos = 0;
    inst->rx_data_len = 0;
    inst->rx_data_pos = 0;
    inst->tx_seq = 0;
    inst->reconnect_attempts = 0;
    inst->current_qam_order = inst->config.qam_order;
    inst->rx_recommended_order = inst->config.qam_order;
    inst->snr_ema = 30.0f;
    inst->consecutive_success = 0;
    inst->total_rx_bytes = 0;
    memset(&inst->stats, 0, sizeof(inst->stats));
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
    inst->tx_data_len = (int)len;
    inst->tx_data_pos = 0;
    return ATCP_OK;
}

atcp_status_t atcp_recv(atcp_instance_t *inst, uint8_t *buf, size_t buf_len, size_t *received)
{
    if (!inst || !buf || !received) return ATCP_ERR_INVALID_PARAM;
    if (inst->state != ATCP_STATE_CONNECTED) return ATCP_ERR_NOT_CONNECTED;

    *received = 0;

    if (inst->rx_data_len == 0 && atcp_arq_receiver_has_complete(&inst->arq_receiver)) {
        uint8_t ordered[ATCP_ARQ_MAX_BLOCK_SIZE * ATCP_ARQ_MAX_WINDOW];
        int ordered_len = 0;
        if (atcp_arq_receiver_get_ordered(&inst->arq_receiver,
                                        ordered, &ordered_len) == ATCP_OK) {
            int copy = (ordered_len < (int)sizeof(inst->rx_data_buf))
                     ? ordered_len : (int)sizeof(inst->rx_data_buf);
            if (copy > 0) {
                memcpy(inst->rx_data_buf, ordered, copy);
                inst->rx_data_len = copy;
                inst->rx_data_pos = 0;
                inst->total_rx_bytes += (uint32_t)copy;
            }
        }
    }

    int avail = inst->rx_data_len - inst->rx_data_pos;
    if (avail <= 0) return ATCP_ERR_BUFFER_EMPTY;

    int copy = (avail < (int)buf_len) ? avail : (int)buf_len;
    memcpy(buf, &inst->rx_data_buf[inst->rx_data_pos], copy);
    inst->rx_data_pos += copy;
    *received = (size_t)copy;

    if (inst->rx_data_pos >= inst->rx_data_len) {
        inst->rx_data_len = 0;
        inst->rx_data_pos = 0;
    }

    return ATCP_OK;
}

atcp_status_t atcp_tick(atcp_instance_t *inst)
{
    if (!inst) return ATCP_ERR_INVALID_PARAM;
    const atcp_config_t *cfg = &inst->config;
    uint32_t now = 0;
    if (inst->platform.get_time_ms)
        now = inst->platform.get_time_ms(inst->platform.user_data);

    /* === 自动重连逻辑 === */
    if (inst->state == ATCP_STATE_RECONNECTING) {
        if (inst->reconnect_attempts >= inst->config.reconnect_max_attempts) {
            inst->state = ATCP_STATE_DISCONNECTED;
            return ATCP_ERR_TIMEOUT;
        }
        uint32_t backoff = (uint32_t)inst->config.reconnect_backoff_ms;
        /* 退避封顶 8s: 避免长时断链后 reconnect_attempts 膨胀使退避长至数十秒,
         * 导致信道恢复后重连迟迟不触发(表现为“重连后不再收发数据”)。 */
        for (int i = 0; i < inst->reconnect_attempts && backoff < 8000; i++)
            backoff *= 2;
        if (now - inst->reconnect_timer >= backoff) {
            inst->reconnect_attempts++;
            inst->stats.reconnect_count++;
            inst_start_reconnect(inst);
        }
        return ATCP_OK;
    }

    /* === 1. 音频输入 === */
    int symbol_samples = atcp_ofdm_symbol_samples(cfg);
    /* 防御：确保 audio_in_len 落在 [0, audio_buf_size]，避免负偏移/超额 space 造成越界写 */
    if (inst->audio_in_len < 0) inst->audio_in_len = 0;
    if (inst->audio_in_len > inst->audio_buf_size) inst->audio_in_len = inst->audio_buf_size;
    int space = inst->audio_buf_size - inst->audio_in_len;
    if (space > 0 && inst->platform.audio_read) {
        int got = inst->platform.audio_read(&inst->audio_in_buf[inst->audio_in_len], space, 1, inst->platform.user_data);
        if (got > space) got = space;
        if (got > 0) {
            atcp_agc_process(&inst->agc, &inst->audio_in_buf[inst->audio_in_len], got);
            inst->audio_in_len += got;
        }
    }

    /* === 2. 帧同步 === */
    if (!atcp_frame_sync_detected(&inst->frame_sync) && inst->audio_in_sync_pos < inst->audio_in_len) {
        atcp_frame_sync_feed_batch(&inst->frame_sync, &inst->audio_in_buf[inst->audio_in_sync_pos], inst->audio_in_len - inst->audio_in_sync_pos);
        inst->audio_in_sync_pos = inst->audio_in_len;
    }

    /* === 3. 解调 === */
    if (atcp_frame_sync_detected(&inst->frame_sync)) {
        int n_subs = atcp_ofdm_num_subcarriers(cfg);
        int frame_pos = inst->frame_sync.frame_offset;
        if (frame_pos < 0) frame_pos = 0;
        int train_offset = frame_pos + (cfg->n_train - 1) * symbol_samples;
        int sig_offset   = frame_pos + cfg->n_train * symbol_samples;         /* 信令场(QPSK) */
        int data_offset  = frame_pos + (cfg->n_train + 1) * symbol_samples;   /* 数据符号 */

        /* 需训练符号 + 信令场均到齐, 才能获知本帧数据阶数与符号数 */
        if (sig_offset + symbol_samples <= inst->audio_in_len) {
            atcp_complex_t train_ref[256];
            atcp_training_generate(cfg->train_seed, n_subs, train_ref);
            atcp_complex_t rx_train[256];
            atcp_ofdm_demodulate(&inst->audio_in_buf[train_offset], cfg, rx_train, n_subs);
            atcp_channel_estimate(rx_train, train_ref, n_subs, inst->channel_h);
            atcp_channel_smooth(inst->channel_h, n_subs, cfg->window_size);
            inst->channel_valid = ATCP_TRUE;

            float snr_inst = atcp_channel_estimate_snr(rx_train, train_ref, inst->channel_h, n_subs);
            inst->snr_ema = SNR_EMA_ALPHA * snr_inst + (1.0f - SNR_EMA_ALPHA) * inst->snr_ema;
            inst->stats.snr_db = snr_inst;
            inst->stats.snr_ema = inst->snr_ema;

            /* 解调自描述信令场(QPSK, 均衡+多数表决) -> 本帧数据阶数 + 数据OFDM符号数。
             * 接收阶数完全由本帧信令场决定, 与本端 current_qam_order(仅用于发送)无关。 */
            atcp_complex_t rx_sig[256], eq_sig[256];
            atcp_ofdm_demodulate(&inst->audio_in_buf[sig_offset], cfg, rx_sig, n_subs);
            if (inst->channel_valid) atcp_channel_equalize(rx_sig, inst->channel_h, n_subs, eq_sig);
            else memcpy(eq_sig, rx_sig, n_subs * sizeof(atcp_complex_t));
            uint8_t sig_hdr = sig_field_decode(eq_sig, n_subs);
            int data_order = qam_code_to_order((sig_hdr >> 6) & 0x3);
            int n_data_sym = sig_hdr & 0x3F;

            uint8_t bits[16384];
            int total_bits = 0, demod_end = data_offset;
            int demod_count = 0;

            /* 信令场无效(符号数越界): 多为误同步/噪声, 跳过 1 个符号后重新同步 */
            if (n_data_sym < 1 || n_data_sym > 63) {
                int skip = sig_offset + symbol_samples;
                if (skip < 0) skip = 0;
                if (skip > inst->audio_in_len) skip = inst->audio_in_len;
                int remaining = inst->audio_in_len - skip;
                if (remaining > 0) memmove(inst->audio_in_buf, &inst->audio_in_buf[skip], (size_t)remaining * sizeof(float));
                inst->audio_in_len = remaining;
                inst->audio_in_sync_pos = 0;
                atcp_frame_sync_reset(&inst->frame_sync);
                if (remaining > 0) {
                    atcp_frame_sync_feed_batch(&inst->frame_sync, inst->audio_in_buf, remaining);
                    inst->audio_in_sync_pos = remaining;
                }
            }
            /* 数据符号尚未到齐且缓冲未满 -> 等待累积(避免部分解调造成缓冲错位):
             * 每帧固定为 (n_train + 1 + n_data_sym) 个符号, 若在样本未到齐时就部分解调
             * 并按 demod_end 消费, 会把缓冲错位 -> 下次帧同步锁到数据符号 -> 信道估计/SNR 变垃圾。 */
            else if (data_offset + n_data_sym * symbol_samples > inst->audio_in_len
                     && inst->audio_in_len < inst->audio_buf_size) {
                /* 保持 detected 与 frame_offset 不变, 下个 tick 累积更多样本后再解调 */
            } else {
            /* 容量护栏: n_data_sym 来自信令场(误同步时可能为大值), 严格限制写入量,
             * 防止 bits[] 栈缓冲溢出(每符号最多 n_subs*8 bit)。 */
            while (demod_end + symbol_samples <= inst->audio_in_len && demod_count < n_data_sym
                   && total_bits + n_subs * 8 <= (int)sizeof(bits)) {
                atcp_complex_t rx_data[256], eq_data[256];
                atcp_ofdm_demodulate(&inst->audio_in_buf[demod_end], cfg, rx_data, n_subs);
                if (inst->channel_valid) atcp_channel_equalize(rx_data, inst->channel_h, n_subs, eq_data);
                else memcpy(eq_data, rx_data, n_subs * sizeof(atcp_complex_t));
                int n_bits = 0;
                atcp_qam_demodulate(eq_data, n_subs, data_order, &bits[total_bits], &n_bits);
                total_bits += n_bits;
                demod_end += symbol_samples;
                demod_count++;
            }

            int frame_ok = 0;
            if (total_bits >= 8) {
                int n_bytes = (total_bits / 8 / 255) * 255;
                if (n_bytes >= 255) {
                    uint8_t coded_bytes[2048];
                    for (int i = 0; i < n_bytes; i++) {
                        coded_bytes[i] = 0;
                        for (int b = 0; b < 8; b++) coded_bytes[i] |= (bits[i*8+b]&1)<<(7-b);
                    }
                    uint8_t decoded[512]; int decoded_len = 0;
                    atcp_status_t rc = atcp_rs_decode_blocks(&inst->rs, coded_bytes, n_bytes, decoded, &decoded_len);
                    if (rc == ATCP_OK && decoded_len >= ATCP_FRAME_HEADER_SIZE) {
                        atcp_frame_header_t header; uint8_t frame_data[512]; int frame_data_len = 0;
                        if (atcp_frame_parse_payload(decoded, decoded_len, &header, frame_data, &frame_data_len) == ATCP_OK) {
                            inst_process_received_frame(inst, &header, frame_data, frame_data_len, now);
                            frame_ok = 1;
                        }
                    }
                    if (!frame_ok) {
                        inst->stats.consecutive_crc_fail++;
                        inst->consecutive_success = 0;
                        /* 接收端驱动: 连续解码失败 -> 建议对端(数据发送方)降低其发送阶数 */
                        if (inst->stats.consecutive_crc_fail >= CRC_FAIL_DEGRADE_THRESHOLD && inst->rx_recommended_order > 4) {
                            int failed = inst->rx_recommended_order;
                            inst->rx_recommended_order = qam_order_downgrade(failed);
                            inst->pending_rate_notify = inst->rx_recommended_order;
                            inst->stats.consecutive_crc_fail = 0;
                            /* 探测惩罚: 记住失败阶, 退避期内不再升回; 同一阶反复失败则退避翻倍(8s->..->60s) */
                            if (failed == inst->rate_probe_fail_order && inst->rate_probe_ms > 0) {
                                inst->rate_probe_ms *= 2;
                                if (inst->rate_probe_ms > 60000) inst->rate_probe_ms = 60000;
                            } else {
                                inst->rate_probe_fail_order = failed;
                                inst->rate_probe_ms = 8000;
                            }
                            inst->rate_probe_block_until = now + inst->rate_probe_ms;
                        }
                        if (inst->stats.consecutive_crc_fail >= CRC_FAIL_RECONNECT_THRESHOLD && inst->state == ATCP_STATE_CONNECTED) {
#ifdef ATCP_RECON_DEBUG
                            fprintf(stderr, "[RECON] init=%d CRC-fail=%d snr_ema=%.1f -> RECONNECTING\n",
                                    inst->is_initiator, inst->stats.consecutive_crc_fail, inst->snr_ema);
#endif
                            inst->state = ATCP_STATE_RECONNECTING; inst->reconnect_timer = now;
                        }
                        /* 已按信令场消费固定符号数, 直接推进缓冲即可 */
                        frame_ok = 1;
                    }
                }
            }

            if (frame_ok) {
                /* 防御：demod_end 可能因 frame_offset(全局坐标)超过当前缓冲长度；
                 * 若不钳制, remaining 会为负 → audio_in_len 变负 → 下次 audio_read 以负偏移越界写堆并崩溃。 */
                if (demod_end < 0) demod_end = 0;
                if (demod_end > inst->audio_in_len) demod_end = inst->audio_in_len;
                int remaining = inst->audio_in_len - demod_end;
                if (remaining > 0) memmove(inst->audio_in_buf, &inst->audio_in_buf[demod_end], (size_t)remaining * sizeof(float));
                inst->audio_in_len = remaining;
                inst->audio_in_sync_pos = 0;
                atcp_frame_sync_reset(&inst->frame_sync);
                if (remaining > 0) {
                    atcp_frame_sync_feed_batch(&inst->frame_sync, inst->audio_in_buf, remaining);
                    inst->audio_in_sync_pos = remaining;
                }
            }
            }  /* end: 数据符号到齐后才解调 */
        } else if (inst->audio_in_len >= inst->audio_buf_size) {
            inst->audio_in_len = 0; inst->audio_in_sync_pos = 0;
            atcp_frame_sync_reset(&inst->frame_sync);
        }
    }

    /* 缓冲区安全阀 */
    if (!atcp_frame_sync_detected(&inst->frame_sync) && inst->audio_in_len >= inst->audio_buf_size) {
        int keep = symbol_samples, discard = inst->audio_in_len - keep;
        if (discard > 0) {
            memmove(inst->audio_in_buf, &inst->audio_in_buf[discard], (size_t)keep * sizeof(float));
            inst->audio_in_len = keep; inst->audio_in_sync_pos = 0;
            atcp_frame_sync_reset(&inst->frame_sync);
            atcp_frame_sync_feed_batch(&inst->frame_sync, inst->audio_in_buf, keep);
            inst->audio_in_sync_pos = keep;
        }
    }

    /* === 4. 握手 Phase3 === */
    if (inst->state == ATCP_STATE_CONNECTING && atcp_handshake_get_state(&inst->handshake) == ATCP_HS_PHASE3_TESTING) {
        float estimated_ber = 0.0f;
        if (inst->snr_ema < 6.0f) estimated_ber = 0.05f;
        else if (inst->snr_ema < 12.0f) estimated_ber = 0.005f;
        else if (inst->snr_ema < 18.0f) estimated_ber = 0.0001f;
        atcp_handshake_report_quality(&inst->handshake, estimated_ber, 0.0f);
        if (atcp_handshake_get_state(&inst->handshake) == ATCP_HS_PHASE3_DONE) {
            uint8_t p4_msg[256]; int p4_len = 0;
            atcp_handshake_params_t neg = inst->handshake.negotiated;
            uint8_t p4d[14];
            p4d[0]=(uint8_t)(neg.sample_rate>>24);p4d[1]=(uint8_t)(neg.sample_rate>>16);
            p4d[2]=(uint8_t)(neg.sample_rate>>8);p4d[3]=(uint8_t)(neg.sample_rate);
            p4d[4]=(uint8_t)(neg.qam_order);
            p4d[5]=(uint8_t)(neg.n_fft>>8);p4d[6]=(uint8_t)(neg.n_fft);
            p4d[7]=(uint8_t)(neg.cp_len>>8);p4d[8]=(uint8_t)(neg.cp_len);
            p4d[9]=(uint8_t)(neg.sub_low>>8);p4d[10]=(uint8_t)(neg.sub_low);
            p4d[11]=(uint8_t)(neg.sub_high>>8);p4d[12]=(uint8_t)(neg.sub_high);
            p4d[13]=(uint8_t)(neg.rs_nsym);
            atcp_handshake_process(&inst->handshake, p4d, 14, p4_msg, &p4_len);
            if (p4_len > 0) {
                inst_send_handshake(inst, p4_msg, p4_len);
            }
            if (atcp_handshake_get_state(&inst->handshake) == ATCP_HS_PHASE4_RECEIVED) {
                uint8_t dr[256]; int dl=0;
                atcp_handshake_process(&inst->handshake, p4d, 14, dr, &dl);
            }
            if (atcp_handshake_get_state(&inst->handshake) == ATCP_HS_CONNECTED) {
                inst->state = ATCP_STATE_CONNECTED;
                atcp_heartbeatcp_rx_update(&inst->heartbeat, now);
                atcp_handshake_get_config(&inst->handshake, &inst->config);
                inst->current_qam_order = inst->config.qam_order;
                inst->rx_recommended_order = inst->config.qam_order;
                inst->connect_time_ms = now;
                inst->reconnect_attempts = 0;
                inst->connecting_since = 0;
            }
        }
    }

    /* === 5. CONNECTED === */
    if (inst->state == ATCP_STATE_CONNECTED) {
        inst->stats.link_uptime_ms = now - inst->connect_time_ms;
        inst->stats.qam_order_current = inst->current_qam_order;
        inst->stats.link_quality_score = calc_link_quality(inst);
        inst->stats.rtt_ms_avg = atcp_arq_sender_get_rtt(&inst->arq_sender);
        inst->stats.ack_miss_count = (uint32_t)inst->arq_sender.ack_miss_count;
        inst->stats.ber = estimate_ber_from_snr(inst->snr_ema);
        /* 有效吞吐率（goodput）= 已交付应用字节 * 8 / 连接时长 */
        if (inst->stats.link_uptime_ms > 0) {
            inst->stats.throughput_bps =
                (float)inst->total_rx_bytes * 8.0f * 1000.0f / (float)inst->stats.link_uptime_ms;
        }

        if (atcp_heartbeatcp_is_timeout(&inst->heartbeat, now)) {
#ifdef ATCP_RECON_DEBUG
            fprintf(stderr, "[RECON] init=%d HB-timeout now=%u last_rx=%u snr_ema=%.1f -> RECONNECTING\n",
                    inst->is_initiator, now, inst->heartbeat.last_rx_time_ms, inst->snr_ema);
#endif
            if (inst->auto_reconnect) { inst->state = ATCP_STATE_RECONNECTING; inst->reconnect_timer = now; }
            else { inst->state = ATCP_STATE_DISCONNECTED; return ATCP_ERR_TIMEOUT; }
        }
        if (inst->audio_out_len == 0 && atcp_heartbeatcp_need_probe(&inst->heartbeat, now)) {
            uint8_t hb[64]; int hl=0;
            atcp_frame_build_payload(ATCP_FRAME_HEARTBEAT, 0, NULL, 0, 0, hb, 64, &hl);
            inst_encode_and_modulate(inst, hb, hl, ATCP_FALSE);
            atcp_heartbeatcp_tx_update(&inst->heartbeat, now);
            inst->heartbeat.probe_sent = 1; /* 标记已发送探测，避免每 tick 重复探测 */
        }
        if (inst->audio_out_len == 0 && atcp_heartbeatcp_need_send(&inst->heartbeat, now)) {
            uint8_t hb[64]; int hl=0;
            atcp_frame_build_payload(ATCP_FRAME_HEARTBEAT, 0, NULL, 0, 0, hb, 64, &hl);
            inst_encode_and_modulate(inst, hb, hl, ATCP_FALSE);
            atcp_heartbeatcp_tx_update(&inst->heartbeat, now);
        }
        /* 自适应调制(接收端驱动): 依据入站链路质量, 反馈建议“对端(数据发送方)”使用的调制阶数。
         * 本端发送阶数(current_qam_order)仅由收到的 RATE_CHANGE 反馈驱动;
         * 接收阶数由每帧信令场自描述, 无需两端共享 -> 变速可靠、不失步、可直达 64/256QAM。 */
        if (inst->config.adaptive_modulation) {
            int desired = snr_to_qam_order(inst->snr_ema, inst->config.snr_margin_db);
            int rec = inst->rx_recommended_order;
            if (rec < 4) rec = 4;
            /* 失败记忆清除: 已在失败阶(或以上)稳定运行足够久 -> 信道已改善, 允许重新自由探测 */
            if (inst->rate_probe_fail_order != 0 && rec >= inst->rate_probe_fail_order &&
                inst->consecutive_success >= SUCCESS_UPGRADE_THRESHOLD * 2) {
                inst->rate_probe_fail_order = 0;
                inst->rate_probe_ms = 0;
                inst->rate_probe_block_until = 0;
            }
            if (desired > rec) {
                /* 升阶需连续成功累积防抖, 逐级上调(而非直接跳到 desired):
                 * 逐级阻尼 + 探测惩罚可避免因 SNR 估计偏乐观/物理实现损而贸然跳至高阶
                 * 造成解码失败->降阶振荡。 */
                int target = qam_order_upgrade(rec);
                /* 升阶目标 >= 最近失败阶 且仍在退避期内 -> 暂不升(抗 64<->16 振荡) */
                int blocked = (inst->rate_probe_fail_order != 0 && target >= inst->rate_probe_fail_order &&
                               (int32_t)(now - inst->rate_probe_block_until) < 0);
                if (!blocked && inst->consecutive_success >= SUCCESS_UPGRADE_THRESHOLD) {
                    rec = target;
                    if (rec > desired) rec = desired;
                    inst->consecutive_success = 0;
                }
            } else if (desired < rec) {
                rec = desired;   /* 降阶立即生效, 保守优先 */
            }
            if (rec != inst->rx_recommended_order) {
                inst->rx_recommended_order = rec;
                inst->pending_rate_notify = rec;   /* 通知对端调整其发送阶数 */
            }
        }
        /* 速率变更通知: 告知对端应以何阶数向本端发送(本帧按 current_qam_order 发出并自描述, 对端必可解) */
        if (inst->pending_rate_notify != 0 && inst->audio_out_len == 0) {
            uint8_t rd[1] = {(uint8_t)inst->pending_rate_notify}; uint8_t rp[64]; int rl=0;
            atcp_frame_build_payload(ATCP_FRAME_RATE_CHANGE, 0, rd, 1, 0, rp, 64, &rl);
            inst_encode_and_modulate(inst, rp, rl, ATCP_FALSE);
            inst->pending_rate_notify = 0;
        }
        /* ARQ + 数据发送 */
        for (int tx_burst = 0; tx_burst < 3; tx_burst++) {
            if (inst->audio_out_len > 0 && inst->audio_out_pos < inst->audio_out_len) {
                int to_wr = inst->audio_out_len - inst->audio_out_pos;
                if (inst->platform.audio_write) {
                    int wr = inst->platform.audio_write(&inst->audio_out_buf[inst->audio_out_pos], to_wr/2, 2, inst->platform.user_data);
                    if (wr > 0) inst->audio_out_pos += wr*2;
                    else if (wr < 0) { inst->audio_out_len=0; inst->audio_out_pos=0; break; }
                }
                if (inst->audio_out_pos >= inst->audio_out_len) { inst->audio_out_len=0; inst->audio_out_pos=0; }
            }
            if (inst->audio_out_len > 0) break;
            { atcp_arq_block_t retx[ATCP_ARQ_MAX_WINDOW];
              /* 每 tick 只取 1 个超时块重传: audio_out 为单帧缓冲, inst_encode_and_modulate
               * 会覆盖它。若一次取多个并循环编码, 仅最后一个真正发出, 其余被标记已重发却
               * 从未上线 -> 反复超时 -> 重传风暴 + 窗口塌缩至 2 无法恢复(实测)。 */
              int n_retx = atcp_arq_sender_check_timeout(&inst->arq_sender, now, retx, 1);
              if (n_retx > 0) {
                  uint8_t pl[300]; int pll=0;
                  atcp_frame_build_payload(ATCP_FRAME_DATA, retx[0].seq, retx[0].data, (uint16_t)retx[0].data_len, 0, pl, 300, &pll);
                  inst_encode_and_modulate(inst, pl, pll, ATCP_FALSE);
                  inst->stats.retransmit_count++;
                  continue;
              }
            }
            if (inst->tx_data_len > 0 && inst->tx_data_pos < inst->tx_data_len && !atcp_arq_sender_window_full(&inst->arq_sender)) {
                int rem = inst->tx_data_len - inst->tx_data_pos;
                /* 单帧数据上限：确保 帧头(10) + 数据 ≤ 一个 RS 块可用载荷。
                 * RS 单块可用载荷 = (255 - rs_nsym) - 1，其中 1 字节为 RS 长度前缀。
                 * 使每帧恰为一个 RS 块，接收端 n_data_expected(按单块计算) 才能匹配，
                 * 避免溢出到第二个 RS 块而被接收端截断、解析失败。 */
                int max_frame_data = (255 - inst->config.rs_nsym - 1) - ATCP_FRAME_HEADER_SIZE;
                if (max_frame_data < 16) max_frame_data = 16;
                if (max_frame_data > ATCP_ARQ_MAX_BLOCK_SIZE) max_frame_data = ATCP_ARQ_MAX_BLOCK_SIZE;
                int chunk = (rem < max_frame_data) ? rem : max_frame_data;
                atcp_arq_sender_submit(&inst->arq_sender, &inst->tx_data_buf[inst->tx_data_pos], chunk, inst->tx_seq);
                uint8_t pl[300]; int pll=0; uint8_t flags=0;
                if (inst->tx_data_pos + chunk >= inst->tx_data_len) flags |= ATCP_FLAG_LAST_BLOCK;
                atcp_frame_build_payload(ATCP_FRAME_DATA, inst->tx_seq, &inst->tx_data_buf[inst->tx_data_pos], (uint16_t)chunk, flags, pl, 300, &pll);
                inst_encode_and_modulate(inst, pl, pll, ATCP_FALSE);
                uint32_t sn = inst->platform.get_time_ms(inst->platform.user_data);
                atcp_arq_sender_mark_sent(&inst->arq_sender, inst->tx_seq, sn);
                inst->tx_data_pos += chunk; inst->tx_seq++; inst->stats.frames_sent++;
                if (inst->tx_data_pos >= inst->tx_data_len) { inst->tx_data_len=0; inst->tx_data_pos=0; }
                continue;
            }
            break;
        }
    }

    /* CONNECTING 握手停等重传：定期重发上次握手帧（抗衰落/丢帧，使握手在衰落间隙恢复推进） */
    if (inst->state == ATCP_STATE_CONNECTING && inst->hs_tx_len > 0 && inst->audio_out_len == 0 &&
        (uint32_t)(now - inst->hs_tx_time) >= HS_RETX_MS) {
        inst_encode_and_modulate(inst, inst->hs_tx_buf, inst->hs_tx_len, ATCP_TRUE);
        inst->hs_tx_time = now;
    }

    /* === 6. 音频输出 === */
    if (inst->audio_out_len > 0 && inst->audio_out_pos < inst->audio_out_len) {
        int to_write = inst->audio_out_len - inst->audio_out_pos;
        if (inst->platform.audio_write) {
            int written = inst->platform.audio_write(&inst->audio_out_buf[inst->audio_out_pos], to_write/2, 2, inst->platform.user_data);
            if (written > 0) inst->audio_out_pos += written*2;
        }
        if (inst->audio_out_pos >= inst->audio_out_len) { inst->audio_out_len=0; inst->audio_out_pos=0; }
    }

    /* === 7. CONNECTING 握手停滞超时保护：防止握手卡死，超时则退避重连(发起方会重发 Phase1) === */
    if (inst->state == ATCP_STATE_CONNECTING && inst->connecting_since != 0 &&
        (uint32_t)(now - inst->connecting_since) > (uint32_t)CONNECT_TIMEOUT_MS) {
#ifdef ATCP_RECON_DEBUG
        fprintf(stderr, "[RECON] init=%d CONNECTING-timeout -> RECONNECTING\n", inst->is_initiator);
#endif
        if (inst->auto_reconnect && inst->reconnect_attempts < inst->config.reconnect_max_attempts) {
            inst->state = ATCP_STATE_RECONNECTING; inst->reconnect_timer = now;
        } else {
            inst->state = ATCP_STATE_DISCONNECTED; return ATCP_ERR_TIMEOUT;
        }
    }
    return ATCP_OK;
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
    return inst->audio_buf_size;
}

int atcp_get_link_quality(const atcp_instance_t *inst)
{
    if (!inst) return 0;
    return calc_link_quality(inst);
}
