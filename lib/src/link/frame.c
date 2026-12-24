#include "frame.h"
#include "ack.h"
#include "handshake.h"
#include "../coding/crc32.h"
#include "../modulation/qam.h"
#include "../modulation/ofdm.h"
#include <limits.h>
#include <string.h>

/* v1 只解释已定义的类型、长度与标志组合。功能是否已协商由集成层判断。 */
static int valid_frame(uint32_t session, atcp_frame_type_t type, uint16_t seq,
                       const uint8_t *data, uint16_t length, uint8_t flags)
{
    if (length && !data) return 0;
    if (type == ATCP_FRAME_HANDSHAKE)
        return !session && !flags && seq <= ATCP_HS_READY && length == ATCP_HS_MSG_SIZE;
    if (!session) return 0;

    switch (type) {
    case ATCP_FRAME_DATA: {
        int prefix = flags & ATCP_FLAG_DATA_ACK ? ATCP_ACK_DATA_SIZE : 0;
        int allowed = ATCP_FLAG_LAST_BLOCK | ATCP_FLAG_DATA_ACK;
        if (prefix && (flags & ATCP_FLAG_DATA_RATE)) allowed |= ATCP_FLAG_DATA_RATE | 0x70;
        return !(flags & ~allowed) && length > prefix &&
               length <= ATCP_CODEWORD_BYTES - 2 - ATCP_FRAME_HEADER_SIZE;
    }
    case ATCP_FRAME_ACK:
        return length == ATCP_ACK_DATA_SIZE &&
               (!flags || (flags & 0xf8) == ATCP_FLAG_RATE_VALID);
    case ATCP_FRAME_HEARTBEAT:
        return !seq && !length && (!flags || flags == ATCP_FLAG_WINDOW_PROBE);
    case ATCP_FRAME_RATE_CHANGE:
        return !seq && !flags && length == 1 && data[0] < ATCP_QAM_ORDERS;
    default:
        return 0;
    }
}

/* CRC 仅覆盖帧头前六字节及正文，握手的 session 固定为 0。 */
static uint32_t frame_crc(uint32_t session, const uint8_t *payload, int length)
{
    uint32_t crc = atcp_crc32_update(0xffffffffu ^ session, payload, 6);
    if (length) crc = atcp_crc32_update(crc, payload + ATCP_FRAME_HEADER_SIZE, length);
    return crc ^ 0xffffffffu;
}

atcp_status_t atcp_frame_build_session(uint32_t session, atcp_frame_type_t type, uint16_t seq,
                                       const uint8_t *data, uint16_t data_len, uint8_t flags,
                                       uint8_t *payload_out, int payload_out_size, int *payload_len)
{
    if (!payload_out || !payload_len || !valid_frame(session, type, seq, data, data_len, flags))
        return ATCP_ERR_INVALID_PARAM;
    int required = ATCP_FRAME_HEADER_SIZE + (int)data_len;
    if (required > payload_out_size) return ATCP_ERR_BUFFER_FULL;

    payload_out[0] = (uint8_t)type;
    payload_out[1] = (uint8_t)(seq >> 8);
    payload_out[2] = (uint8_t)seq;
    payload_out[3] = (uint8_t)(data_len >> 8);
    payload_out[4] = (uint8_t)data_len;
    payload_out[5] = flags;
    if (data_len) memcpy(payload_out + ATCP_FRAME_HEADER_SIZE, data, data_len);
    uint32_t crc = frame_crc(session, payload_out, data_len);
    payload_out[6] = (uint8_t)(crc >> 24);
    payload_out[7] = (uint8_t)(crc >> 16);
    payload_out[8] = (uint8_t)(crc >> 8);
    payload_out[9] = (uint8_t)crc;
    *payload_len = required;
    return ATCP_OK;
}

