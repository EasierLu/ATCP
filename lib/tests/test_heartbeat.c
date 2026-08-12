#include <stdio.h>
#include <stdlib.h>
#include <math.h>
#include <string.h>

#include "link/heartbeat.h"

#define TEST_ASSERT(cond, msg) do { \
    if (!(cond)) { \
        printf("FAIL: %s (line %d): %s\n", __FILE__, __LINE__, msg); \
        failures++; \
    } else { \
        passes++; \
    } \
} while(0)

#define TEST_SUMMARY() do { \
    printf("\n=== %d passed, %d failed ===\n", passes, failures); \
    return failures > 0 ? 1 : 0; \
} while(0)

int main(void)
{
    int passes = 0, failures = 0;
    atcp_heartbeatcp_t hb;

    /* Test 1: init 默认状态 */
    printf("--- Test 1: init defaults ---\n");
    {
        atcp_heartbeatcp_init(&hb, 500, 3000);
        TEST_ASSERT(hb.interval_ms == 500, "interval stored");
        TEST_ASSERT(hb.timeout_ms == 3000, "timeout stored");
        TEST_ASSERT(hb.active_interval_ms == 500, "active interval = base");
        TEST_ASSERT(hb.idle_interval_ms == 1000, "idle interval = 2x base");
        TEST_ASSERT(hb.is_active == 1, "active by default");
        TEST_ASSERT(hb.miss_count == 0 && hb.probe_sent == 0, "counters zero");
        TEST_ASSERT(atcp_heartbeatcp_get_miss_count(&hb) == 0, "miss count 0");
    }

    /* Test 2: need_send 间隔触发与 tx_update 复位 */
    printf("--- Test 2: need_send cadence ---\n");
    {
        atcp_heartbeatcp_init(&hb, 500, 3000);
        TEST_ASSERT(atcp_heartbeatcp_need_send(&hb, 0) == ATCP_FALSE, "t=0 not yet");
        TEST_ASSERT(atcp_heartbeatcp_need_send(&hb, 499) == ATCP_FALSE, "t=499 not yet");
        TEST_ASSERT(atcp_heartbeatcp_need_send(&hb, 500) == ATCP_TRUE, "t=500 due");
        atcp_heartbeatcp_tx_update(&hb, 500);
        TEST_ASSERT(atcp_heartbeatcp_need_send(&hb, 999) == ATCP_FALSE, "after tx not yet");
        TEST_ASSERT(atcp_heartbeatcp_need_send(&hb, 1000) == ATCP_TRUE, "next period due");
    }

    /* Test 3: idle 模式间隔加倍 */
    printf("--- Test 3: idle interval ---\n");
    {
        atcp_heartbeatcp_init(&hb, 500, 3000);
        atcp_heartbeatcp_set_active(&hb, 0);
        TEST_ASSERT(atcp_heartbeatcp_need_send(&hb, 500) == ATCP_FALSE, "idle: 500 not due");
        TEST_ASSERT(atcp_heartbeatcp_need_send(&hb, 999) == ATCP_FALSE, "idle: 999 not due");
        TEST_ASSERT(atcp_heartbeatcp_need_send(&hb, 1000) == ATCP_TRUE, "idle: 1000 due");
        atcp_heartbeatcp_set_active(&hb, 1);
        TEST_ASSERT(atcp_heartbeatcp_need_send(&hb, 500) == ATCP_TRUE, "active again: 500 due");
    }

    /* Test 4: is_timeout 与 rx_update 复位 */
    printf("--- Test 4: timeout ---\n");
    {
        atcp_heartbeatcp_init(&hb, 500, 3000);
        TEST_ASSERT(atcp_heartbeatcp_is_timeout(&hb, 2999) == ATCP_FALSE, "2999 no timeout");
        TEST_ASSERT(atcp_heartbeatcp_is_timeout(&hb, 3000) == ATCP_TRUE, "3000 timeout");
        atcp_heartbeatcp_rx_update(&hb, 2500);
        TEST_ASSERT(atcp_heartbeatcp_is_timeout(&hb, 5499) == ATCP_FALSE, "rx refresh resets");
        TEST_ASSERT(atcp_heartbeatcp_is_timeout(&hb, 5500) == ATCP_TRUE, "timeout again");
    }

    /* Test 5: need_probe 在 70% 触发，probe_sent 后抑制，rx 后重新武装 */
    printf("--- Test 5: probe logic ---\n");
    {
        atcp_heartbeatcp_init(&hb, 500, 1000); /* 阈值 700 */
        TEST_ASSERT(atcp_heartbeatcp_need_probe(&hb, 699) == ATCP_FALSE, "699 no probe");
        TEST_ASSERT(atcp_heartbeatcp_need_probe(&hb, 700) == ATCP_TRUE, "700 probe due");
        hb.probe_sent = 1; /* 调用方（如 atcp.c）发送探测后置位 */
        TEST_ASSERT(atcp_heartbeatcp_need_probe(&hb, 900) == ATCP_FALSE, "suppressed after sent");
        atcp_heartbeatcp_rx_update(&hb, 950);
        TEST_ASSERT(hb.probe_sent == 0, "rx_update clears probe_sent");
        TEST_ASSERT(atcp_heartbeatcp_need_probe(&hb, 950 + 699) == ATCP_FALSE, "rearmed: 699 no");
        TEST_ASSERT(atcp_heartbeatcp_need_probe(&hb, 950 + 700) == ATCP_TRUE, "rearmed: 700 yes");
    }

    /* Test 6: rx_update 重置 miss_count */
    printf("--- Test 6: miss count semantics ---\n");
    {
        atcp_heartbeatcp_init(&hb, 500, 3000);
        hb.miss_count = 5; /* 模拟调用方记账 */
        TEST_ASSERT(atcp_heartbeatcp_get_miss_count(&hb) == 5, "getter reflects value");
        atcp_heartbeatcp_rx_update(&hb, 100);
        TEST_ASSERT(atcp_heartbeatcp_get_miss_count(&hb) == 0, "rx resets miss count");
    }

    /* Test 7: reset 清时间与计数，保留参数 */
    printf("--- Test 7: reset ---\n");
    {
        atcp_heartbeatcp_init(&hb, 500, 3000);
        atcp_heartbeatcp_tx_update(&hb, 1234);
        atcp_heartbeatcp_rx_update(&hb, 5678);
        hb.probe_sent = 1;
        atcp_heartbeatcp_reset(&hb);
        TEST_ASSERT(hb.last_rx_time_ms == 0 && hb.last_tx_time_ms == 0, "times zeroed");
        TEST_ASSERT(hb.miss_count == 0 && hb.probe_sent == 0, "flags zeroed");
        TEST_ASSERT(hb.interval_ms == 500 && hb.timeout_ms == 3000, "params preserved");
    }

    /* Test 8: uint32 时间回绕 */
    printf("--- Test 8: uint32 wraparound ---\n");
    {
        atcp_heartbeatcp_init(&hb, 500, 3000);
        uint32_t t0 = 0xFFFFFFF0u;
        atcp_heartbeatcp_rx_update(&hb, t0);
        atcp_heartbeatcp_tx_update(&hb, t0);
        /* 回绕后 now=0x20，elapsed = 0x20 - 0xFFFFFFF0 = 0x30 = 48 */
        TEST_ASSERT(atcp_heartbeatcp_is_timeout(&hb, 0x20u) == ATCP_FALSE, "wrap: 48ms no timeout");
        TEST_ASSERT(atcp_heartbeatcp_need_send(&hb, 0x20u) == ATCP_FALSE, "wrap: 48ms no send");
        /* elapsed = 2968 < 3000 */
        TEST_ASSERT(atcp_heartbeatcp_is_timeout(&hb, t0 + 2968u) == ATCP_FALSE, "wrap: 2968 no timeout");
        TEST_ASSERT(atcp_heartbeatcp_is_timeout(&hb, t0 + 3000u) == ATCP_TRUE, "wrap: 3000 timeout");
        TEST_ASSERT(atcp_heartbeatcp_need_send(&hb, t0 + 500u) == ATCP_TRUE, "wrap: 500 send due");
    }

    /* Test 9: NULL 安全 */
    printf("--- Test 9: NULL safety ---\n");
    {
        atcp_heartbeatcp_init(NULL, 500, 3000);
        atcp_heartbeatcp_rx_update(NULL, 10);
        atcp_heartbeatcp_tx_update(NULL, 10);
        atcp_heartbeatcp_reset(NULL);
        atcp_heartbeatcp_set_active(NULL, 0);
        TEST_ASSERT(atcp_heartbeatcp_need_send(NULL, 10) == ATCP_FALSE, "need_send NULL");
        TEST_ASSERT(atcp_heartbeatcp_is_timeout(NULL, 10) == ATCP_FALSE, "is_timeout NULL");
        TEST_ASSERT(atcp_heartbeatcp_need_probe(NULL, 10) == ATCP_FALSE, "need_probe NULL");
        TEST_ASSERT(atcp_heartbeatcp_get_miss_count(NULL) == 0, "get_miss_count NULL");
        TEST_ASSERT(1, "void functions survive NULL");
    }

    TEST_SUMMARY();
}
