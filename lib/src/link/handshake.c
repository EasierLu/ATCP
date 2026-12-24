#include "handshake.h"
#include "frame.h"
#include "../modulation/qam.h"
#include <math.h>
#include <string.h>

static void put_u16(uint8_t *p, int value)
{
    p[0] = (uint8_t)(value >> 8);
    p[1] = (uint8_t)value;
}

static int get_u16(const uint8_t *p)
{
    return (int)p[0] * 256 + p[1];
}

static void put_u32(uint8_t *p, uint32_t value)
{
    put_u16(p, (int)(value >> 16));
    put_u16(p + 2, (int)(value & 0xffffu));
}

static uint32_t get_u32(const uint8_t *p)
{
    return ((uint32_t)get_u16(p) << 16) | (uint32_t)get_u16(p + 2);
}

void atcp_handshake_init(atcp_handshake_t *hs, atcp_bool_t initiator, uint32_t id)
{
    if (!hs) return;
    memset(hs, 0, sizeof(*hs));
    hs->id = id;
    hs->initiator = initiator;
    hs->state = initiator ? ATCP_HS_WAIT_CHALLENGE : ATCP_HS_WAIT_HELLO;
}

/* 物理参数必须预先匹配。起始阶数、最高阶数、聚合数量和导频间距可取交集。 */
atcp_status_t atcp_handshake_encode(const atcp_config_t *cfg, uint32_t id, uint32_t echo,
                                    uint8_t *msg)
{
    if (!cfg || !msg || !id) return ATCP_ERR_INVALID_PARAM;
    int initial = atcp_qam_code(cfg->qam_order), maximum = atcp_qam_code(cfg->max_qam_order);
    if (initial < 0 || maximum < initial || cfg->max_codewords < 1 ||
        cfg->max_codewords > ATCP_MAX_CODEWORDS || cfg->pilot_interval < 0 ||
        cfg->pilot_interval > 256 || (cfg->supported_features & ~ATCP_SUPPORTED_FEATURES) ||
        (cfg->required_features & ~cfg->supported_features)) return ATCP_ERR_INVALID_PARAM;
    msg[0] = ATCP_PROTOCOL_VERSION;
    msg[1] = (uint8_t)((initial << 4) | maximum);
    msg[2] = (uint8_t)cfg->max_codewords;
    msg[3] = (uint8_t)cfg->rs_nsym;
    put_u32(msg + 4, (uint32_t)cfg->sample_rate);
    put_u16(msg + 8, cfg->n_fft);
    put_u16(msg + 10, cfg->cp_len);
    put_u16(msg + 12, cfg->sub_low);
    put_u16(msg + 14, cfg->sub_high);
    put_u16(msg + 16, cfg->n_train);
    put_u16(msg + 18, cfg->pilot_interval);
    put_u32(msg + 20, cfg->train_seed);
    put_u32(msg + 24, id);
    put_u32(msg + 28, echo);
    put_u16(msg + 32, cfg->supported_features);
    put_u16(msg + 34, cfg->required_features);
    return ATCP_OK;
}

atcp_status_t atcp_handshake_decode(const atcp_config_t *cfg, const uint8_t *msg, int len,
                                    atcp_hs_caps_t *peer)
{
    if (!cfg || !msg || len != ATCP_HS_MSG_SIZE || !peer) return ATCP_ERR_INVALID_PARAM;
    if (msg[0] != ATCP_PROTOCOL_VERSION || msg[3] != cfg->rs_nsym ||
        get_u32(msg + 4) != (uint32_t)cfg->sample_rate ||
        get_u16(msg + 8) != cfg->n_fft || get_u16(msg + 10) != cfg->cp_len ||
        get_u16(msg + 12) != cfg->sub_low || get_u16(msg + 14) != cfg->sub_high ||
        get_u16(msg + 16) != cfg->n_train || get_u32(msg + 20) != cfg->train_seed)
        return ATCP_ERR_PROFILE;

    atcp_hs_caps_t caps;
    caps.initial_order = atcp_qam_order(msg[1] >> 4);
    caps.max_order = atcp_qam_order(msg[1] & 15);
    caps.max_words = msg[2];
    caps.pilot_interval = get_u16(msg + 18);
    caps.id = get_u32(msg + 24);
    caps.echo = get_u32(msg + 28);
    caps.supported = (uint16_t)get_u16(msg + 32);
    caps.required = (uint16_t)get_u16(msg + 34);
    /* 未知可选位不生效，任一端的必需位必须在交集中。 */
    uint16_t common = (uint16_t)(caps.supported & cfg->supported_features);
    if ((caps.required | cfg->required_features) & ~common) return ATCP_ERR_PROFILE;
    if (!caps.id || !caps.initial_order || caps.max_order < caps.initial_order ||
        caps.max_words < 1 || caps.max_words > ATCP_MAX_CODEWORDS || caps.pilot_interval > 256)
        return ATCP_ERR_INVALID_PARAM;
    *peer = caps;
    return ATCP_OK;
}

