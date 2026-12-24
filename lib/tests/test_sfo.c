#include <stdio.h>
#include <stdlib.h>
#include <math.h>
#include <string.h>

#include "physical/sfo.h"

#ifndef M_PI
#define M_PI 3.14159265358979323846
#endif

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
    enum { NFFT = 512, CP = 32, FS = 48000, NP = 8, NSUBS = 16, SUB_LOW = 10 };

    /* Test 1: 已知线性相位漂移恢复 ppm */
    printf("--- Test 1: estimate from linear phase drift ---\n");
    {
        float phases[NP];
        int idx[NP];
        const float target_ppm = 50.0f;
        /* 反推每符号相位斜率：a = ppm*1e-6*2π(N_FFT+CP)/N_FFT */
        float a = target_ppm * 1e-6f * 2.0f * (float)M_PI * (NFFT + CP) / (float)NFFT;
        for (int i = 0; i < NP; i++) {
            idx[i] = i * 5;                 /* 导频符号索引 0,5,...,35 */
            phases[i] = a * (float)idx[i];  /* 无截距 */
        }
        float est = atcp_sfo_estimate(phases, idx, NP, NFFT, CP, FS);
        printf("  target=50 ppm est=%.4f\n", est);
        TEST_ASSERT(fabsf(est - target_ppm) < 1e-2f, "SFO estimate matches 50 ppm");
    }

    /* Test 2: 带截距的漂移同样恢复（拟合只取斜率） */
    printf("--- Test 2: estimate with phase intercept ---\n");
    {
        float phases[NP];
        int idx[NP];
        const float target_ppm = -30.0f;
        float a = target_ppm * 1e-6f * 2.0f * (float)M_PI * (NFFT + CP) / (float)NFFT;
        for (int i = 0; i < NP; i++) {
            idx[i] = i * 3 + 1;
            phases[i] = a * (float)idx[i] + 1.234f; /* 任意截距 */
        }
        float est = atcp_sfo_estimate(phases, idx, NP, NFFT, CP, FS);
        printf("  target=-30 ppm est=%.4f\n", est);
        TEST_ASSERT(fabsf(est - target_ppm) < 1e-2f, "intercept does not bias slope");
    }

    /* Test 3: 退化输入返回 0 */
    printf("--- Test 3: degenerate inputs ---\n");
    {
        float phases[2] = {0.1f, 0.2f};
        int idx[2] = {0, 1};
        TEST_ASSERT(atcp_sfo_estimate(NULL, idx, 2, NFFT, CP, FS) == 0.0f, "NULL phases");
        TEST_ASSERT(atcp_sfo_estimate(phases, NULL, 2, NFFT, CP, FS) == 0.0f, "NULL indices");
        TEST_ASSERT(atcp_sfo_estimate(phases, idx, 1, NFFT, CP, FS) == 0.0f, "n_pilots=1");
        TEST_ASSERT(atcp_sfo_estimate(phases, idx, 2, 0, CP, FS) == 0.0f, "n_fft=0");
        int same[2] = {7, 7}; /* denom=0 */
        TEST_ASSERT(atcp_sfo_estimate(phases, same, 2, NFFT, CP, FS) == 0.0f, "identical indices");
    }

    /* Test 4: 补偿回环：旋转 -θ 后再补偿 +θ 恢复原值 */
    printf("--- Test 4: compensate roundtrip ---\n");
    {
        const float ppm = 40.0f;
        const int symbol_idx = 12;
        static atcp_complex_t sym[NSUBS], orig[NSUBS];
        for (int k = 0; k < NSUBS; k++) {
            orig[k].re = 0.5f * (k + 1);
            orig[k].im = -0.25f * (k + 2);
            sym[k] = orig[k];
        }
        /* 模拟损伤：乘以 exp(-jθ)，θ 与实现的补偿相位公式一致 */
        float ratio = (float)(NFFT + CP) / (float)NFFT;
        float base = -2.0f * (float)M_PI * ppm * 1e-6f * (float)symbol_idx * ratio;
        for (int k = 0; k < NSUBS; k++) {
            float theta = base * (float)(SUB_LOW + k);
            float c = cosf(-theta), s = sinf(-theta);
            float re = sym[k].re, im = sym[k].im;
            sym[k].re = re * c - im * s;
            sym[k].im = re * s + im * c;
        }
        TEST_ASSERT(atcp_sfo_compensate(sym, NSUBS, ppm, symbol_idx, SUB_LOW, NFFT, CP)
                    == ATCP_OK, "compensate ok");
        int ok = 1;
        float max_err = 0.0f;
        for (int k = 0; k < NSUBS; k++) {
            float err = fabsf(sym[k].re - orig[k].re) + fabsf(sym[k].im - orig[k].im);
            if (err > max_err) max_err = err;
            if (err > 1e-3f) ok = 0;
        }
        printf("  max roundtrip err=%.2e\n", max_err);
        TEST_ASSERT(ok, "compensate inverts impairment");
    }

    /* Test 5: compensate 参数校验 */
    printf("--- Test 5: compensate invalid params ---\n");
    {
        atcp_complex_t one = {1.0f, 0.0f};
        TEST_ASSERT(atcp_sfo_compensate(NULL, 4, 10.0f, 1, SUB_LOW, NFFT, CP)
                    == ATCP_ERR_INVALID_PARAM, "NULL symbols");
        TEST_ASSERT(atcp_sfo_compensate(&one, 0, 10.0f, 1, SUB_LOW, NFFT, CP)
                    == ATCP_ERR_INVALID_PARAM, "n_subs=0");
        TEST_ASSERT(atcp_sfo_compensate(&one, 1, 10.0f, 1, SUB_LOW, 0, CP)
                    == ATCP_ERR_INVALID_PARAM, "n_fft=0");
    }

    TEST_SUMMARY();
}
