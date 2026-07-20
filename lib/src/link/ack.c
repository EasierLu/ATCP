#include "ack.h"
#include <string.h>

atcp_status_t atcp_ack_encode(const atcp_ack_data_t *ack, uint8_t *buf, int *len)
{
    if (!ack || !buf || !len)
        return ATCP_ERR_INVALID_PARAM;

    buf[0] = (uint8_t)(ack->base_seq >> 8);
    buf[1] = (uint8_t)(ack->base_seq & 0xFF);
    buf[2] = ack->bitmap;
    *len = ATCP_ACK_DATA_SIZE;

    return ATCP_OK;
}

atcp_status_t atcp_ack_decode(const uint8_t *buf, int len, atcp_ack_data_t *ack)
{
    if (!buf || !ack || len < ATCP_ACK_DATA_SIZE)
        return ATCP_ERR_INVALID_PARAM;

    ack->base_seq = (uint16_t)((buf[0] << 8) | buf[1]);
    ack->bitmap   = buf[2];

    return ATCP_OK;
}

void atcp_ack_dedup_init(atcp_ack_dedup_t *dedup)
{
    if (!dedup) return;
    memset(dedup, 0, sizeof(*dedup));
}

atcp_bool_t atcp_ack_dedup_check(atcp_ack_dedup_t *dedup, const atcp_ack_data_t *ack)
{
    if (!dedup || !ack)
        return ATCP_FALSE;

    if (ack->base_seq == dedup->last_base_seq &&
        ack->bitmap == dedup->last_bitmap) {
        dedup->dup_count++;
        return ATCP_FALSE;  /* 重复ACK */
    }

    dedup->last_base_seq = ack->base_seq;
    dedup->last_bitmap   = ack->bitmap;
    dedup->dup_count     = 0;
    return ATCP_TRUE;  /* 新ACK */
}

atcp_bool_t atcp_ack_should_use_nack_only(float ber)
{
    return (ber < 1e-4f) ? ATCP_TRUE : ATCP_FALSE;
}

/* Piggyback ACK: 使用 flags 的高3位(bit5-7)携带ACK bitmap的低3位
 * bit7 = piggyback有效标志
 * bit6-5 = ACK bitmap低2位（简化版） */
#define ATCP_PIGGYBACK_FLAG 0x80
#define ATCP_PIGGYBACK_MASK 0x60

uint8_t atcp_ack_piggyback_encode(uint8_t original_flags, uint8_t ack_bitmap_low3)
{
    /* 保留原始flags的低5位，高3位用于piggyback */
    uint8_t result = original_flags & 0x1F;
    result |= ATCP_PIGGYBACK_FLAG;  /* 标记piggyback有效 */
    result |= (ack_bitmap_low3 & 0x03) << 5; /* 低2位放入bit6-5 */
    return result;
}

atcp_bool_t atcp_ack_piggyback_decode(uint8_t flags, uint8_t *ack_bitmap_low3)
{
    if (!(flags & ATCP_PIGGYBACK_FLAG))
        return ATCP_FALSE;
    if (ack_bitmap_low3)
        *ack_bitmap_low3 = (flags & ATCP_PIGGYBACK_MASK) >> 5;
    return ATCP_TRUE;
}
