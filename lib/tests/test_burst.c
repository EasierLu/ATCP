/* 信令、压紧位流、缩短码字和会话校验的互通测试。 */
#include "link/frame.h"
#include "link/handshake.h"
#include "modulation/burst.h"
#include "coding/reed_solomon.h"
#include "coding/crc32.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define REQUIRE(expr) do { if (!(expr)) { \
    fprintf(stderr, "line %d: %s\n", __LINE__, #expr); exit(1); \
} } while (0)

static int tested;

static void check_plan(const atcp_config_t *cfg, atcp_burst_kind_t kind, int order, int words, int len)
{
    atcp_frame_plan_t plan, parsed;
    int subs = cfg->sub_high - cfg->sub_low + 1;
    const atcp_qam_profile_t *qam = atcp_qam_profile(order);
    REQUIRE(atcp_frame_plan(cfg, kind, order, words, len, cfg->pilot_interval, &plan) == ATCP_OK);
    atcp_complex_t symbols[256], h[256];
    for (int i = 0; i < subs; i++) { h[i].re = 1; h[i].im = 0; }
    uint8_t signal = 0;
    atcp_signal_build(plan.signal, symbols, subs);
    REQUIRE(atcp_signal_read(symbols, h, subs, &signal) > 0.999f && signal == plan.signal);
    REQUIRE(atcp_frame_plan_decode(cfg, plan.signal, order, words,
                                   cfg->pilot_interval, &parsed) == ATCP_OK);
    REQUIRE(parsed.data_symbols == plan.data_symbols && parsed.order == order && parsed.words == words);
    REQUIRE(parsed.pilots == plan.pilots && parsed.bytes_per_word == plan.bytes_per_word && parsed.kind == kind);
    REQUIRE(plan.data_symbols <= (2040 + 2 * subs - 1) / (2 * subs));
    REQUIRE(plan.pilots >= 0 && plan.pilots < subs);
    int bytes = plan.bytes_per_word * words;
    REQUIRE(bytes > 0 && bytes <= 765);
    uint8_t tx[765], rx[766];
    for (int i = 0; i < bytes; i++) tx[i] = (uint8_t)(127 * i + 1);
    memset(rx, 0xa5, sizeof(rx));
    atcp_burst_scramble(tx, bytes, plan.signal);
    int start = 0, end = 0;
    for (int i = 0; i < plan.data_symbols; i++) {
        atcp_burst_map(tx, bytes, &start, qam, plan.pilots, i, symbols, subs);
        atcp_burst_track_pilots(symbols, subs, cfg->sub_low, plan.pilots, i);
        atcp_burst_slice(symbols, subs, qam, plan.pilots, rx, bytes, &end);
    }
    REQUIRE(start == bytes * 8 && end == start && rx[bytes] == 0xa5);
    atcp_burst_scramble(rx, bytes, plan.signal);
    for (int i = 0; i < bytes; i++) REQUIRE(rx[i] == (uint8_t)(127 * i + 1));
    tested++;
}

static void check_headers(atcp_config_t *cfg)
{
    int capacity = atcp_frame_capacity(cfg);
    const int sizes[] = { 1, 32, 33, 96, 97, capacity };
    int expected = 2;
    check_plan(cfg, ATCP_BURST_HANDSHAKE, 4, 1, ATCP_HS_MSG_SIZE);
    check_plan(cfg, ATCP_BURST_CONTROL, 4, 1, 3);
    for (int i = 0; i < ATCP_QAM_ORDERS; i++) {
        int order = atcp_qam_order(i);
        int limit = atcp_frame_word_limit(cfg, order, ATCP_MAX_CODEWORDS);
        REQUIRE(limit >= 1 && limit <= ATCP_MAX_CODEWORDS);
        for (int j = 0; j < 6; j++)
            if (sizes[j] <= capacity) check_plan(cfg, ATCP_BURST_DATA, order, 1, sizes[j]);
        for (int w = 2; w <= limit; w++)
            check_plan(cfg, ATCP_BURST_DATA, order, w, w * capacity);
        expected += limit + (capacity > 32) + (capacity > 96);
    }
    int valid = 0;
    for (int s = 0; s < 256; s++) {
        atcp_frame_plan_t p;
        if (atcp_frame_plan_decode(cfg, (uint8_t)s, 4096, 3, cfg->pilot_interval, &p) != ATCP_OK)
            continue;
        REQUIRE(p.signal == s && p.data_symbols > 0 && p.data_symbols <= 63);
        REQUIRE(p.bytes_per_word <= 255 && p.words <= 3);
        if (p.kind == ATCP_BURST_DATA && (p.words > 1 || p.order > 4)) {
            REQUIRE(atcp_frame_plan_decode(cfg, (uint8_t)s, 4, 1, cfg->pilot_interval, &p)
                    == ATCP_ERR_SYNC_FAIL);
        }
        valid++;
    }
    REQUIRE(valid == expected);
}

