#ifndef ATCP_QAM_H
#define ATCP_QAM_H
#include "../../include/atcp/types.h"

/* 线上的阶数代码按表索引固定。奇数位采用矩形星座，I 轴多一位。 */
#define ATCP_QAM_ORDERS 8
typedef struct {
    int order;
    int bits;
    int i_levels;
    int q_levels;
    float norm;
} atcp_qam_profile_t;

const atcp_qam_profile_t *atcp_qam_profile(int order);
int atcp_qam_code(int order);
int atcp_qam_order(int code);
atcp_complex_t atcp_qam_map(const atcp_qam_profile_t *p, unsigned label);
unsigned atcp_qam_slice(const atcp_qam_profile_t *p, atcp_complex_t symbol);

int atcp_qam_bits_per_symbol(int order);

/* QAM调制：bits -> 复数符号（Gray码映射，归一化功率=1）
 * n_bits必须是bits_per_symbol的整数倍
 * symbols_out大小 = n_bits / bits_per_symbol */
atcp_status_t atcp_qam_modulate(const uint8_t *bits, int n_bits, int order,
                            atcp_complex_t *symbols_out, int *n_symbols);

/* QAM解调：复数符号 -> bits（硬判决）
 * bits_out大小 = n_symbols * bits_per_symbol */
atcp_status_t atcp_qam_demodulate(const atcp_complex_t *symbols, int n_symbols, int order,
                              uint8_t *bits_out, int *n_bits);

/* 获取QAM归一化因子 */
float atcp_qam_norm_factor(int order);

#endif
