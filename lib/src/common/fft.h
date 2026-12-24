#ifndef ATCP_FFT_H
#define ATCP_FFT_H
#include "../../include/atcp/types.h"

/* 所有支持的点数共用一份旋转因子表，仅限单线程调用。 */
#define ATCP_FFT_MAX 1024
atcp_status_t atcp_fft(atcp_complex_t *buf, int n);
atcp_status_t atcp_ifft(atcp_complex_t *buf, int n);

#endif
