#include <stdio.h>
#include <stdlib.h>
#include <math.h>
#include <string.h>

#include "physical/cfo.h"
#include "common/math_utils.h"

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

/* 构造带 CP 的实数通带 OFDM 样符号并注入小数频偏 eps（子载波间距单位）。
 * Moose 的前提是 CFO 作为信道效应作用在接收全程：CP 与数据段间相差 e^{j2πε}。
 * 因此不能在 CP 拷贝之后才加相移，而是：多音基带 x(i) 天然以 N 为周期
 * （CP 自动成立），对接收索引 i 施加连续相位 e^{j2πεi/N}，再上变频到 fs/4
 * （实现的 1 采样延迟正交近似仅在载波位于 fs/4 时成立）后取实部。 */
static void make_cfo_symbol(float *buf, int cp_len, int n_fft, float eps)
{
    int total = cp_len + n_fft;
    for (int i = 0; i < total; i++) {
        float re = 0.0f, im = 0.0f;
        for (int m = 1; m <= 6; m++) {
            float ph = 2.0f * (float)M_PI * (float)m * (float)i / (float)n_fft + 0.7f * m;
            re += cosf(ph);
            im += sinf(ph);
        }
        /* (re+j·im) * e^{j(2πεi/N + πi/2)}：连续 CFO 相位 + fs/4 上变频 */
        float pc = 2.0f * (float)M_PI * eps * (float)i / (float)n_fft
                 + (float)M_PI * 0.5f * (float)i;
        buf[i] = re * cosf(pc) - im * sinf(pc);
    }
}

