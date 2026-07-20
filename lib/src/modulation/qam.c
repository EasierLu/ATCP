#include "qam.h"
#include <math.h>
#include <string.h>

/* ---------- 内部工具 ---------- */

/* 二进制转Gray码 */
static int bin_to_gray(int v) { return v ^ (v >> 1); }

/* Gray码转二进制 */
static int gray_to_bin(int g)
{
    int b = g;
    while (g >>= 1) b ^= g;
    return b;
}

/* 验证QAM阶数是否支持 */
static int qam_order_valid(int order)
{
    return (order == 4 || order == 16 || order == 64 || order == 256);
}

/* ---------- 星座查找表 ---------- */

/* 最大支持 QAM-256: 每符号 8 bit, 256 个星座点 */

/* 标志: 查找表是否已初始化 */
static int s_tables_ready = 0;

/* 所有阶数的星座表缓存 */
static atcp_complex_t s_const_qpsk[4];
static atcp_complex_t s_const_16[16];
static atcp_complex_t s_const_64[64];
static atcp_complex_t s_const_256[256];

/* 解调用的比特输出表: 索引为星座点索引, 输出为 bps 个 bit */
static uint8_t s_bits_qpsk[4][2];
static uint8_t s_bits_16[16][4];
static uint8_t s_bits_64[64][6];
static uint8_t s_bits_256[256][8];

static void build_constellation(int order, atcp_complex_t *table)
{
    int bps = 0;
    int tmp = order;
    while (tmp > 1) { bps++; tmp >>= 1; }

    int sqrt_m = (int)roundf(sqrtf((float)order));
    int half_bps = bps / 2;
    float norm = sqrtf(2.0f * (float)(order - 1) / 3.0f);

    for (int idx = 0; idx < order; idx++) {
        /* idx 的高 half_bps 位为 I 轴 Gray 值, 低 half_bps 位为 Q 轴 Gray 值 */
        int i_gray = idx >> half_bps;
        int q_gray = idx & ((1 << half_bps) - 1);

        int i_bin = gray_to_bin(i_gray);
        int q_bin = gray_to_bin(q_gray);

        float i_coord = (float)(2 * i_bin - (sqrt_m - 1));
        float q_coord = (float)(2 * q_bin - (sqrt_m - 1));

        table[idx].re = i_coord / norm;
        table[idx].im = q_coord / norm;
    }
}

static void build_bits_table(int order, uint8_t *bits_table)
{
    int bps = 0;
    int tmp = order;
    while (tmp > 1) { bps++; tmp >>= 1; }

    int half_bps = bps / 2;

    for (int idx = 0; idx < order; idx++) {
        int i_gray = idx >> half_bps;
        int q_gray = idx & ((1 << half_bps) - 1);

        uint8_t *bp = bits_table + idx * bps;
        for (int b = half_bps - 1; b >= 0; b--) {
            bp[half_bps - 1 - b] = (uint8_t)((i_gray >> b) & 1);
        }
        for (int b = half_bps - 1; b >= 0; b--) {
            bp[half_bps + (half_bps - 1 - b)] = (uint8_t)((q_gray >> b) & 1);
        }
    }
}

void atcp_qam_init_tables(void)
{
    if (s_tables_ready) return;

    build_constellation(4, s_const_qpsk);
    build_constellation(16, s_const_16);
    build_constellation(64, s_const_64);
    build_constellation(256, s_const_256);

    build_bits_table(4, (uint8_t *)s_bits_qpsk);
    build_bits_table(16, (uint8_t *)s_bits_16);
    build_bits_table(64, (uint8_t *)s_bits_64);
    build_bits_table(256, (uint8_t *)s_bits_256);

    s_tables_ready = 1;
}

/* 获取指定阶数的星座表指针 */
static const atcp_complex_t *get_constellation(int order)
{
    switch (order) {
        case 4:   return s_const_qpsk;
        case 16:  return s_const_16;
        case 64:  return s_const_64;
        case 256: return s_const_256;
        default:  return NULL;
    }
}

/* 获取指定阶数的比特表指针 */
static const uint8_t *get_bits_table(int order)
{
    switch (order) {
        case 4:   return (const uint8_t *)s_bits_qpsk;
        case 16:  return (const uint8_t *)s_bits_16;
        case 64:  return (const uint8_t *)s_bits_64;
        case 256: return (const uint8_t *)s_bits_256;
        default:  return NULL;
    }
}

/* ---------- 公开接口 ---------- */

int atcp_qam_bits_per_symbol(int order)
{
    switch (order) {
        case   4: return 2;
        case  16: return 4;
        case  64: return 6;
        case 256: return 8;
        default:  return -1;
    }
}

float atcp_qam_norm_factor(int order)
{
    /* norm = sqrt(2*(M-1)/3) */
    return sqrtf(2.0f * (float)(order - 1) / 3.0f);
}

atcp_status_t atcp_qam_modulate(const uint8_t *bits, int n_bits, int order,
                            atcp_complex_t *symbols_out, int *n_symbols)
{
    if (!bits || !symbols_out || !n_symbols)
        return ATCP_ERR_INVALID_PARAM;
    if (!qam_order_valid(order))
        return ATCP_ERR_INVALID_PARAM;

    int bps = atcp_qam_bits_per_symbol(order);
    if (n_bits % bps != 0)
        return ATCP_ERR_INVALID_PARAM;

    /* 确保表已初始化 */
    if (!s_tables_ready) atcp_qam_init_tables();

    const atcp_complex_t *constellation = get_constellation(order);
    if (!constellation) return ATCP_ERR_INVALID_PARAM;

    int nsym = n_bits / bps;
    *n_symbols = nsym;

    for (int s = 0; s < nsym; s++) {
        const uint8_t *bp = bits + s * bps;

        /* 将 bps 个 bit 打包为索引 */
        int idx = 0;
        for (int b = 0; b < bps; b++) {
            idx = (idx << 1) | (bp[b] & 1);
        }

        symbols_out[s] = constellation[idx];
    }

    return ATCP_OK;
}

atcp_status_t atcp_qam_demodulate(const atcp_complex_t *symbols, int n_symbols, int order,
                              uint8_t *bits_out, int *n_bits)
{
    if (!symbols || !bits_out || !n_bits)
        return ATCP_ERR_INVALID_PARAM;
    if (!qam_order_valid(order))
        return ATCP_ERR_INVALID_PARAM;

    int bps = atcp_qam_bits_per_symbol(order);
    *n_bits = n_symbols * bps;

    /* 确保表已初始化 */
    if (!s_tables_ready) atcp_qam_init_tables();

    const atcp_complex_t *constellation = get_constellation(order);
    const uint8_t *bits_table = get_bits_table(order);
    if (!constellation || !bits_table) return ATCP_ERR_INVALID_PARAM;

    for (int s = 0; s < n_symbols; s++) {
        float re = symbols[s].re;
        float im = symbols[s].im;

        /* 最近邻搜索：找星座图中距离最近的点 */
        float min_dist = 1e30f;
        int best_idx = 0;

        for (int idx = 0; idx < order; idx++) {
            float dr = re - constellation[idx].re;
            float di = im - constellation[idx].im;
            float dist = dr * dr + di * di;
            if (dist < min_dist) {
                min_dist = dist;
                best_idx = idx;
            }
        }

        /* 从比特表中取出对应的 bit 序列 */
        const uint8_t *bp = bits_table + best_idx * bps;
        memcpy(bits_out + s * bps, bp, (size_t)bps);
    }

    return ATCP_OK;
}