static void check_shortening(void)
{
    atcp_rs_t rs;
    uint8_t msg[255], coded[256], out[255];
    const int lengths[] = { 62, 91, 155, 255 };
    REQUIRE(atcp_rs_init(&rs, 48) == ATCP_OK);
    for (int i = 0; i < 255; i++) msg[i] = (uint8_t)(i + 3);
    for (int j = 0; j < 4; j++) {
        int n = lengths[j], len = n - 49, decoded = 0;
        memset(coded, 0xa5, sizeof(coded));
        REQUIRE(atcp_rs_encode_short(&rs, msg, len + 1, coded, n) == ATCP_ERR_INVALID_PARAM);
        REQUIRE(atcp_rs_encode_short(&rs, msg, len, coded, n) == ATCP_OK && coded[n] == 0xa5);
        /* 破坏长度、数据和校验区共 24 个字节，达到纠错上限。 */
        for (int i = 0; i < 12; i++) {
            coded[i] ^= 0xa5;
            coded[n - i - 1] ^= 0x7e;
        }
        memset(out, 0xa5, sizeof(out));
        REQUIRE(atcp_rs_decode_short(&rs, coded, n, out, &decoded) == ATCP_OK);
        REQUIRE(decoded == len && memcmp(msg, out, len) == 0 && out[len] == 0xa5);
    }
    atcp_frame_header_t h;
    int len = 0;
    atcp_crc32_init();
    REQUIRE(atcp_frame_build_session(1234, ATCP_FRAME_DATA, 65535, msg, 196, ATCP_FLAG_LAST_BLOCK,
                                     coded, 255, &len) == ATCP_OK);
    REQUIRE(atcp_frame_parse_session(1234, coded, len, &h) == ATCP_OK);
    REQUIRE(atcp_frame_parse_session(1235, coded, len, &h) == ATCP_ERR_CRC_FAIL);
    REQUIRE(atcp_frame_parse_session(0, coded, len, &h) == ATCP_ERR_CRC_FAIL);
    REQUIRE(atcp_frame_parse_session(1234, coded, len - 1, &h) == ATCP_ERR_INVALID_PARAM);
}

