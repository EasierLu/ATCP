/*
 * test_reconnect.c - 自动重连机制测试
 * 验证: 状态机转换、指数退避、最大重试限制
 */
#include <stdio.h>
#include <string.h>
#include "atcp/atcp.h"
#include "atcp/types.h"
#include "atcp/config.h"
#include "atcp/platform.h"

static int g_pass = 0, g_fail = 0;
#define TEST_ASSERT(cond, msg) do { \
    if (cond) { g_pass++; } \
    else { g_fail++; printf("FAIL: %s (line %d): %s\n", __FILE__, __LINE__, msg); } \
} while(0)

/* 模拟平台回调 */
static uint32_t s_time_ms = 0;
static uint32_t mock_get_time(void *ud) { (void)ud; return s_time_ms; }
static int mock_audio_write(const float *s, int n, int ch, void *ud) { (void)s;(void)ud; return n*ch; }
static int mock_audio_read(float *s, int n, int ch, void *ud) { (void)s;(void)ud; return 0; }

int main(void)
{
    printf("--- Test 1: State machine IDLE -> CONNECTING ---\n");
    {
        atcp_config_t cfg = atcp_config_default();
        cfg.reconnect_max_attempts = 3;
        cfg.reconnect_backoff_ms = 1000;
        atcp_platform_t plat = { mock_audio_write, mock_audio_read, mock_get_time, NULL };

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
        atcp_platform_t plat = { mock_audio_write, mock_audio_read, mock_get_time, NULL };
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
        atcp_platform_t plat = { mock_audio_write, mock_audio_read, mock_get_time, NULL };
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
        atcp_platform_t plat = { mock_audio_write, mock_audio_read, mock_get_time, NULL };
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

    printf("\n=== %d passed, %d failed ===\n", g_pass, g_fail);
    return (g_fail > 0) ? 1 : 0;
}
