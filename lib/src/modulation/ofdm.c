#include "ofdm.h"
#include "../physical/sfo.h"
#include "../common/fft.h"
#include <string.h>

/* 单线程、不可重入，避免每次调制在 MCU 栈上分配 8 KiB。 */
static atcp_complex_t fft_buf[ATCP_OFDM_MAX_FFT];

int atcp_ofdm_num_subcarriers(const atcp_config_t *cfg)
{
    /* DC、Nyquist 及镜像区不能作为数据子载波。先校验端点再相减。 */
    if (!cfg || cfg->sub_low < 1 || cfg->sub_high < cfg->sub_low ||
        cfg->sub_high >= cfg->n_fft / 2)
        return 0;
    return cfg->sub_high - cfg->sub_low + 1;
}

int atcp_ofdm_symbol_samples(const atcp_config_t *cfg)
{
    if (!cfg || cfg->n_fft < 2 || cfg->n_fft > ATCP_OFDM_MAX_FFT ||
        (cfg->n_fft & (cfg->n_fft - 1)) != 0 ||
        cfg->cp_len < 0 || cfg->cp_len > cfg->n_fft)
        return 0;
    return cfg->n_fft + cfg->cp_len;
}

atcp_complex_t *atcp_ofdm_bins(const atcp_config_t *cfg, atcp_complex_t **scratch)
{
    if (!atcp_ofdm_symbol_samples(cfg) || !atcp_ofdm_num_subcarriers(cfg)) return NULL;
    if (scratch) *scratch = fft_buf + cfg->n_fft / 2;
    return fft_buf + cfg->sub_low;
}

atcp_status_t atcp_ofdm_modulate(const atcp_complex_t *freq_symbols, int n_subs,
                             const atcp_config_t *cfg,
                             float *time_out, int *time_len)
{
    if (!freq_symbols || !cfg || !time_out || !time_len)
        return ATCP_ERR_INVALID_PARAM;

    int n_fft  = cfg->n_fft;
    int cp_len = cfg->cp_len;
    int sub_lo = cfg->sub_low;
    int sub_hi = cfg->sub_high;

    if (!atcp_ofdm_symbol_samples(cfg) || n_subs <= 0 ||
        n_subs != atcp_ofdm_num_subcarriers(cfg))
        return ATCP_ERR_INVALID_PARAM;

    /* 有效频点可由映射器原位填好，清零未使用的频点（含 DC、Nyquist）。 */
    if (freq_symbols != fft_buf + sub_lo)
        memmove(fft_buf + sub_lo, freq_symbols, (size_t)n_subs * sizeof(*fft_buf));
    memset(fft_buf, 0, (size_t)sub_lo * sizeof(*fft_buf));
    memset(fft_buf + sub_hi + 1, 0, (size_t)(n_fft - 2 * sub_hi - 1) * sizeof(*fft_buf));
    if (sub_lo > 1)
        memset(fft_buf + n_fft - sub_lo + 1, 0, (size_t)(sub_lo - 1) * sizeof(*fft_buf));

    /* Hermitian 对称，fft_buf[N_FFT - k] = conj(fft_buf[k]) */
    for (int k = sub_lo; k <= sub_hi; k++) {
        fft_buf[n_fft - k].re =  fft_buf[k].re;
        fft_buf[n_fft - k].im = -fft_buf[k].im;
    }

    /* IFFT（原地） */
    atcp_status_t st = atcp_ifft(fft_buf, n_fft);
    if (st != ATCP_OK) return st;

    /* 输出时域，CP + 主体 */
    /* CP: fft_buf[n_fft - cp_len .. n_fft - 1] 的实部 */
    for (int i = 0; i < cp_len; i++) {
        time_out[i] = fft_buf[n_fft - cp_len + i].re;
    }
    /* 主体: fft_buf[0..n_fft-1] 的实部 */
    for (int i = 0; i < n_fft; i++) {
        time_out[cp_len + i] = fft_buf[i].re;
    }

    *time_len = n_fft + cp_len;
    return ATCP_OK;
}

atcp_status_t atcp_ofdm_demodulate(const float *time_in, const atcp_config_t *cfg,
                               atcp_complex_t *freq_symbols_out, int n_subs)
{
    return atcp_ofdm_demodulate_clock(time_in, cfg, freq_symbols_out, n_subs, 0.0f);
}

atcp_status_t atcp_ofdm_demodulate_clock(const float *time_in, const atcp_config_t *cfg,
                                          atcp_complex_t *freq_symbols_out, int n_subs, float rate)
{
    if (!time_in || !cfg || !freq_symbols_out)
        return ATCP_ERR_INVALID_PARAM;

    int n_fft  = cfg->n_fft;
    int cp_len = cfg->cp_len;
    int sub_lo = cfg->sub_low;

    if (!atcp_ofdm_symbol_samples(cfg) || n_subs <= 0 ||
        n_subs != atcp_ofdm_num_subcarriers(cfg))
        return ATCP_ERR_INVALID_PARAM;

    /* 1. 跳过CP，将实数采样转为复数 */
    const float *data = time_in + cp_len;
    if (rate != 0.0f) {
        atcp_status_t rc = atcp_sfo_resample_fft(data, n_fft, rate, fft_buf);
        if (rc != ATCP_OK) return rc;
    } else {
        for (int i = 0; i < n_fft; i++) {
            fft_buf[i].re = data[i];
            fft_buf[i].im = 0.0f;
        }
    }

    /* 2. FFT */
    atcp_status_t st = atcp_fft(fft_buf, n_fft);
    if (st != ATCP_OK) return st;

    /* 3. 提取 [sub_low..sub_high] */
    if (freq_symbols_out != fft_buf + sub_lo)
        memmove(freq_symbols_out, fft_buf + sub_lo, (size_t)n_subs * sizeof(*fft_buf));

    return ATCP_OK;
}
