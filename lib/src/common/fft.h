#ifndef ATCP_FFT_H
#define ATCP_FFT_H
#include "../../include/atcp/types.h"

/* FFT plan: 预计算旋转因子表 */
typedef struct {
    int n;                  /* FFT 点数 */
    atcp_complex_t *twiddle; /* 旋转因子表 W_N^k, k=0..n/2-1 */
} atcp_fft_plan_t;

/* 初始化/释放 FFT plan（预计算 twiddle 表） */
atcp_status_t atcp_fft_init_plan(atcp_fft_plan_t *plan, int n);
void atcp_fft_free_plan(atcp_fft_plan_t *plan);

/* 使用 plan 的正向/逆向 FFT（原地） */
atcp_status_t atcp_fft_exec(const atcp_fft_plan_t *plan, atcp_complex_t *buf);
atcp_status_t atcp_ifft_exec(const atcp_fft_plan_t *plan, atcp_complex_t *buf);

/* 兼容旧接口（内部使用全局缓存 plan） */
atcp_status_t atcp_fft(atcp_complex_t *buf, int n);
atcp_status_t atcp_ifft(atcp_complex_t *buf, int n);

#endif
