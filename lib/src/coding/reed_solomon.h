#ifndef ATCP_REED_SOLOMON_H
#define ATCP_REED_SOLOMON_H
#include "../../include/atcp/types.h"

/* RS编解码上下文 */
typedef struct {
    int nsym;                /* 冗余符号数 */
    uint8_t gen_poly[256];   /* 生成多项式系数 */
    int gen_poly_len;        /* 生成多项式长度 */
} atcp_rs_t;

/* 初始化RS上下文（计算生成多项式）*/
atcp_status_t atcp_rs_init(atcp_rs_t *rs, int nsym);

/* 单块有效长度 1 到 254-nsym，含一字节长度前缀，输出 255 字节码字。 */
atcp_status_t atcp_rs_encode(const atcp_rs_t *rs, const uint8_t *data, int data_len,
                         uint8_t *output);

/* 解码单块：输入255字节码字，输出原始数据 */
atcp_status_t atcp_rs_decode(const atcp_rs_t *rs, const uint8_t *codeword,
                         uint8_t *output, int *output_len);

/* 分块编码，每块最多 254-nsym 个数据字节。 */
atcp_status_t atcp_rs_encode_blocks(const atcp_rs_t *rs, const uint8_t *data, int data_len,
                                uint8_t *output, int *output_len);

/* 分块解码 */
atcp_status_t atcp_rs_decode_blocks(const atcp_rs_t *rs, const uint8_t *coded, int coded_len,
                                uint8_t *output, int *output_len);

/* 缩短系统码，只略去已知为零的尾部填充，校验区保持完整。 */
atcp_status_t atcp_rs_encode_short(const atcp_rs_t *rs, const uint8_t *data, int len,
                                   uint8_t *output, int wire_len);
atcp_status_t atcp_rs_decode_short(const atcp_rs_t *rs, const uint8_t *input, int wire_len,
                                   uint8_t *output, int *len);

#endif
