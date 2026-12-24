/*
 * test_reconnect.c - 自动重连机制测试
 * 验证: 状态机转换、指数退避、最大重试限制
 */
#include <stdio.h>
#include <limits.h>
#include <string.h>
#include "atcp/atcp.h"
#include "atcp/types.h"
#include "atcp/config.h"
#include "test_platform.h"

static int g_pass = 0, g_fail = 0;
#define TEST_ASSERT(cond, msg) do { \
    if (cond) { g_pass++; } \
    else { g_fail++; printf("FAIL: %s (line %d): %s\n", __FILE__, __LINE__, msg); } \
} while(0)

/* 模拟平台回调 */
static uint32_t s_time_ms = 0;
static uint32_t mock_get_time(void *ud) { (void)ud; return s_time_ms; }
static int mock_audio_write(const float *s, int n, int ch, void *ud) { (void)s;(void)ch;(void)ud; return n; }
static int mock_audio_read(float *s, int n, int ch, void *ud) { (void)s;(void)n;(void)ch;(void)ud; return 0; }

static atcp_platform_t mock_platform(void)
{
    atcp_platform_t p = { mock_audio_write, mock_audio_read, mock_get_time, NULL,
                          test_allocate, test_deallocate, NULL };
    return p;
}

int main(void)
{
    printf("--- Test 1: State machine IDLE -> CONNECTING ---\n");
    {
        atcp_config_t cfg = atcp_config_default();
        cfg.reconnect_max_attempts = 3;
        cfg.reconnect_backoff_ms = 1000;
        atcp_platform_t plat = mock_platform();

        atcp_instance_t *inst = atcp_create(&cfg, &plat);
        TEST_ASSERT(inst != NULL, "create should succeed");
        TEST_ASSERT(atcp_get_state(inst) == ATCP_STATE_IDLE, "initial state should be IDLE");

        atcp_status_t rc = atcp_connect(inst);
        TEST_ASSERT(rc == ATCP_OK, "connect should succeed");
        TEST_ASSERT(atcp_get_state(inst) == ATCP_STATE_CONNECTING, "state should be CONNECTING");

        atcp_destroy(inst);
    }

    printf("--- Test 2: Reset returns to IDLE ---\n");
    {
        atcp_config_t cfg = atcp_config_default();
        atcp_platform_t plat = mock_platform();
        atcp_instance_t *inst = atcp_create(&cfg, &plat);

        atcp_connect(inst);
        TEST_ASSERT(atcp_get_state(inst) == ATCP_STATE_CONNECTING, "should be CONNECTING");

        atcp_reset(inst);
        TEST_ASSERT(atcp_get_state(inst) == ATCP_STATE_IDLE, "after reset should be IDLE");

        /* 可以重新连接 */
        atcp_status_t rc = atcp_connect(inst);
        TEST_ASSERT(rc == ATCP_OK, "reconnect after reset should succeed");

        atcp_destroy(inst);
    }

    printf("--- Test 3: Disconnect and reconnect ---\n");
    {
        atcp_config_t cfg = atcp_config_default();
        atcp_platform_t plat = mock_platform();
        atcp_instance_t *inst = atcp_create(&cfg, &plat);

        atcp_connect(inst);
        atcp_disconnect(inst);
        TEST_ASSERT(atcp_get_state(inst) == ATCP_STATE_DISCONNECTED, "should be DISCONNECTED");

        /* 从DISCONNECTED可以重新连接 */
        atcp_status_t rc = atcp_connect(inst);
        TEST_ASSERT(rc == ATCP_OK, "connect from DISCONNECTED should succeed");
        TEST_ASSERT(atcp_get_state(inst) == ATCP_STATE_CONNECTING, "should be CONNECTING again");

        atcp_destroy(inst);
    }

    printf("--- Test 4: Link quality API ---\n");
    {
        atcp_config_t cfg = atcp_config_default();
        atcp_platform_t plat = mock_platform();
        atcp_instance_t *inst = atcp_create(&cfg, &plat);

        int quality = atcp_get_link_quality(inst);
        TEST_ASSERT(quality >= 0 && quality <= 100, "quality should be 0-100");

        atcp_destroy(inst);
    }

    printf("--- Test 5: Config defaults for reconnect ---\n");
    {
        atcp_config_t cfg = atcp_config_default();
        TEST_ASSERT(cfg.reconnect_max_attempts == 5, "default max attempts should be 5");
        TEST_ASSERT(cfg.reconnect_backoff_ms == 2000, "default backoff should be 2000ms");
        TEST_ASSERT(cfg.adaptive_modulation == 1, "adaptive modulation should be enabled");
        TEST_ASSERT(cfg.snr_margin_db > 0.0f, "SNR margin should be positive");
    }

    printf("--- Test 6: zero-based clock, retry budget and backoff cap ---\n");
    {
        atcp_platform_t plat = mock_platform();
        atcp_config_t cfg = atcp_config_default();
        cfg.reconnect_max_attempts = 2;
        cfg.reconnect_backoff_ms = 6000;
        atcp_instance_t *inst = atcp_create(&cfg, &plat);
        s_time_ms = 0;
        atcp_connect(inst);
        s_time_ms = 5001;
        atcp_tick(inst);
        TEST_ASSERT(atcp_get_state(inst) == ATCP_STATE_RECONNECTING, "zero timestamp still times out");
        s_time_ms += 5999;
        atcp_tick(inst);
        TEST_ASSERT(atcp_get_stats(inst).reconnect_count == 0, "wait for backoff");
        s_time_ms++;
        atcp_tick(inst);
        TEST_ASSERT(atcp_get_stats(inst).reconnect_count == 1, "first retry");
        s_time_ms += 5001;
        atcp_tick(inst);
        s_time_ms += 8000;
        atcp_tick(inst);
        TEST_ASSERT(atcp_get_stats(inst).reconnect_count == 2, "retry after capped backoff");
        s_time_ms += 5001;
        TEST_ASSERT(atcp_tick(inst) == ATCP_ERR_TIMEOUT &&
                    atcp_get_state(inst) == ATCP_STATE_DISCONNECTED, "stop when budget exhausted");
        atcp_destroy(inst);
    }

    printf("--- Test 7: invalid platform/configuration ---\n");
    {
        atcp_platform_t plat = mock_platform();
        atcp_config_t cfg;
#define REJECT(field, value) do { \
    cfg = atcp_config_default(); cfg.field = value; \
    TEST_ASSERT(atcp_config_validate(&cfg) == ATCP_ERR_INVALID_PARAM, "validate " #field); \
    TEST_ASSERT(atcp_memory_required(&cfg) == 0, "memory size for " #field); \
    atcp_instance_t *invalid = atcp_create(&cfg, &plat); \
    TEST_ASSERT(invalid == NULL, "reject " #field "=" #value); \
    atcp_destroy(invalid); \
} while (0)
        REJECT(n_fft, 513);
        REJECT(cp_len, -1);
        REJECT(cp_len, 513);
        REJECT(sub_low, INT_MIN);
        REJECT(sub_high, INT_MAX);
        REJECT(sub_high, 256);
        REJECT(sub_high, 17); /* QPSK 需要 64 个符号，信令场最多 63 个 */
        REJECT(n_train, 0);
        REJECT(n_train, INT_MAX);
        REJECT(rs_nsym, 0);
        REJECT(rs_nsym, 231);
        REJECT(qam_order, 32);
        REJECT(sample_rate, 0);
        REJECT(ack_timeout_ms, -1);
        REJECT(reconnect_backoff_ms, -1);
        REJECT(n_train, 65536);
        REJECT(sample_rate, -1);
        REJECT(max_codewords, 0);
        REJECT(max_qam_order, 128);
#undef REJECT
        plat.get_time_ms = NULL;
        TEST_ASSERT(!atcp_create(NULL, &plat), "missing clock rejected");
    }
    printf("\n=== %d passed, %d failed ===\n", g_pass, g_fail);
    return (g_fail > 0) ? 1 : 0;
}
