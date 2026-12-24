#ifndef ATCP_TEST_PLATFORM_H
#define ATCP_TEST_PLATFORM_H

#include "atcp/atcp.h"
#include <stdlib.h>
#include <string.h>

/* 模拟平台内存池中的非零旧内容。调用方负责内存，协议栈不依赖系统堆。 */
static void *test_allocate(size_t bytes, void *user)
{
    (void)user;
    void *p = malloc(bytes);
    if (p) memset(p, 0xA5, bytes);
    return p;
}

static void test_deallocate(void *memory, void *user)
{
    (void)user;
    free(memory);
}

#endif
