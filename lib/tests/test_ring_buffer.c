/* 用线性 FIFO 作参照，交替验证直接访问、跨尾复制和失败后的队列内容。 */
#include "common/ring_buffer.h"
#include <limits.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define REQUIRE(expr) do { if (!(expr)) { \
    fprintf(stderr, "line %d: %s\n", __LINE__, #expr); exit(1); \
} } while (0)

static void exercise(int size)
{
    float storage[33], expected[33], data[33];
    atcp_ringbuf_t rb;
    REQUIRE(atcp_ringbuf_init(&rb, storage, size) == ATCP_OK);
    int used = 0;
    uint32_t seed = 73;
    for (int i = 0; i < 10000; i++) {
        seed = seed * 1664525u + 1013904223u;
        int n = 1 + (int)((seed >> 8) % (uint32_t)size);
        int op = (int)(seed >> 30);
        if (op < 2) {
            for (int j = 0; j < n; j++) data[j] = (float)(i * size + j);
            if (!op) {
                float *dst;
                int writable = atcp_ringbuf_write_span(&rb, &dst);
                REQUIRE(writable >= 0 && writable <= size - used && ((writable == 0) == (used == size)));
                REQUIRE(atcp_ringbuf_commit(&rb, writable + 1) == ATCP_ERR_BUFFER_FULL);
                if (n > writable) n = writable;
                if (n) memcpy(dst, data, (size_t)n * sizeof(float));
                REQUIRE(atcp_ringbuf_commit(&rb, n) == ATCP_OK);
            } else if (n <= size - used) {
                REQUIRE(atcp_ringbuf_write(&rb, data, n) == ATCP_OK);
            } else {
                REQUIRE(atcp_ringbuf_write(&rb, data, n) == ATCP_ERR_BUFFER_FULL);
                n = 0;
            }
            memcpy(expected + used, data, (size_t)n * sizeof(float));
            used += n;
        } else if (n > used) {
            REQUIRE(atcp_ringbuf_discard(&rb, n) == ATCP_ERR_BUFFER_EMPTY);
            REQUIRE(atcp_ringbuf_read(&rb, data, n) == ATCP_ERR_BUFFER_EMPTY);
        } else {
            if (op == 2) {
                REQUIRE(atcp_ringbuf_read(&rb, data, n) == ATCP_OK);
                REQUIRE(!memcmp(expected, data, (size_t)n * sizeof(float)));
            } else {
                REQUIRE(atcp_ringbuf_discard(&rb, n) == ATCP_OK);
            }
            used -= n;
            memmove(expected, expected + n, (size_t)used * sizeof(float));
        }
        REQUIRE(atcp_ringbuf_available(&rb) == used && atcp_ringbuf_free_space(&rb) == size - used);
        if (used) {
            const float *src;
            int offset = i % used;
            int span = atcp_ringbuf_read_span(&rb, offset, &src);
            REQUIRE(span > 0 && span <= used - offset);
            REQUIRE(!memcmp(src, expected + offset, (size_t)span * sizeof(float)));
            REQUIRE(atcp_ringbuf_peek(&rb, data, used - offset, offset) == ATCP_OK);
            REQUIRE(!memcmp(data, expected + offset, (size_t)(used - offset) * sizeof(float)));
        }
    }
    REQUIRE(atcp_ringbuf_peek(&rb, data, 1, INT_MAX) == ATCP_ERR_BUFFER_EMPTY);
    REQUIRE(atcp_ringbuf_peek(&rb, data, INT_MAX, 1) == ATCP_ERR_BUFFER_EMPTY);
    REQUIRE(atcp_ringbuf_discard(&rb, -1) == ATCP_ERR_INVALID_PARAM);
    REQUIRE(atcp_ringbuf_commit(&rb, -1) == ATCP_ERR_INVALID_PARAM);
    atcp_ringbuf_reset(&rb);
    REQUIRE(!atcp_ringbuf_available(&rb) && atcp_ringbuf_free_space(&rb) == size);
}

int main(void)
{
    for (int i = 1; i <= 33; i++) exercise(i);
    puts("ring buffer passed, 330000 operations");
    return 0;
}
