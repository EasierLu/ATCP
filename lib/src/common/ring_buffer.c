#include "ring_buffer.h"
#include <string.h>

/* pos 和 n 的和可能超出 int，先算到缓冲末尾的距离。 */
static int advance(int pos, int n, int capacity)
{
    int left = capacity - pos;
    return n >= left ? n - left : pos + n;
}

atcp_status_t atcp_ringbuf_init(atcp_ringbuf_t *rb, float *storage, int capacity)
{
    if (!rb || !storage || capacity <= 0 || (size_t)capacity > SIZE_MAX / sizeof(float))
        return ATCP_ERR_INVALID_PARAM;
    rb->buffer = storage;
    rb->capacity = capacity;
    atcp_ringbuf_reset(rb);
    return ATCP_OK;
}

int atcp_ringbuf_write_span(atcp_ringbuf_t *rb, float **data)
{
    if (!rb || !data || rb->count == rb->capacity) return 0;
    int available = rb->capacity - rb->count;
    int contiguous = rb->capacity - rb->head;
    *data = rb->buffer + rb->head;
    return contiguous < available ? contiguous : available;
}

atcp_status_t atcp_ringbuf_commit(atcp_ringbuf_t *rb, int n)
{
    if (!rb || n < 0) return ATCP_ERR_INVALID_PARAM;
    if (n > rb->capacity - rb->head || n > rb->capacity - rb->count)
        return ATCP_ERR_BUFFER_FULL;
    rb->head = advance(rb->head, n, rb->capacity);
    rb->count += n;
    return ATCP_OK;
}

int atcp_ringbuf_read_span(const atcp_ringbuf_t *rb, int offset, const float **data)
{
    if (!rb || !data || offset < 0 || offset >= rb->count) return 0;
    int pos = advance(rb->tail, offset, rb->capacity);
    int available = rb->count - offset;
    int contiguous = rb->capacity - pos;
    *data = rb->buffer + pos;
    return contiguous < available ? contiguous : available;
}

atcp_status_t atcp_ringbuf_discard(atcp_ringbuf_t *rb, int n)
{
    if (!rb || n < 0) return ATCP_ERR_INVALID_PARAM;
    if (n > rb->count) return ATCP_ERR_BUFFER_EMPTY;
    rb->tail = advance(rb->tail, n, rb->capacity);
    rb->count -= n;
    return ATCP_OK;
}

atcp_status_t atcp_ringbuf_write(atcp_ringbuf_t *rb, const float *data, int n)
{
    if (!rb || !data || n <= 0) return ATCP_ERR_INVALID_PARAM;
    if (n > rb->capacity - rb->count) return ATCP_ERR_BUFFER_FULL;
    int first = rb->capacity - rb->head;
    if (first > n) first = n;
    memcpy(rb->buffer + rb->head, data, (size_t)first * sizeof(float));
    if (first < n) memcpy(rb->buffer, data + first, (size_t)(n - first) * sizeof(float));
    rb->head = advance(rb->head, n, rb->capacity);
    rb->count += n;
    return ATCP_OK;
}

atcp_status_t atcp_ringbuf_read(atcp_ringbuf_t *rb, float *data, int n)
{
    atcp_status_t rc = atcp_ringbuf_peek(rb, data, n, 0);
    return rc == ATCP_OK ? atcp_ringbuf_discard(rb, n) : rc;
}

atcp_status_t atcp_ringbuf_peek(const atcp_ringbuf_t *rb, float *data, int n, int offset)
{
    if (!rb || !data || n <= 0 || offset < 0) return ATCP_ERR_INVALID_PARAM;
    if (n > rb->count - offset) return ATCP_ERR_BUFFER_EMPTY;
    const float *src;
    int first = atcp_ringbuf_read_span(rb, offset, &src);
    if (first > n) first = n;
    memcpy(data, src, (size_t)first * sizeof(float));
    if (first < n) memcpy(data + first, rb->buffer, (size_t)(n - first) * sizeof(float));
    return ATCP_OK;
}

int atcp_ringbuf_available(const atcp_ringbuf_t *rb)
{
    return rb ? rb->count : 0;
}

int atcp_ringbuf_free_space(const atcp_ringbuf_t *rb)
{
    return rb ? rb->capacity - rb->count : 0;
}

void atcp_ringbuf_reset(atcp_ringbuf_t *rb)
{
    if (!rb) return;
    rb->head = rb->tail = rb->count = 0;
}
