#ifndef ATCP_RING_BUFFER_H
#define ATCP_RING_BUFFER_H
#include "../../include/atcp/types.h"

typedef struct {
    float *buffer;
    int capacity;
    int head;      /* 写入位置 */
    int tail;      /* 读取位置 */
    int count;     /* 当前元素数 */
} atcp_ringbuf_t;

atcp_status_t atcp_ringbuf_init(atcp_ringbuf_t *rb, float *storage, int capacity);
/* 直接访问当前连续区，返回可用的 float 数。写后 commit，读后 discard。
 * 返回 0 时没有可用区间。下一次修改缓冲区后不得继续使用先前指针。 */
int atcp_ringbuf_write_span(atcp_ringbuf_t *rb, float **data);
atcp_status_t atcp_ringbuf_commit(atcp_ringbuf_t *rb, int n);
int atcp_ringbuf_read_span(const atcp_ringbuf_t *rb, int offset, const float **data);
atcp_status_t atcp_ringbuf_discard(atcp_ringbuf_t *rb, int n);

/* 复制接口允许跨越缓冲区末尾。 */
atcp_status_t atcp_ringbuf_write(atcp_ringbuf_t *rb, const float *data, int n);
atcp_status_t atcp_ringbuf_read(atcp_ringbuf_t *rb, float *data, int n);
atcp_status_t atcp_ringbuf_peek(const atcp_ringbuf_t *rb, float *data, int n, int offset);
int atcp_ringbuf_available(const atcp_ringbuf_t *rb);    /* 可读数量 */
int atcp_ringbuf_free_space(const atcp_ringbuf_t *rb);   /* 可写数量 */
void atcp_ringbuf_reset(atcp_ringbuf_t *rb);

#endif
