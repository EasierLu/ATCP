#include <stdio.h>
#include <stdlib.h>
#include <math.h>
#include <string.h>

#include "physical/agc.h"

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

static void fill_const(float *buf, int n, float v)
{
    for (int i = 0; i < n; i++) buf[i] = v;
}

int main(void)
{
    int passes = 0, failures = 0;
    enum { N = 8192 };
    static float buf[N];

    /* Test 1: init 设置默认参数 */
    printf("--- Test 1: init defaults ---\n");
    {
        atcp_agc_t agc;
        atcp_agc_init(&agc, 0.5f);
        TEST_ASSERT(agc.target_amplitude == 0.5f, "target_amplitude set");
        TEST_ASSERT(agc.attack_coeff == 0.01f, "attack coeff default");
        TEST_ASSERT(agc.release_coeff == 0.001f, "release coeff default");
        TEST_ASSERT(agc.current_gain == 1.0f, "initial gain 1.0");
        TEST_ASSERT(agc.peak_level == 0.0f, "initial peak 0.0");
        TEST_ASSERT(atcp_agc_get_gain(&agc) == 1.0f, "get_gain after init");
    }

    /* Test 2: 低幅度输入收敛到目标幅度（增益升） */
    printf("--- Test 2: convergence from low amplitude ---\n");
    {
        atcp_agc_t agc;
        atcp_agc_init(&agc, 0.5f);
        fill_const(buf, N, 0.1f);
        TEST_ASSERT(atcp_agc_process(&agc, buf, N) == ATCP_OK, "process ok");
        float out = buf[N - 1];
        printf("  last output = %.4f (target 0.5)\n", out);
        TEST_ASSERT(fabsf(out - 0.5f) < 0.05f, "output converges to target");
        TEST_ASSERT(atcp_agc_get_gain(&agc) > 3.0f, "gain raised above 3");
    }

    /* Test 3: 高幅度输入收敛到目标幅度（增益降） */
    printf("--- Test 3: convergence from high amplitude ---\n");
    {
        atcp_agc_t agc;
        atcp_agc_init(&agc, 0.5f);
        fill_const(buf, N, 2.0f);
        TEST_ASSERT(atcp_agc_process(&agc, buf, N) == ATCP_OK, "process ok");
        float out = buf[N - 1];
        printf("  last output = %.4f (target 0.5)\n", out);
        TEST_ASSERT(fabsf(out - 0.5f) < 0.05f, "output converges to target");
        TEST_ASSERT(atcp_agc_get_gain(&agc) < 0.5f, "gain lowered below 0.5");
    }

    /* Test 4: 幅度突增后增益快速下降（attack） */
    printf("--- Test 4: fast attack on amplitude jump ---\n");
    {
        atcp_agc_t agc;
        atcp_agc_init(&agc, 0.5f);
        fill_const(buf, 2048, 0.1f);
        atcp_agc_process(&agc, buf, 2048);
        float gain_before = atcp_agc_get_gain(&agc);
        TEST_ASSERT(gain_before > 3.0f, "gain high before jump");
        fill_const(buf, 512, 2.0f);
        atcp_agc_process(&agc, buf, 512);
        float gain_after = atcp_agc_get_gain(&agc);
        printf("  gain before=%.3f after jump 512 samples=%.3f\n", gain_before, gain_after);
        TEST_ASSERT(gain_after < gain_before * 0.2f, "gain drops fast on jump");
    }

    /* Test 5: 幅度回落后增益缓慢恢复（release 慢于 attack） */
    printf("--- Test 5: slow release after drop ---\n");
    {
        atcp_agc_t agc;
        atcp_agc_init(&agc, 0.5f);
        fill_const(buf, 2048, 2.0f);
        atcp_agc_process(&agc, buf, 2048);
        float gain_low = atcp_agc_get_gain(&agc);
        TEST_ASSERT(gain_low < 0.5f, "gain low after loud input");
        fill_const(buf, 512, 0.1f);
        atcp_agc_process(&agc, buf, 512);
        float gain_recover = atcp_agc_get_gain(&agc);
        printf("  gain low=%.3f, after 512 quiet samples=%.3f\n", gain_low, gain_recover);
        /* release 系数 0.001：512 采样后峰值仅回落约 40%，增益恢复有限 */
        TEST_ASSERT(gain_recover < 2.0f, "recovery is slow (release)");
        TEST_ASSERT(gain_recover > gain_low, "but recovery is in progress");
    }

    /* Test 6: reset 恢复初始状态且保留目标幅度 */
    printf("--- Test 6: reset ---\n");
    {
        atcp_agc_t agc;
        atcp_agc_init(&agc, 0.3f);
        fill_const(buf, 2048, 0.05f);
        atcp_agc_process(&agc, buf, 2048);
        TEST_ASSERT(atcp_agc_get_gain(&agc) != 1.0f, "gain changed before reset");
        atcp_agc_reset(&agc);
        TEST_ASSERT(agc.current_gain == 1.0f, "gain back to 1.0");
        TEST_ASSERT(agc.peak_level == 0.0f, "peak back to 0.0");
        TEST_ASSERT(agc.target_amplitude == 0.3f, "target preserved");
    }

    /* Test 7: 参数校验 */
    printf("--- Test 7: invalid params ---\n");
    {
        atcp_agc_t agc;
        atcp_agc_init(&agc, 0.5f);
        float one = 0.1f;
        TEST_ASSERT(atcp_agc_process(NULL, &one, 1) == ATCP_ERR_INVALID_PARAM, "NULL agc");
        TEST_ASSERT(atcp_agc_process(&agc, NULL, 1) == ATCP_ERR_INVALID_PARAM, "NULL samples");
        TEST_ASSERT(atcp_agc_process(&agc, &one, 0) == ATCP_ERR_INVALID_PARAM, "n=0");
        TEST_ASSERT(atcp_agc_process(&agc, &one, -3) == ATCP_ERR_INVALID_PARAM, "n<0");
        TEST_ASSERT(atcp_agc_get_gain(NULL) == 1.0f, "get_gain NULL safe");
        atcp_agc_reset(NULL); /* 不应崩溃 */
        TEST_ASSERT(1, "reset NULL no crash");
    }

    TEST_SUMMARY();
}