atcp_status_t atcp_frame_parse_session(uint32_t session, const uint8_t *payload, int payload_len,
                                       atcp_frame_header_t *header)
{
    if (!payload || !header || payload_len < ATCP_FRAME_HEADER_SIZE)
        return ATCP_ERR_INVALID_PARAM;
    atcp_frame_header_t h;
    h.type = payload[0];
    h.seq = (uint16_t)((payload[1] << 8) | payload[2]);
    h.payload_len = (uint16_t)((payload[3] << 8) | payload[4]);
    h.flags = payload[5];
    h.crc = ((uint32_t)payload[6] << 24) | ((uint32_t)payload[7] << 16) |
            ((uint32_t)payload[8] << 8) | payload[9];
    if (h.payload_len != payload_len - ATCP_FRAME_HEADER_SIZE) return ATCP_ERR_INVALID_PARAM;
    if (frame_crc(session, payload, h.payload_len) != h.crc) return ATCP_ERR_CRC_FAIL;
    if (!valid_frame(session, (atcp_frame_type_t)h.type, h.seq,
                     payload + ATCP_FRAME_HEADER_SIZE, h.payload_len, h.flags))
        return ATCP_ERR_INVALID_PARAM;

    *header = h;
    return ATCP_OK;
}

/* ---------- 辅助计算 ---------- */

static int symbol_count(int coded_bytes, int subs, int order)
{
    int bits = atcp_qam_bits_per_symbol(order);
    if (coded_bytes <= 0 || subs <= 0 || bits <= 0) return 0;
    int64_t capacity = (int64_t)subs * bits;
    int64_t count = ((int64_t)coded_bytes * 8 + capacity - 1) / capacity;
    return count <= INT_MAX ? (int)count : 0;
}

int atcp_frame_calc_ofdm_symbols(int coded_bytes, const atcp_config_t *cfg)
{
    return cfg ? symbol_count(coded_bytes, atcp_ofdm_num_subcarriers(cfg), cfg->qam_order) : 0;
}

int atcp_frame_capacity(const atcp_config_t *cfg)
{
    if (!cfg || cfg->rs_nsym <= 0 || cfg->rs_nsym >= ATCP_CODEWORD_BYTES - 1 - ATCP_FRAME_HEADER_SIZE)
        return 0;
    return ATCP_CODEWORD_BYTES - cfg->rs_nsym - 1 - ATCP_FRAME_HEADER_SIZE;
}

/* 聚合后的帧始终不长于单码字 QPSK，收发缓冲只需按该上限分配。 */
int atcp_frame_word_limit(const atcp_config_t *cfg, int order, int max_words)
{
    int subs = atcp_ofdm_num_subcarriers(cfg);
    int limit = symbol_count(ATCP_CODEWORD_BYTES, subs, 4);
    if (max_words < 1 || max_words > ATCP_MAX_CODEWORDS || !limit || atcp_qam_code(order) < 0)
        return 0;
    while (max_words > 1 && symbol_count(max_words * ATCP_CODEWORD_BYTES, subs, order) > limit)
        max_words--;
    return max_words;
}

atcp_status_t atcp_frame_plan(const atcp_config_t *cfg, atcp_burst_kind_t kind,
                              int order, int words, int data_len, int pilot_interval,
                              atcp_frame_plan_t *out)
{
    int capacity = atcp_frame_capacity(cfg);
    int subs = atcp_ofdm_num_subcarriers(cfg);
    int code = atcp_qam_code(order);
    if (!out || !capacity || !subs || subs > 256 || code < 0 || words < 1 ||
        words > atcp_frame_word_limit(cfg, order, ATCP_MAX_CODEWORDS) ||
        pilot_interval < 0 || pilot_interval > 256 || data_len < 0 || data_len > words * capacity)
        return ATCP_ERR_INVALID_PARAM;

    int prefix = ATCP_CODEWORD_BYTES - capacity;
    int bytes = ATCP_CODEWORD_BYTES;
    int tag = 0;
    if (kind == ATCP_BURST_HANDSHAKE) {
        if (order != 4 || words != 1 || data_len != ATCP_HS_MSG_SIZE)
            return ATCP_ERR_INVALID_PARAM;
        bytes = prefix + ATCP_HS_MSG_SIZE;
    } else if (kind == ATCP_BURST_CONTROL) {
        if (order != 4 || words != 1 || data_len > ATCP_ACK_DATA_SIZE) return ATCP_ERR_INVALID_PARAM;
        bytes = prefix + ATCP_ACK_DATA_SIZE; /* ACK 最大净荷，保留完整 RS 校验 */
    } else if (kind == ATCP_BURST_DATA && data_len > 0) {
        if (words == 1 && data_len <= 32 && capacity > 32) {
            bytes = prefix + 32;
            tag = 3;
        } else if (words == 1 && data_len <= 96 && capacity > 96) {
            bytes = prefix + 96;
            tag = 6;
        }
    } else return ATCP_ERR_INVALID_PARAM;

    int symbols = symbol_count(bytes * words, subs, order);
    if (symbols < 1 || symbols > 63) return ATCP_ERR_INVALID_PARAM;
    out->kind = kind;
    out->words = words;
    out->order = order;
    out->data_symbols = symbols;
    out->bytes_per_word = bytes;
    out->pilots = 0;
    out->signal = kind == ATCP_BURST_HANDSHAKE ? ATCP_SIGNAL_HANDSHAKE : 0;
    if (kind == ATCP_BURST_DATA) {
        /* 高两位为码字数，接着三位为阶数代码，低三位校验并区分缩短长度。 */
        int check = (code ^ words ^ 5 ^ tag) & 7;
        out->signal = (uint8_t)((words << 6) | (code << 3) | check);
        if (pilot_interval) {
            int bits = atcp_qam_bits_per_symbol(order) * symbols;
            int spare = subs - (bytes * words * 8 + bits - 1) / bits;
            out->pilots = subs / pilot_interval;
            if (out->pilots > spare) out->pilots = spare;
        }
    }
    return ATCP_OK;
}