int main(void)
{
    int passes = 0, failures = 0;
    enum { NFFT = 256, CP = 64, TOTAL = NFFT + CP, NSUBS = 32 };
    static float buf[TOTAL];

    /* Test 1: 零频偏估计接近 0 */
    printf("--- Test 1: frac CFO zero offset ---\n");
    {
        make_cfo_symbol(buf, CP, NFFT, 0.0f);
        float est = atcp_cfo_estimate_frac(buf, CP, NFFT);
        printf("  est=%.4f\n", est);
        TEST_ASSERT(fabsf(est) < 0.05f, "zero CFO estimate near 0");
    }

    /* Test 2: 频偏幅值恢复与反对称性。
     * 实现的符号约定（由 p_im 推导）：注入 +ε 时返回 ≈ -ε，
     * 即返回值可直接作为补偿方向使用。 */
    printf("--- Test 2: frac CFO magnitude & antisymmetry ---\n");
    {
        make_cfo_symbol(buf, CP, NFFT, 0.10f);
        float est_p = atcp_cfo_estimate_frac(buf, CP, NFFT);
        make_cfo_symbol(buf, CP, NFFT, -0.10f);
        float est_n = atcp_cfo_estimate_frac(buf, CP, NFFT);
        printf("  injected=+0.10 est=%.4f, injected=-0.10 est=%.4f\n", est_p, est_n);
        TEST_ASSERT(fabsf(est_p + 0.10f) < 0.03f, "+0.10 -> est≈-0.10 (compensation sign)");
        TEST_ASSERT(fabsf(est_n - 0.10f) < 0.03f, "-0.10 -> est≈+0.10");
        TEST_ASSERT(est_p >= -0.5f && est_p <= 0.5f, "estimate in [-0.5,0.5]");
    }

    /* Test 3: |估计值| 随注入频偏单调增大 */
    printf("--- Test 3: frac CFO monotonicity ---\n");
    {
        make_cfo_symbol(buf, CP, NFFT, 0.05f);
        float e1 = fabsf(atcp_cfo_estimate_frac(buf, CP, NFFT));
        make_cfo_symbol(buf, CP, NFFT, 0.20f);
        float e2 = fabsf(atcp_cfo_estimate_frac(buf, CP, NFFT));
        printf("  |est(0.05)|=%.4f |est(0.20)|=%.4f\n", e1, e2);
        TEST_ASSERT(e2 > e1, "magnitude grows with injected CFO");
    }

    /* Test 4: 非法输入返回 0 */
    printf("--- Test 4: frac CFO invalid input ---\n");
    {
        TEST_ASSERT(atcp_cfo_estimate_frac(NULL, CP, NFFT) == 0.0f, "NULL samples");
        make_cfo_symbol(buf, CP, NFFT, 0.0f);
        TEST_ASSERT(atcp_cfo_estimate_frac(buf, 0, NFFT) == 0.0f, "cp_len=0");
        TEST_ASSERT(atcp_cfo_estimate_frac(buf, CP, 0) == 0.0f, "n_fft=0");
        float one_cp[] = { 1.0f, 0.0f, 1.0f, 100.0f };
        TEST_ASSERT(atcp_cfo_estimate_frac(one_cp, 1, 2) == 0.0f,
                    "fractional estimate must ignore the next symbol");
    }

    /* Test 5: 整数 CFO：rx1[j]=tx[j-d_true] 时相关峰在 d=d_true
     * （C(d)=|Σ conj(tx[k])·rx1[k+d]|²，令 k+d-d_true=k 得峰位）。
     * 训练符号用确定性伪随机相位，避免线性相位栅产生相干旁瓣。 */
    printf("--- Test 5: int CFO estimation ---\n");
    {
        static atcp_complex_t tx[NSUBS], rx2[NSUBS], rx1[NSUBS];
        for (int k = 0; k < NSUBS; k++) {
            float ph = sinf(12.9898f * (k + 1)) * 43758.5453f;
            ph = fmodf(ph, 2.0f * (float)M_PI);
            tx[k] = atcp_complex_from_polar(1.0f, ph);
            rx2[k] = tx[k];
        }
        for (int d_true = -3; d_true <= 3; d_true++) {
            for (int j = 0; j < NSUBS; j++) {
                int src = j - d_true;
                if (src >= 0 && src < NSUBS) rx1[j] = tx[src];
                else { rx1[j].re = 0.0f; rx1[j].im = 0.0f; }
            }
            int est = atcp_cfo_estimate_int(rx1, rx2, tx, NSUBS, 2);
            printf("  d_true=%+d est=%+d\n", d_true, est);
            TEST_ASSERT(est == d_true, "int CFO recovered (peak at d=d_true)");
        }
        TEST_ASSERT(atcp_cfo_estimate_int(NULL, rx2, tx, NSUBS, 2) == 0, "NULL rx1");
        TEST_ASSERT(atcp_cfo_estimate_int(rx1, rx2, tx, 0, 2) == 0, "n_subs=0");
    }

    /* Test 6: 时域补偿把纯余弦搬回 DC */
    printf("--- Test 6: compensate shifts tone to DC ---\n");
    {
        enum { FS = 48000, M = 4800, F0 = 2000 }; /* 整周期 200 个 */
        static float s[M];
        for (int k = 0; k < M; k++) s[k] = cosf(2.0f * (float)M_PI * F0 * k / FS);
        TEST_ASSERT(atcp_cfo_compensate(s, M, -(float)F0, FS) == ATCP_OK, "compensate ok");
        double mean = 0.0;
        for (int k = 0; k < M; k++) mean += s[k];
        mean /= M;
        printf("  mean after compensate=%.4f (expect ~0.5)\n", mean);
        TEST_ASSERT(fabs(mean - 0.5) < 0.02, "cos(f0)*cos(-f0) -> DC 0.5");
    }

    /* Test 7: compensate 参数校验 */
    printf("--- Test 7: compensate invalid params ---\n");
    {
        float one = 1.0f;
        TEST_ASSERT(atcp_cfo_compensate(NULL, 8, 100.0f, 48000) == ATCP_ERR_INVALID_PARAM, "NULL");
        TEST_ASSERT(atcp_cfo_compensate(&one, 0, 100.0f, 48000) == ATCP_ERR_INVALID_PARAM, "n=0");
        TEST_ASSERT(atcp_cfo_compensate(&one, 8, 100.0f, 0) == ATCP_ERR_INVALID_PARAM, "fs=0");
    }

    /* Test 8: to_hz 换算 */
    printf("--- Test 8: to_hz ---\n");
    {
        float hz = atcp_cfo_to_hz(0.25f, 256, 48000);
        printf("  0.25*48000/256=%.2f\n", hz);
        TEST_ASSERT(fabsf(hz - 46.875f) < 0.01f, "0.25 norm -> 46.875 Hz");
        TEST_ASSERT(atcp_cfo_to_hz(0.25f, 0, 48000) == 0.0f, "n_fft=0 -> 0");
    }

    TEST_SUMMARY();
}
