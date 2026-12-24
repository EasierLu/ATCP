#include "fft.h"
#include <math.h>

#ifndef M_PI
#define M_PI 3.14159265358979323846
#endif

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

/* W_n^k 等于 W_max^(k*max/n)。仅在首次使用时初始化，切换点数无需分配。
 * 用双精度递推旋转，每 64 步直接计算一对旋转因子以限制累计误差。 */
static atcp_complex_t twiddle[ATCP_FFT_MAX / 2];

static void init_twiddle(void)
{
    static int ready;
    if (ready) return;
    double angle = -2.0 * M_PI / ATCP_FFT_MAX;
    double dr = cos(angle), di = sin(angle);
    double re = 1.0, im = 0.0;
    for (int k = 0; k < ATCP_FFT_MAX / 2; k++) {
        if (k && !(k % 64)) {
            re = cos(angle * k);
            im = sin(angle * k);
        }
        twiddle[k].re = (float)re;
        twiddle[k].im = (float)im;
        double next = re * dr - im * di;
        im = re * di + im * dr;
        re = next;
    }
    ready = 1;
}

static int valid_size(int n)
{
    return n >= 2 && n <= ATCP_FFT_MAX && (n & (n - 1)) == 0;
}

/* 核心 FFT（正向，原地 Cooley-Tukey radix-2 DIT，使用预计算 twiddle） */
static void fft_core(atcp_complex_t *buf, int n)
{
    int len, i, j;

    init_twiddle();
    bit_reversal(buf, n);

    for (len = 2; len <= n; len *= 2) {
        int half = len >> 1;
        int step = ATCP_FFT_MAX / len;  /* twiddle 表的步进 */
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

atcp_status_t atcp_fft(atcp_complex_t *buf, int n)
{
    if (!buf || !valid_size(n)) return ATCP_ERR_INVALID_PARAM;
    fft_core(buf, n);
    return ATCP_OK;
}

atcp_status_t atcp_ifft(atcp_complex_t *buf, int n)
{
    if (!buf || !valid_size(n)) return ATCP_ERR_INVALID_PARAM;
    for (int i = 0; i < n; i++)
        buf[i].im = -buf[i].im;
    fft_core(buf, n);
    float inv_n = 1.0f / (float)n;
    for (int i = 0; i < n; i++) {
        buf[i].re *= inv_n;
        buf[i].im = -buf[i].im * inv_n;
    }
    return ATCP_OK;
}
