#include "channel_est.h"
#include <string.h>
#include <math.h>

/* 复数除法: a / b = a * conj(b) / |b|² */
static atcp_complex_t cdiv(atcp_complex_t a, atcp_complex_t b)
{
    float denom = b.re * b.re + b.im * b.im;
    atcp_complex_t r;
    if (denom < 1e-12f) {
        r.re = 0.0f;
        r.im = 0.0f;
    } else {
        r.re = (a.re * b.re + a.im * b.im) / denom;
        r.im = (a.im * b.re - a.re * b.im) / denom;
    }
    return r;
}

atcp_status_t atcp_channel_estimate(const atcp_complex_t *rx_train, const atcp_complex_t *tx_train,
                                int n_subs, atcp_complex_t *H_out)
{
    if (!rx_train || !tx_train || !H_out || n_subs <= 0)
        return ATCP_ERR_INVALID_PARAM;

    /* H(k) = Rx(k) / Tx(k)
     * 训练符号是BPSK(±1+0j)，Tx(k).im=0，所以除法简化为：
     * H(k).re = Rx(k).re * Tx(k).re  (因为 1/±1 = ±1)
     * H(k).im = Rx(k).im * Tx(k).re
     * 但为通用性仍使用复数除法 */
    for (int k = 0; k < n_subs; k++) {
        H_out[k] = cdiv(rx_train[k], tx_train[k]);
    }

    return ATCP_OK;
}

atcp_status_t atcp_channel_estimate_avg(const atcp_complex_t *rx_trains[], const atcp_complex_t *tx_train,
                                    int n_trains, int n_subs, atcp_complex_t *H_out)
{
    if (!rx_trains || !tx_train || !H_out || n_trains <= 0 || n_subs <= 0)
        return ATCP_ERR_INVALID_PARAM;

    /* 先清零累加器 */
    memset(H_out, 0, sizeof(atcp_complex_t) * (size_t)n_subs);

    float inv_n = 1.0f / (float)n_trains;

    for (int t = 0; t < n_trains; t++) {
        if (!rx_trains[t]) return ATCP_ERR_INVALID_PARAM;
        for (int k = 0; k < n_subs; k++) {
            atcp_complex_t h = cdiv(rx_trains[t][k], tx_train[k]);
            H_out[k].re += h.re;
            H_out[k].im += h.im;
        }
    }

    /* 求平均 */
    for (int k = 0; k < n_subs; k++) {
        H_out[k].re *= inv_n;
        H_out[k].im *= inv_n;
    }

    return ATCP_OK;
}

atcp_status_t atcp_channel_equalize(const atcp_complex_t *rx_data, const atcp_complex_t *H,
                                int n_subs, atcp_complex_t *eq_out)
{
    if (!rx_data || !H || !eq_out || n_subs <= 0)
        return ATCP_ERR_INVALID_PARAM;

    for (int k = 0; k < n_subs; k++) {
        float h_abs2 = H[k].re * H[k].re + H[k].im * H[k].im;
        if (h_abs2 < 1e-12f) {
            /* H(k) ≈ 0，该子载波不可靠，输出零 */
            eq_out[k].re = 0.0f;
            eq_out[k].im = 0.0f;
        } else {
            eq_out[k] = cdiv(rx_data[k], H[k]);
        }
    }

    return ATCP_OK;
}

atcp_status_t atcp_channel_update(atcp_complex_t *H, const atcp_complex_t *rx_pilot,
                              const atcp_complex_t *tx_pilot, int n_subs, float alpha)
{
    if (!H || !rx_pilot || !tx_pilot || n_subs <= 0)
        return ATCP_ERR_INVALID_PARAM;
    if (alpha < 0.0f || alpha > 1.0f)
        return ATCP_ERR_INVALID_PARAM;

    float beta = 1.0f - alpha;

    for (int k = 0; k < n_subs; k++) {
        atcp_complex_t h_new = cdiv(rx_pilot[k], tx_pilot[k]);
        H[k].re = alpha * h_new.re + beta * H[k].re;
        H[k].im = alpha * h_new.im + beta * H[k].im;
    }

    return ATCP_OK;
}

atcp_status_t atcp_channel_smooth(atcp_complex_t *H, int n_subs, int window_size)
{
    if (!H || n_subs <= 0)
        return ATCP_ERR_INVALID_PARAM;
    if (window_size <= 1)
        return ATCP_OK; /* 无需平滑 */

    /* 确保窗口为奇数 */
    if (window_size % 2 == 0) window_size++;
    if (window_size > n_subs) window_size = n_subs | 1; /* 不超过子载波数 */
    if (window_size <= 1) return ATCP_OK;

    int half = window_size / 2;
    float inv_w = 1.0f / (float)window_size;

    /* 使用临时缓冲区避免原地覆盖 */
    atcp_complex_t tmp[256];
    if (n_subs > 256) return ATCP_ERR_INVALID_PARAM;

    for (int k = 0; k < n_subs; k++) {
        float sum_re = 0.0f, sum_im = 0.0f;
        int count = 0;
        for (int j = -half; j <= half; j++) {
            int idx = k + j;
            if (idx >= 0 && idx < n_subs) {
                sum_re += H[idx].re;
                sum_im += H[idx].im;
                count++;
            }
        }
        tmp[k].re = sum_re / (float)count;
        tmp[k].im = sum_im / (float)count;
    }

    memcpy(H, tmp, sizeof(atcp_complex_t) * (size_t)n_subs);
    (void)inv_w;
    return ATCP_OK;
}

float atcp_channel_estimate_snr(const atcp_complex_t *rx_train, const atcp_complex_t *tx_train,
                                const atcp_complex_t *H, int n_subs)
{
    if (!rx_train || !tx_train || !H || n_subs <= 0)
        return -100.0f;

    /* 计算信号功率和噪声功率
     * 均衡后的理想符号: tx_train[k]
     * 实际均衡后: rx_train[k] / H[k]
     * 误差 = 均衡后 - 理想
     * SNR = 信号功率 / 噪声功率 */
    float signal_power = 0.0f;
    float noise_power = 0.0f;

    for (int k = 0; k < n_subs; k++) {
        float h_abs2 = H[k].re * H[k].re + H[k].im * H[k].im;
        if (h_abs2 < 1e-12f) continue;

        /* 均衡后的符号 */
        atcp_complex_t eq = cdiv(rx_train[k], H[k]);

        /* 信号功率: |tx_train|^2 */
        float sig = tx_train[k].re * tx_train[k].re + tx_train[k].im * tx_train[k].im;
        signal_power += sig;

        /* 误差功率 */
        float err_re = eq.re - tx_train[k].re;
        float err_im = eq.im - tx_train[k].im;
        noise_power += err_re * err_re + err_im * err_im;
    }

    if (noise_power < 1e-15f) {
        return 60.0f; /* 几乎无噪声，返回最大 SNR */
    }

    float snr_linear = signal_power / noise_power;
    return 10.0f * log10f(snr_linear);
}
