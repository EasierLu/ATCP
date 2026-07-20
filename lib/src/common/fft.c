#include "fft.h"
#include <math.h>
#include <stdlib.h>
#include <string.h>

#ifndef M_PI
#define M_PI 3.14159265358979323846
#endif

/* 检查 n 是否为2的幂 */
static int is_power_of_two(int n)
{
    return n > 0 && (n & (n - 1)) == 0;
}

/* 位反转置换（bit-reversal permutation） */
static void bit_reversal(atcp_complex_t *buf, int n)
{
    int i, j, k;
    j = 0;
    for (i = 1; i < n; i++) {
        k = n >> 1;
        while (j >= k) {
            j -= k;
            k >>= 1;
        }
        j += k;
        if (i < j) {
            atcp_complex_t tmp = buf[i];
            buf[i] = buf[j];
            buf[j] = tmp;
        }
    }
}

/* ================================================================
 * FFT Plan: 预计算旋转因子
 * ================================================================ */

atcp_status_t atcp_fft_init_plan(atcp_fft_plan_t *plan, int n)
{
    if (!plan || n < 2 || !is_power_of_two(n))
        return ATCP_ERR_INVALID_PARAM;

    plan->n = n;
    plan->twiddle = (atcp_complex_t *)malloc(sizeof(atcp_complex_t) * (size_t)(n / 2));
    if (!plan->twiddle)
        return ATCP_ERR_NO_MEMORY;

    /* 预计算 W_N^k = exp(-j*2*pi*k/N), k=0..N/2-1 */
    double angle_step = -2.0 * M_PI / (double)n;
    for (int k = 0; k < n / 2; k++) {
        plan->twiddle[k].re = (float)cos(angle_step * k);
        plan->twiddle[k].im = (float)sin(angle_step * k);
    }

    return ATCP_OK;
}

void atcp_fft_free_plan(atcp_fft_plan_t *plan)
{
    if (!plan) return;
    free(plan->twiddle);
    plan->twiddle = NULL;
    plan->n = 0;
}

/* 核心 FFT（正向，原地 Cooley-Tukey radix-2 DIT，使用预计算 twiddle） */
static void fft_core_plan(atcp_complex_t *buf, int n, const atcp_complex_t *twiddle)
{
    int len, i, j;

    bit_reversal(buf, n);

    for (len = 2; len <= n; len <<= 1) {
        int half = len >> 1;
        int step = n / len;  /* twiddle 表的步进 */
        for (i = 0; i < n; i += len) {
            for (j = 0; j < half; j++) {
                int tw_idx = j * step;
                float w_re = twiddle[tw_idx].re;
                float w_im = twiddle[tw_idx].im;
                atcp_complex_t *even = &buf[i + j];
                atcp_complex_t *odd  = &buf[i + j + half];
                float tre = odd->re * w_re - odd->im * w_im;
                float tim = odd->re * w_im + odd->im * w_re;
                odd->re = even->re - tre;
                odd->im = even->im - tim;
                even->re += tre;
                even->im += tim;
            }
        }
    }
}

atcp_status_t atcp_fft_exec(const atcp_fft_plan_t *plan, atcp_complex_t *buf)
{
    if (!plan || !buf || !plan->twiddle)
        return ATCP_ERR_INVALID_PARAM;

    fft_core_plan(buf, plan->n, plan->twiddle);
    return ATCP_OK;
}

atcp_status_t atcp_ifft_exec(const atcp_fft_plan_t *plan, atcp_complex_t *buf)
{
    int i, n;
    float inv_n;

    if (!plan || !buf || !plan->twiddle)
        return ATCP_ERR_INVALID_PARAM;

    n = plan->n;

    /* 共轭输入 */
    for (i = 0; i < n; i++)
        buf[i].im = -buf[i].im;

    /* 正向 FFT */
    fft_core_plan(buf, n, plan->twiddle);

    /* 共轭输出并除以 N */
    inv_n = 1.0f / (float)n;
    for (i = 0; i < n; i++) {
        buf[i].re *= inv_n;
        buf[i].im = -buf[i].im * inv_n;
    }

    return ATCP_OK;
}

/* ================================================================
 * 兼容旧接口：使用全局缓存 plan
 * 注意：全局缓存 g_fft_plan 非线程安全。ATCP 为单线程设计，
 *       所有 API 应在同一线程调用。若需多线程/多实例并发，
 *       请改用实例持有的 atcp_fft_plan_t 与 atcp_fft_exec/atcp_ifft_exec。
 * ================================================================ */

/* 全局缓存（最多缓存一个 plan，按需重建；仅限单线程使用） */
static atcp_fft_plan_t g_fft_plan = {0, NULL};

static atcp_status_t ensure_global_plan(int n)
{
    if (g_fft_plan.n == n && g_fft_plan.twiddle)
        return ATCP_OK;

    /* 释放旧的 */
    atcp_fft_free_plan(&g_fft_plan);

    return atcp_fft_init_plan(&g_fft_plan, n);
}

atcp_status_t atcp_fft(atcp_complex_t *buf, int n)
{
    if (!buf || n < 2 || !is_power_of_two(n))
        return ATCP_ERR_INVALID_PARAM;

    atcp_status_t st = ensure_global_plan(n);
    if (st != ATCP_OK) return st;

    fft_core_plan(buf, n, g_fft_plan.twiddle);
    return ATCP_OK;
}

atcp_status_t atcp_ifft(atcp_complex_t *buf, int n)
{
    int i;
    float inv_n;

    if (!buf || n < 2 || !is_power_of_two(n))
        return ATCP_ERR_INVALID_PARAM;

    atcp_status_t st = ensure_global_plan(n);
    if (st != ATCP_OK) return st;

    /* 共轭输入 */
    for (i = 0; i < n; i++)
        buf[i].im = -buf[i].im;

    /* 正向 FFT */
    fft_core_plan(buf, n, g_fft_plan.twiddle);

    /* 共轭输出并除以 N */
    inv_n = 1.0f / (float)n;
    for (i = 0; i < n; i++) {
        buf[i].re *= inv_n;
        buf[i].im = -buf[i].im * inv_n;
    }

    return ATCP_OK;
}