atcp_status_t atcp_frame_plan_decode(const atcp_config_t *cfg, uint8_t signal,
                                     int max_order, int max_words, int pilot_interval,
                                     atcp_frame_plan_t *out)
{
    if (!out || !cfg) return ATCP_ERR_INVALID_PARAM;
    int words = 1, order = 4, data_len = 0;
    atcp_burst_kind_t kind = ATCP_BURST_CONTROL;
    if (signal == ATCP_SIGNAL_HANDSHAKE) {
        kind = ATCP_BURST_HANDSHAKE;
        data_len = ATCP_HS_MSG_SIZE;
    } else if (signal) {
        int code = (signal >> 3) & 7;
        words = signal >> 6;
        int tag = (signal & 7) ^ code ^ words ^ 5;
        if (!words || words > max_words || (tag != 0 && tag != 3 && tag != 6))
            return ATCP_ERR_SYNC_FAIL;
        order = atcp_qam_order(code);
        if (order > max_order) return ATCP_ERR_SYNC_FAIL;
        data_len = tag == 3 ? 32 : tag == 6 ? 96 : atcp_frame_capacity(cfg) * words;
        kind = ATCP_BURST_DATA;
    }
    if (atcp_frame_plan(cfg, kind, order, words, data_len, pilot_interval, out) != ATCP_OK ||
        out->signal != signal)
        return ATCP_ERR_SYNC_FAIL;
    return ATCP_OK;
}

int atcp_rate_select(const atcp_config_t *cfg, float snr, int max_order, int max_words)
{
    /* 初始门限按差分信道观测的 SNR 标定，另加调用方的链路余量。 */
    static const float minimum[ATCP_QAM_ORDERS] =
        { -100.0f, 13.0f, 19.0f, 26.0f, 30.0f, 32.0f, 36.0f, 39.0f };
    if (!cfg || atcp_qam_code(max_order) < 0) return 4;
    int best = 4, best_words = 0, best_cost = 0;
    int subs = atcp_ofdm_num_subcarriers(cfg);
    for (int i = 0; i < ATCP_QAM_ORDERS; i++) {
        int order = atcp_qam_order(i);
        if (order > max_order || !(snr - cfg->snr_margin_db >= minimum[i])) break;
        int words = atcp_frame_word_limit(cfg, order, max_words);
        if (!words) continue;
        int cost = cfg->n_train + 1 + symbol_count(ATCP_CODEWORD_BYTES * words, subs, order);
        if (!best_words || cost * best_words < best_cost * words) {
            best = order;
            best_words = words;
            best_cost = cost;
        }
    }
    return best;
}

int atcp_rate_for_payload(const atcp_config_t *cfg, int order, int words, int data_len)
{
    atcp_frame_plan_t best, candidate;
    if (atcp_frame_plan(cfg, ATCP_BURST_DATA, order, words, data_len, 0, &best) != ATCP_OK)
        return order;
    for (int i = 0; i < atcp_qam_code(order); i++) {
        int lower = atcp_qam_order(i);
        if (atcp_frame_plan(cfg, ATCP_BURST_DATA, lower, words, data_len, 0, &candidate) == ATCP_OK &&
            candidate.data_symbols == best.data_symbols)
            return lower;
    }
    return order;
}
