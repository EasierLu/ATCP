#ifndef ATCP_HANDSHAKE_H
#define ATCP_HANDSHAKE_H
#include "../../include/atcp/config.h"

/* 每一步重复同一份本端能力，由帧头 seq 标识步骤。 */
#define ATCP_HS_MSG_SIZE 36

typedef enum {
    ATCP_HS_HELLO = 0,
    ATCP_HS_CHALLENGE,
    ATCP_HS_CONFIRM,
    ATCP_HS_READY
} atcp_hs_step_t;

typedef struct {
    uint32_t id, echo;
    uint16_t supported, required;
    int initial_order, max_order, max_words, pilot_interval;
} atcp_hs_caps_t;

typedef enum {
    ATCP_HS_WAIT_HELLO,
    ATCP_HS_WAIT_CHALLENGE,
    ATCP_HS_WAIT_CONFIRM,
    ATCP_HS_WAIT_READY,
    ATCP_HS_ESTABLISHED
} atcp_hs_state_t;

typedef struct {
    atcp_hs_state_t state;
    atcp_bool_t initiator;
    uint32_t id;
    atcp_hs_caps_t peer;
    /* 响应端保留当前会话，直至新请求正确回显独立的询问标识。 */
    uint32_t candidate_id;
    atcp_hs_caps_t candidate;
} atcp_handshake_t;

typedef enum {
    ATCP_HS_IGNORE,
    ATCP_HS_SEND,
    ATCP_HS_PROBE,
    ATCP_HS_OPEN,
    ATCP_HS_REPLACE
} atcp_hs_action_t;

void atcp_handshake_init(atcp_handshake_t *hs, atcp_bool_t initiator, uint32_t id);
atcp_status_t atcp_handshake_encode(const atcp_config_t *cfg, uint32_t id, uint32_t echo,
                                    uint8_t *msg);
atcp_status_t atcp_handshake_decode(const atcp_config_t *cfg, const uint8_t *msg, int len,
                                    atcp_hs_caps_t *peer);
atcp_status_t atcp_handshake_process(atcp_handshake_t *hs, uint16_t step, const atcp_hs_caps_t *peer,
                                     uint32_t probe_id, float snr_db, atcp_hs_action_t *action);
atcp_hs_step_t atcp_handshake_reply(const atcp_handshake_t *hs);
uint32_t atcp_hs_session_id(uint32_t initiator, uint32_t responder);

#endif
