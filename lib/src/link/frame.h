#ifndef ATCP_FRAME_H
#define ATCP_FRAME_H
#include "../../include/atcp/types.h"
#include "../../include/atcp/config.h"

typedef enum {
    ATCP_FRAME_DATA = 1,
    ATCP_FRAME_ACK,
    ATCP_FRAME_HANDSHAKE,
    ATCP_FRAME_HEARTBEAT,
    ATCP_FRAME_RATE_CHANGE
} atcp_frame_type_t;

/* 帧头结构（10字节） */
typedef struct {
    uint8_t type;        /* atcp_frame_type_t */
    uint16_t seq;        /* 序列号 */
    uint16_t payload_len;/* 有效载荷长度 */
    uint8_t flags;       /* 标志位 */
    uint32_t crc;        /* CRC32校验 */
} atcp_frame_header_t;

#define ATCP_FRAME_HEADER_SIZE 10
#define ATCP_CODEWORD_BYTES 255
#define ATCP_MAX_CODEWORDS 3
#define ATCP_FLAG_WINDOW_PROBE 0x08
#define ATCP_FLAG_RATE_VALID   0x80  /* ACK 位 2..0 为建议阶数 */
#define ATCP_FLAG_DATA_ACK     0x80  /* DATA 净荷以三字节 ACK 开头 */
#define ATCP_FLAG_DATA_RATE    0x08  /* DATA 位 6..4 为建议阶数 */

#define ATCP_FLAG_LAST_BLOCK   0x02  /* 本次提交的最后一个数据块 */
#define ATCP_SIGNAL_HANDSHAKE 0x3f  /* 最高两位为 0，与数据帧区分 */

/* CRC 覆盖帧头前六字节和正文，会话标识参与初值，握手使用 session=0。 */
atcp_status_t atcp_frame_build_session(uint32_t session, atcp_frame_type_t type, uint16_t seq,
                                       const uint8_t *data, uint16_t data_len, uint8_t flags,
                                       uint8_t *payload_out, int payload_out_size, int *payload_len);
atcp_status_t atcp_frame_parse_session(uint32_t session, const uint8_t *payload, int payload_len,
                                       atcp_frame_header_t *header);

/* 计算数据在给定配置下需要多少个OFDM符号
 * 输入为RS编码后的总字节数 */
int atcp_frame_calc_ofdm_symbols(int coded_bytes, const atcp_config_t *cfg);

/* 信令中已有长度或调制信息，两端从同一份规则推导容量和导频位置。 */
typedef enum {
    ATCP_BURST_HANDSHAKE,
    ATCP_BURST_CONTROL,
    ATCP_BURST_DATA
} atcp_burst_kind_t;

typedef struct {
    atcp_burst_kind_t kind;
    int order;
    int words;
    int bytes_per_word;
    int data_symbols;
    int pilots;
    uint8_t signal;
} atcp_frame_plan_t;

int atcp_frame_capacity(const atcp_config_t *cfg);
int atcp_frame_word_limit(const atcp_config_t *cfg, int order, int max_words);
atcp_status_t atcp_frame_plan(const atcp_config_t *cfg, atcp_burst_kind_t kind,
                              int order, int words, int data_len, int pilot_interval,
                              atcp_frame_plan_t *out);
atcp_status_t atcp_frame_plan_decode(const atcp_config_t *cfg, uint8_t signal,
                                     int max_order, int max_words, int pilot_interval,
                                     atcp_frame_plan_t *out);

/* 根据实测 SNR 和整帧占用选择最低等速档。 */
int atcp_rate_select(const atcp_config_t *cfg, float snr, int max_order, int max_words);
int atcp_rate_for_payload(const atcp_config_t *cfg, int order, int words, int data_len);

#endif