/* 在接收方向用独立的头部拼接重算 CRC，确保成功校验过的未知标志也会被拒绝。 */
static void check_flags(void)
{
    uint8_t body[ATCP_HS_MSG_SIZE] = {1}, wire[ATCP_CODEWORD_BYTES];
    const int lengths[] = {0, 4, 3, ATCP_HS_MSG_SIZE, 0, 1};
    for (int type = 1; type <= 5; type++) {
        int n = lengths[type];
        uint32_t session = type == ATCP_FRAME_HANDSHAKE ? 0 : 7;
        for (int flags = 0; flags < 256; flags++) {
            int valid = 0;
            switch (type) {
            case ATCP_FRAME_DATA:
                valid = flags == 0 || flags == 2 || flags == 128 || flags == 130 ||
                        ((flags & 0x8d) == 0x88);
                break;
            case ATCP_FRAME_ACK:
                valid = !flags || (flags >= 128 && flags <= 135);
                break;
            case ATCP_FRAME_HEARTBEAT:
                valid = !flags || flags == 8;
                break;
            default:
                valid = !flags;
            }
            atcp_status_t expected = valid ? ATCP_OK : ATCP_ERR_INVALID_PARAM;
            int len = 0;
            REQUIRE(atcp_frame_build_session(session, (atcp_frame_type_t)type, 0, body,
                                              (uint16_t)n, (uint8_t)flags, wire, sizeof(wire), &len) == expected);
            uint8_t raw[ATCP_CODEWORD_BYTES] = {0};
            raw[0] = (uint8_t)type;
            raw[4] = (uint8_t)n;
            raw[5] = (uint8_t)flags;
            memcpy(raw + 10, body, (size_t)n);
            uint32_t crc = atcp_crc32_update(0xffffffffu ^ session, raw, 6);
            crc = atcp_crc32_update(crc, raw + 10, n) ^ 0xffffffffu;
            for (int j = 0; j < 4; j++) raw[6 + j] = (uint8_t)(crc >> (24 - 8 * j));
            atcp_frame_header_t h;
            REQUIRE(atcp_frame_parse_session(session, raw, n + 10, &h) == expected);
            if (valid) {
                REQUIRE(len == n + 10 && !memcmp(raw, wire, (size_t)len));
                REQUIRE(h.type == type && !h.seq && h.payload_len == n && h.flags == flags && h.crc == crc);
            }
        }
    }
    int len = -1;
    memset(wire, 0xA5, sizeof(wire));
    REQUIRE(atcp_frame_build_session(7, ATCP_FRAME_DATA, 0, body, 4, 0, wire, 13, &len) == ATCP_ERR_BUFFER_FULL);
    REQUIRE(wire[0] == 0xA5 && wire[13] == 0xA5 && len == -1);
    REQUIRE(atcp_frame_build_session(7, ATCP_FRAME_DATA, 0, body, 3, 128, wire, 255, &len) == ATCP_ERR_INVALID_PARAM);
    REQUIRE(atcp_frame_build_session(0, ATCP_FRAME_DATA, 0, body, 4, 0, wire, 255, &len) == ATCP_ERR_INVALID_PARAM);
    REQUIRE(atcp_frame_build_session(7, ATCP_FRAME_ACK, 0, body, 2, 0, wire, 255, &len) == ATCP_ERR_INVALID_PARAM);
    REQUIRE(atcp_frame_build_session(0, ATCP_FRAME_HANDSHAKE, 4, body, 36, 0, wire, 255, &len) == ATCP_ERR_INVALID_PARAM);
    REQUIRE(atcp_frame_build_session(7, ATCP_FRAME_HEARTBEAT, 0, body, 1, 0, wire, 255, &len) == ATCP_ERR_INVALID_PARAM);
    REQUIRE(atcp_frame_build_session(7, (atcp_frame_type_t)6, 0, body, 1, 0, wire, 255, &len) == ATCP_ERR_INVALID_PARAM);
    body[0] = 8;
    REQUIRE(atcp_frame_build_session(7, ATCP_FRAME_RATE_CHANGE, 0, body, 1, 0, wire, 255, &len) == ATCP_ERR_INVALID_PARAM);
}

int main(void)
{
    atcp_config_t cfg = atcp_config_default();
    const int carriers[] = { 17, 64, 199, 204, 256 };
    const int parity[] = { 1, 48, 148, 208 };
    const int interval[] = { 0, 1, 10, 256 };
    for (int i = 0; i < 5; i++) {
        cfg.n_fft = carriers[i] == 256 ? 1024 : 512;
        cfg.sub_high = cfg.sub_low + carriers[i] - 1;
        for (int j = 0; j < 4; j++) {
            cfg.rs_nsym = parity[j];
            for (int k = 0; k < 4; k++) {
                cfg.pilot_interval = interval[k];
                check_headers(&cfg);
            }
        }
    }
    check_shortening();
    check_flags();
    printf("%d burst plans passed\n", tested);
    return 0;
}
