#ifndef ATCP_BURST_H
#define ATCP_BURST_H

#include "qam.h"

/* 8 位重复 QPSK 信令。对已知符号加扰，平摊时域峰值。 */
void atcp_signal_build(uint8_t header, atcp_complex_t *sig, int subs);
float atcp_signal_read(const atcp_complex_t *rx, const atcp_complex_t *h, int subs,
                       uint8_t *header);

void atcp_burst_scramble(uint8_t *data, int len, uint8_t signal);
void atcp_burst_map(const uint8_t *data, int bytes, int *pos, const atcp_qam_profile_t *qam,
                    int pilots, int symbol, atcp_complex_t *out, int subs);
void atcp_burst_slice(const atcp_complex_t *rx, int subs, const atcp_qam_profile_t *qam,
                      int pilots, uint8_t *data, int bytes, int *pos);
void atcp_burst_track_pilots(atcp_complex_t *rx, int subs, int sub_low, int pilots, int symbol);

#endif
