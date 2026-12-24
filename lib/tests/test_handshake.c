/* 第一版握手的固定字节序、版本检查、可选能力与重复消息。 */
#include "link/handshake.h"
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define REQUIRE(expr) do { if (!(expr)) { \
    fprintf(stderr, "line %d: %s\n", __LINE__, #expr); exit(1); \
} } while (0)

static atcp_hs_caps_t caps(uint32_t id, uint32_t echo)
{
    atcp_config_t cfg = atcp_config_default();
    atcp_hs_caps_t result;
    uint8_t body[ATCP_HS_MSG_SIZE];
    REQUIRE(atcp_handshake_encode(&cfg, id, echo, body) == ATCP_OK);
    REQUIRE(atcp_handshake_decode(&cfg, body, sizeof(body), &result) == ATCP_OK);
    return result;
}

static void test_wire(void)
{
    const uint8_t expected[] = {
        1, 0x15, 3, 48, 0, 0, 0xac, 0x44, 2, 0, 0, 32, 0, 2, 0, 200,
        0, 2, 0, 10, 0, 0, 0, 42, 1, 2, 3, 4, 5, 6, 7, 8, 0, 1, 0, 0
    };
    atcp_config_t cfg = atcp_config_default();
    uint8_t msg[ATCP_HS_MSG_SIZE + 1];
    atcp_hs_caps_t peer;
    memset(msg, 0x55, sizeof(msg));
    REQUIRE(atcp_handshake_encode(&cfg, 0x01020304u, 0x05060708u, msg) == ATCP_OK);
    REQUIRE(sizeof(expected) == ATCP_HS_MSG_SIZE && !memcmp(expected, msg, sizeof(expected)));
    REQUIRE(msg[ATCP_HS_MSG_SIZE] == 0x55);
    REQUIRE(atcp_handshake_decode(&cfg, msg, ATCP_HS_MSG_SIZE, &peer) == ATCP_OK);
    REQUIRE(peer.id == 0x01020304u && peer.echo == 0x05060708u && peer.initial_order == 16 &&
            peer.max_order == 1024 && peer.max_words == 3 && peer.pilot_interval == 10);
    for (int n = 0; n <= ATCP_HS_MSG_SIZE + 1; n++)
        if (n != ATCP_HS_MSG_SIZE)
            REQUIRE(atcp_handshake_decode(&cfg, msg, n, &peer) == ATCP_ERR_INVALID_PARAM);
    const int physical[] = {0, 3, 4, 7, 9, 11, 13, 15, 17, 20, 23};
    for (size_t i = 0; i < sizeof(physical) / sizeof(physical[0]); i++) {
        msg[physical[i]] ^= 0x80;
        REQUIRE(atcp_handshake_decode(&cfg, msg, ATCP_HS_MSG_SIZE, &peer) == ATCP_ERR_PROFILE);
        msg[physical[i]] ^= 0x80;
    }
    for (int version = 0; version < 256; version++) {
        msg[0] = (uint8_t)version;
        REQUIRE(atcp_handshake_decode(&cfg, msg, ATCP_HS_MSG_SIZE, &peer) ==
                (version == ATCP_PROTOCOL_VERSION ? ATCP_OK : ATCP_ERR_PROFILE));
    }
    msg[0] = ATCP_PROTOCOL_VERSION;
    msg[32] = 0x80;  /* 将来可选的功能位可以忽略。 */
    REQUIRE(atcp_handshake_decode(&cfg, msg, ATCP_HS_MSG_SIZE, &peer) == ATCP_OK);
    msg[34] = 0x80;
    REQUIRE(atcp_handshake_decode(&cfg, msg, ATCP_HS_MSG_SIZE, &peer) == ATCP_ERR_PROFILE);
    msg[34] = msg[32] = 0;
    cfg.required_features = ATCP_FEATURE_PIGGYBACK_ACK;
    msg[33] = 0;
    REQUIRE(atcp_handshake_decode(&cfg, msg, ATCP_HS_MSG_SIZE, &peer) == ATCP_ERR_PROFILE);
    cfg.required_features = 0;
    msg[2] = 4;
    REQUIRE(atcp_handshake_decode(&cfg, msg, ATCP_HS_MSG_SIZE, &peer) == ATCP_ERR_INVALID_PARAM);
    msg[2] = 1;
    msg[1] = 0x71;
    REQUIRE(atcp_handshake_decode(&cfg, msg, ATCP_HS_MSG_SIZE, &peer) == ATCP_ERR_INVALID_PARAM);
    msg[1] = 0x88;
    REQUIRE(atcp_handshake_decode(&cfg, msg, ATCP_HS_MSG_SIZE, &peer) == ATCP_ERR_INVALID_PARAM);
    cfg.qam_order = 512;
    cfg.max_qam_order = 4096;
    REQUIRE(atcp_handshake_encode(&cfg, 1, 0, msg) == ATCP_OK && msg[1] == 0x47);
    REQUIRE(atcp_handshake_decode(&cfg, msg, ATCP_HS_MSG_SIZE, &peer) == ATCP_OK);
    REQUIRE(peer.initial_order == 512 && peer.max_order == 4096 && !peer.echo);
    REQUIRE(atcp_handshake_encode(&cfg, 0, 0, msg) == ATCP_ERR_INVALID_PARAM);
    memset(msg + 24, 0, 4);
    REQUIRE(atcp_handshake_decode(&cfg, msg, ATCP_HS_MSG_SIZE, &peer) == ATCP_ERR_INVALID_PARAM);
}

static atcp_hs_action_t process(atcp_handshake_t *hs, int step, atcp_hs_caps_t peer)
{
    atcp_hs_action_t action;
    REQUIRE(atcp_handshake_process(hs, (uint16_t)step, &peer, 99, 25, &action) == ATCP_OK);
    return action;
}

static void test_session(void)
{
    atcp_handshake_t host, device;
    atcp_handshake_init(&host, ATCP_TRUE, 11);
    atcp_handshake_init(&device, ATCP_FALSE, 22);
    atcp_hs_caps_t hello = caps(11, 0), reply = caps(22, 11), confirm = caps(11, 22);
    atcp_hs_action_t action;
    REQUIRE(atcp_handshake_reply(&host) == ATCP_HS_HELLO);
    REQUIRE(process(&device, ATCP_HS_CONFIRM, confirm) == ATCP_HS_IGNORE);
    REQUIRE(process(&device, ATCP_HS_HELLO, confirm) == ATCP_HS_IGNORE);
    REQUIRE(process(&device, ATCP_HS_HELLO, hello) == ATCP_HS_SEND);
    REQUIRE(process(&device, ATCP_HS_HELLO, hello) == ATCP_HS_SEND);
    REQUIRE(atcp_handshake_reply(&device) == ATCP_HS_CHALLENGE);
    REQUIRE(process(&host, ATCP_HS_READY, reply) == ATCP_HS_IGNORE);
    REQUIRE(process(&host, ATCP_HS_CHALLENGE, caps(22, 77)) == ATCP_HS_IGNORE);
    REQUIRE(atcp_handshake_process(&host, ATCP_HS_CHALLENGE, &reply, 0, NAN, &action) == ATCP_ERR_INVALID_PARAM);
    REQUIRE(atcp_handshake_process(&host, ATCP_HS_CHALLENGE, &reply, 0, 5.9f, &action) == ATCP_ERR_QUALITY_LOW);
    REQUIRE(host.state == ATCP_HS_WAIT_CHALLENGE);
    REQUIRE(process(&host, ATCP_HS_CHALLENGE, reply) == ATCP_HS_SEND);
    REQUIRE(process(&host, ATCP_HS_CHALLENGE, reply) == ATCP_HS_SEND);
    REQUIRE(atcp_handshake_reply(&host) == ATCP_HS_CONFIRM);
    atcp_hs_caps_t changed = confirm;
    changed.max_words = 1;
    REQUIRE(process(&device, ATCP_HS_CONFIRM, changed) == ATCP_HS_IGNORE);
    REQUIRE(atcp_handshake_process(&device, ATCP_HS_CONFIRM, &confirm, 0, 6, &action) == ATCP_OK);
    REQUIRE(action == ATCP_HS_OPEN && atcp_handshake_reply(&device) == ATCP_HS_READY);
    REQUIRE(process(&device, ATCP_HS_CONFIRM, confirm) == ATCP_HS_SEND);
    REQUIRE(process(&host, ATCP_HS_READY, reply) == ATCP_HS_OPEN);
    REQUIRE(process(&host, ATCP_HS_READY, reply) == ATCP_HS_IGNORE);
    REQUIRE(host.state == ATCP_HS_ESTABLISHED && device.state == ATCP_HS_ESTABLISHED);
    uint32_t old = atcp_hs_session_id(host.id, host.peer.id);
    REQUIRE(old && old == atcp_hs_session_id(device.peer.id, device.id));

    REQUIRE(process(&device, ATCP_HS_HELLO, hello) == ATCP_HS_IGNORE);
    REQUIRE(process(&device, ATCP_HS_HELLO, caps(33, 0)) == ATCP_HS_PROBE);
    REQUIRE(process(&device, ATCP_HS_CONFIRM, caps(33, 22)) == ATCP_HS_IGNORE);
    REQUIRE(process(&device, ATCP_HS_CONFIRM, caps(55, 99)) == ATCP_HS_IGNORE);
    REQUIRE(device.peer.id == 11 && device.id == 22 && device.candidate_id == 99);
    REQUIRE(process(&device, ATCP_HS_CONFIRM, caps(33, 99)) == ATCP_HS_REPLACE);
    REQUIRE(device.peer.id == 33 && device.id == 99 && !device.candidate_id);
    REQUIRE(atcp_hs_session_id(device.peer.id, device.id) != old);
    REQUIRE(process(&device, ATCP_HS_CONFIRM, confirm) == ATCP_HS_IGNORE);
}

int main(void)
{
    test_wire();
    test_session();
    puts("handshake wire format, version, capabilities, retries and restart passed");
    return 0;
}
