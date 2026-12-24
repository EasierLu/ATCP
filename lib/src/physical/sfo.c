#include "sfo.h"
#include "../common/fft.h"
#include <math.h>
#include <stddef.h>

#ifndef M_PI
#define M_PI 3.14159265358979323846
#endif

float atcp_sfo_estimate(const float *pilot_phases, const int *symbol_indices,
                      int n_pilots, int n_fft, int cp_len, int sample_rate)
{
    (void)sample_rate; /* 结果以相对频偏 ppm 表示。 */
    if (!pilot_phases || !symbol_indices || n_pilots < 2 || n_fft <= 0)
        return 0.0f;

    /*
     * 最小二乘线性拟合: phase = a * symbol_index + b
     * a = (n*Σ(x*y) - Σx*Σy) / (n*Σ(x²) - (Σx)²)
     * 其中 x = symbol_indices, y = pilot_phases
     */
    float sum_x  = 0.0f;
    float sum_y  = 0.0f;
    float sum_xy = 0.0f;
    float sum_x2 = 0.0f;
    int n = n_pilots;

    for (int i = 0; i < n; i++) {
        float x = (float)symbol_indices[i];
        float y = pilot_phases[i];
        sum_x  += x;
        sum_y  += y;
        sum_xy += x * y;
        sum_x2 += x * x;
    }

    float denom = (float)n * sum_x2 - sum_x * sum_x;
    if (fabsf(denom) < 1e-12f)
        return 0.0f;

    float slope_a = ((float)n * sum_xy - sum_x * sum_y) / denom;

    /*
     * 斜率 a 是每OFDM符号的相位漂移（弧度/符号）
     * SFO_ppm = a * N_FFT / (2π * (N_FFT + CP_LEN)) * 1e6
     */
    float symbol_dur = (float)n_fft + (float)cp_len;
    if (symbol_dur <= 0) return 0;
    float sfo_ppm = slope_a * (float)n_fft / (2.0f * (float)M_PI * symbol_dur) * 1e6f;

    return sfo_ppm;
}

atcp_status_t atcp_sfo_compensate(atcp_complex_t *freq_symbols, int n_subs,
                              float sfo_ppm, int symbol_idx,
                              int sub_low, int n_fft, int cp_len)
{
    if (!freq_symbols || n_subs <= 0 || n_fft <= 0)
        return ATCP_ERR_INVALID_PARAM;

    /*
     * 每个子载波 k 的补偿相位：
     * θ(k) = -2π * (sub_low + k) * sfo_ppm * 1e-6 * symbol_idx * (N_FFT+CP_LEN) / N_FFT
     */
    float symbol_dur_ratio = 1.0f + (float)cp_len / (float)n_fft;
    float base = -2.0f * (float)M_PI * sfo_ppm * 1e-6f * (float)symbol_idx * symbol_dur_ratio;
    if (!isfinite(base)) return ATCP_ERR_INVALID_PARAM;
    atcp_sfo_rotate(freq_symbols, n_subs, sub_low, base);
    return ATCP_OK;
}

void atcp_sfo_rotate(atcp_complex_t *symbols, int subs, int sub_low, float slope)
{
    if (!symbols || subs <= 0 || slope == 0.0f) return;
    float c = cosf(slope * (float)sub_low), s = sinf(slope * (float)sub_low);
    float dc = cosf(slope), ds = sinf(slope);
    for (int k = 0; k < subs; k++) {
        float re = symbols[k].re, im = symbols[k].im;
        symbols[k].re = re * c - im * s;
        symbols[k].im = re * s + im * c;
        float next = c * dc - s * ds;
        s = s * dc + c * ds;
        c = next;
    }
}

float atcp_sfo_fit(const atcp_complex_t *first, const atcp_complex_t *second, int subs, int sub_low)
{
    if (!first || !second || subs < 1 || sub_low < 0) return 0;
    /* 直通音频基带的相位差随物理频点线性增长，用信道能量加权。
     * 两次小角迭代降低较大时钟差下 sin(theta) 与 theta 的偏差。 */
    double xy = 0, xx = 0;
    for (int k = 0; k < subs; k++) {
        double x = (double)sub_low + k;
        double re = (double)first[k].re * second[k].re + (double)first[k].im * second[k].im;
        double im = (double)first[k].re * second[k].im - (double)first[k].im * second[k].re;
        xy += x * im;
        xx += x * x * re;
    }
    if (!(xx > 1e-12)) return 0;
    double slope = xy / xx;
    if (!isfinite(slope) || fabs(slope) > 0.005) return 0;
    double correction = 0;
    for (int k = 0; k < subs; k++) {
        double x = (double)sub_low + k;
        double re = (double)first[k].re * second[k].re + (double)first[k].im * second[k].im;
        double theta = x * slope;
        correction += x * re * theta * theta * theta / 3.0;
    }
    return (float)(slope - correction / xx);
}

atcp_status_t atcp_sfo_resample_fft(const float *samples, int n, float rate, atcp_complex_t *out)
{
    if (!samples || !out || n < 32 || n > ATCP_FFT_MAX || (n & (n - 1)) || !isfinite(rate) ||
        fabsf(rate) * n > 0.5f) return ATCP_ERR_INVALID_PARAM;
    /* 频域相位旋转只能对齐符号中心。符号内部的时间伸缩还会带来子载波间干扰。
     * 用 Hann 窗截断 sinc 的一、二阶导数，系数为 (-1)^(j+1) * w(j) / j 和它除以 j。
     * 仅在一个 FFT 窗内环绕取样，不向调用方索取前后额外样本。 */
    static const float weights[][2] = {
        { 0.9903926402f, 0.9903926402f },
        { -0.4809698831f, -0.2404849416f },
        { 0.3052449354f, 0.1017483118f },
        { -0.2133883476f, -0.0533470869f },
        { 0.1555570233f, 0.0311114047f },
        { -0.1152236194f, -0.0192039366f },
        { 0.0853635944f, 0.0121947992f },
        { -0.0625000000f, -0.0078125000f },
        { 0.0447172043f, 0.0049685783f },
        { -0.0308658284f, -0.0030865828f },
        { 0.0202013530f, 0.0018364866f },
        { -0.0122038841f, -0.0010169903f },
        { 0.0064819380f, 0.0004986106f },
        { -0.0027185881f, -0.0001941849f },
        { 0.0006404907f, 0.0000426994f }
    };
    for (int i = 0; i < n; i++) {
        float d = ((n - 1) * 0.5f - i) * rate;
        float a = 0, b = 0, x = samples[i];
        for (int j = 1; j <= 15; j++) {
            float l = samples[(i + n - j) & (n - 1)];
            float r = samples[(i + j) & (n - 1)];
            a += weights[j - 1][0] * (r - l);
            b += weights[j - 1][1] * (r + l - 2.0f * x);
        }
        out[i].re = x + d * (a + d * b);
        out[i].im = 0;
    }
    return ATCP_OK;
}