static int same_peer(const atcp_hs_caps_t *a, const atcp_hs_caps_t *b)
{
    return a->id == b->id && a->initial_order == b->initial_order &&
           a->max_order == b->max_order && a->max_words == b->max_words &&
           a->pilot_interval == b->pilot_interval &&
           a->supported == b->supported && a->required == b->required;
}

atcp_status_t atcp_handshake_process(atcp_handshake_t *hs, uint16_t step, const atcp_hs_caps_t *peer,
                                     uint32_t probe_id, float snr_db, atcp_hs_action_t *action)
{
    if (!hs || !hs->id || !peer || !peer->id || !action || !isfinite(snr_db))
        return ATCP_ERR_INVALID_PARAM;
    *action = ATCP_HS_IGNORE;
    if (hs->initiator) {
        if (peer->echo != hs->id) return ATCP_OK;
        if (step == ATCP_HS_CHALLENGE && hs->state == ATCP_HS_WAIT_CHALLENGE) {
            if (snr_db < 6.0f) return ATCP_ERR_QUALITY_LOW;
            hs->peer = *peer;
            hs->state = ATCP_HS_WAIT_READY;
            *action = ATCP_HS_SEND;
        } else if (hs->state == ATCP_HS_WAIT_READY && same_peer(&hs->peer, peer)) {
            if (step == ATCP_HS_CHALLENGE) *action = ATCP_HS_SEND;
            if (step == ATCP_HS_READY) {
                hs->state = ATCP_HS_ESTABLISHED;
                *action = ATCP_HS_OPEN;
            }
        }
        return ATCP_OK;
    }

    if (step == ATCP_HS_HELLO && !peer->echo) {
        if (hs->state == ATCP_HS_ESTABLISHED) {
            if (peer->id == hs->peer.id) return ATCP_OK;
            if (!same_peer(&hs->candidate, peer)) {
                if (!probe_id || probe_id == hs->id) return ATCP_ERR_INVALID_PARAM;
                hs->candidate = *peer;
                hs->candidate_id = probe_id;
            }
            *action = ATCP_HS_PROBE;
        } else {
            if (peer->id == hs->peer.id && !same_peer(&hs->peer, peer)) return ATCP_OK;
            hs->peer = *peer;
            hs->state = ATCP_HS_WAIT_CONFIRM;
            *action = ATCP_HS_SEND;
        }
    } else if (step == ATCP_HS_CONFIRM && peer->echo) {
        if (peer->echo == hs->id && same_peer(&hs->peer, peer)) {
            if (hs->state == ATCP_HS_WAIT_CONFIRM) {
                if (snr_db < 6.0f) return ATCP_ERR_QUALITY_LOW;
                hs->state = ATCP_HS_ESTABLISHED;
                *action = ATCP_HS_OPEN;
            } else if (hs->state == ATCP_HS_ESTABLISHED) {
                *action = ATCP_HS_SEND;  /* 最终 READY 丢失，补发但不清空窗口。 */
            }
        } else if (hs->state == ATCP_HS_ESTABLISHED && peer->echo == hs->candidate_id &&
                   same_peer(&hs->candidate, peer) && snr_db >= 6.0f) {
            hs->id = hs->candidate_id;
            hs->candidate_id = 0;
            hs->candidate.id = 0;
            hs->peer = *peer;
            *action = ATCP_HS_REPLACE;
        }
    }
    return ATCP_OK;
}

atcp_hs_step_t atcp_handshake_reply(const atcp_handshake_t *hs)
{
    if (hs->initiator)
        return hs->state == ATCP_HS_WAIT_CHALLENGE ? ATCP_HS_HELLO : ATCP_HS_CONFIRM;
    return hs->state == ATCP_HS_ESTABLISHED ? ATCP_HS_READY : ATCP_HS_CHALLENGE;
}

uint32_t atcp_hs_session_id(uint32_t initiator, uint32_t responder)
{
    /* 仅用于识别意外延迟的旧帧，0 留给握手。 */
    uint32_t id = initiator * 2654435761u + responder * 2246822519u;
    return id ? id : 1u;
}
