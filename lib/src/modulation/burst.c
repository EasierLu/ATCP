#include "burst.h"
#include "../common/prng.h"
#include "../physical/sfo.h"
#include <math.h>

#define SIG_SEED 0x51a17e5du
#define INV_SQRT2 0.7071067812f

void atcp_signal_build(uint8_t header, atcp_complex_t *sig, int subs)
{
    atcp_prng_t pn;
    atcp_prng_seed(&pn, SIG_SEED);
    for (int k = 0; k < subs; k++) {
        int bit = 7 - 2 * (k & 3);
        float sign = atcp_prng_bpsk(&pn);
        sig[k].re = (header & (1u << bit) ? INV_SQRT2 : -INV_SQRT2) * sign;
        sig[k].im = (header & (1u << (bit - 1)) ? INV_SQRT2 : -INV_SQRT2) * sign;
    }
}

float atcp_signal_read(const atcp_complex_t *rx, const atcp_complex_t *h, int subs,
                       uint8_t *header)
{
    atcp_prng_t pn;
    float vote[8] = {0}, weight = 0, score = 0;
    atcp_prng_seed(&pn, SIG_SEED);
    for (int k = 0; k < subs; k++) {
        /* 直接用 Y*conj(H) 合并重复位，深衰落子载波权重自然降低。 */
        float sign = atcp_prng_bpsk(&pn);
        float re = (rx[k].re * h[k].re + rx[k].im * h[k].im) * sign;
        float im = (rx[k].im * h[k].re - rx[k].re * h[k].im) * sign;
        vote[2 * (k & 3)] += re;
        vote[2 * (k & 3) + 1] += im;
        weight += fabsf(re) + fabsf(im);
    }
    *header = 0;
    for (int b = 0; b < 8; b++) {
        if (vote[b] > 0.0f) *header |= (uint8_t)(1u << (7 - b));
        score += fabsf(vote[b]);
    }
    return weight > 1e-15f ? score / weight : 0.0f;
}

/* 仅平衡零填充和重复数据的频谱，不提供保密性。 */
void atcp_burst_scramble(uint8_t *data, int len, uint8_t signal)
{
    atcp_prng_t pn;
    atcp_prng_seed(&pn, 0xc9e43d25u ^ signal);
    for (int i = 0; i < len; i++) data[i] ^= (uint8_t)atcp_prng_next(&pn);
}

static int is_pilot(int k, int subs, int pilots)
{
    return pilots && (k + 1) * pilots / subs != k * pilots / subs;
}

static float pilot_value(int k, int symbol)
{
    uint32_t v = (uint32_t)(k + 1 + 257 * symbol) * 2654435761u;
    return ((v ^ (v >> 7)) & 0x80000u) ? 1.0f : -1.0f;
}

/* 按 MSB 优先直接读写压紧字节流。9/11 位星座最后一点在低位补零。 */
void atcp_burst_map(const uint8_t *data, int bytes, int *pos, const atcp_qam_profile_t *qam,
                    int pilots, int symbol, atcp_complex_t *out, int subs)
{
    int bit = *pos;
    for (int k = 0; k < subs; k++) {
        if (is_pilot(k, subs, pilots)) {
            out[k].re = pilot_value(k, symbol);
            out[k].im = 0.0f;
        } else if (bit < bytes * 8) {
            unsigned label = 0;
            for (int b = 0; b < qam->bits; b++) {
                label <<= 1;
                if (bit < bytes * 8) {
                    label |= (data[bit >> 3] >> (7 - (bit & 7))) & 1u;
                    bit++;
                }
            }
            out[k] = atcp_qam_map(qam, label);
        } else {
            out[k].re = out[k].im = 0;
        }
    }
    *pos = bit;
}

void atcp_burst_slice(const atcp_complex_t *rx, int subs, const atcp_qam_profile_t *qam,
                      int pilots, uint8_t *data, int bytes, int *pos)
{
    int bit = *pos;
    for (int k = 0; k < subs && bit < bytes * 8; k++) {
        if (is_pilot(k, subs, pilots)) continue;
        unsigned label = atcp_qam_slice(qam, rx[k]);
        for (int b = qam->bits - 1; b >= 0 && bit < bytes * 8; b--, bit++) {
            if (!(bit & 7)) data[bit >> 3] = 0;
            data[bit >> 3] |= (uint8_t)(((label >> b) & 1u) << (7 - (bit & 7)));
        }
    }
    *pos = bit;
}

void atcp_burst_track_pilots(atcp_complex_t *rx, int subs, int sub_low, int pilots, int symbol)
{
    if (pilots < 4) return;
    float xy = 0, xx = 0;
    for (int k = 0; k < subs; k++) {
        if (!is_pilot(k, subs, pilots)) continue;
        float sign = pilot_value(k, symbol);
        float re = rx[k].re * sign, im = rx[k].im * sign;
        if (re < 0.4f || re > 1.6f || fabsf(im) > 0.6f) continue;
        float x = (float)(sub_low + k);
        xy += x * im;
        xx += x * x * re;
    }
    if (xx > 0.0f) atcp_sfo_rotate(rx, subs, sub_low, -0.7f * xy / xx);
}
