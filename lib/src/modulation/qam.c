#include "qam.h"
#include <limits.h>
#include <math.h>

/* norm = sqrt((I^2 + Q^2 - 2) / 3)，所有星座平均能量均为 1。 */
static const atcp_qam_profile_t profiles[ATCP_QAM_ORDERS] = {
    {    4,  2,  2,  2, 1.414213562f },
    {   16,  4,  4,  4, 3.162277660f },
    {   64,  6,  8,  8, 6.480740698f },
    {  256,  8, 16, 16, 13.038404810f },
    {  512,  9, 32, 16, 20.639767441f },
    { 1024, 10, 32, 32, 26.115129714f },
    { 2048, 11, 64, 32, 41.303752856f },
    { 4096, 12, 64, 64, 52.249401910f }
};

int atcp_qam_code(int order)
{
    for (int i = 0; i < ATCP_QAM_ORDERS; i++)
        if (profiles[i].order == order) return i;
    return -1;
}

int atcp_qam_order(int code)
{
    return code >= 0 && code < ATCP_QAM_ORDERS ? profiles[code].order : 0;
}

const atcp_qam_profile_t *atcp_qam_profile(int order)
{
    int code = atcp_qam_code(order);
    return code >= 0 ? &profiles[code] : NULL;
}

int atcp_qam_bits_per_symbol(int order)
{
    const atcp_qam_profile_t *p = atcp_qam_profile(order);
    return p ? p->bits : -1;
}

float atcp_qam_norm_factor(int order)
{
    const atcp_qam_profile_t *p = atcp_qam_profile(order);
    return p ? p->norm : 0.0f;
}

static int gray_to_bin(unsigned g)
{
    g ^= g >> 1;
    g ^= g >> 2;
    return (int)(g ^ (g >> 4));
}

atcp_complex_t atcp_qam_map(const atcp_qam_profile_t *p, unsigned label)
{
    int i = gray_to_bin(label >> (p->bits / 2));
    int q = gray_to_bin(label & (unsigned)(p->q_levels - 1));
    atcp_complex_t result;
    result.re = (float)(2 * i - p->i_levels + 1) / p->norm;
    result.im = (float)(2 * q - p->q_levels + 1) / p->norm;
    return result;
}

static unsigned axis_gray(float x, int levels)
{
    /* 先限幅再取整，避免极大值转整数越界。中点归入较高电平。 */
    float bin = (x + (float)levels) * 0.5f;
    unsigned k = !(bin > 0.0f) ? 0u :
                 bin >= (float)levels ? (unsigned)(levels - 1) : (unsigned)bin;
    return k ^ (k >> 1);
}

unsigned atcp_qam_slice(const atcp_qam_profile_t *p, atcp_complex_t symbol)
{
    unsigned i = axis_gray(symbol.re * p->norm, p->i_levels);
    unsigned q = axis_gray(symbol.im * p->norm, p->q_levels);
    return (i << (p->bits / 2)) | q;
}

atcp_status_t atcp_qam_modulate(const uint8_t *bits, int n_bits, int order,
                                atcp_complex_t *symbols_out, int *n_symbols)
{
    const atcp_qam_profile_t *p = atcp_qam_profile(order);
    if (!bits || !symbols_out || !n_symbols || !p || n_bits < 0 || n_bits % p->bits)
        return ATCP_ERR_INVALID_PARAM;

    *n_symbols = n_bits / p->bits;
    for (int s = 0; s < *n_symbols; s++) {
        unsigned label = 0;
        for (int b = 0; b < p->bits; b++) label = (label << 1) | (*bits++ & 1u);
        symbols_out[s] = atcp_qam_map(p, label);
    }
    return ATCP_OK;
}

atcp_status_t atcp_qam_demodulate(const atcp_complex_t *symbols, int n_symbols, int order,
                                  uint8_t *bits_out, int *n_bits)
{
    const atcp_qam_profile_t *p = atcp_qam_profile(order);
    if (!symbols || !bits_out || !n_bits || !p || n_symbols < 0 || n_symbols > INT_MAX / p->bits)
        return ATCP_ERR_INVALID_PARAM;

    for (int s = 0; s < n_symbols; s++) {
        if (!isfinite(symbols[s].re) || !isfinite(symbols[s].im)) return ATCP_ERR_INVALID_PARAM;
        unsigned label = atcp_qam_slice(p, symbols[s]);
        for (int b = p->bits - 1; b >= 0; b--) *bits_out++ = (uint8_t)((label >> b) & 1u);
    }
    *n_bits = n_symbols * p->bits;
    return ATCP_OK;
}
