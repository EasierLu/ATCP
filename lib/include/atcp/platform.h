#ifndef ATCP_PLATFORM_H
#define ATCP_PLATFORM_H

#include "types.h"

/* 先将整张表初始化为零。回调同步执行，音频数据指针仅在回调内有效。按每声道采样数计数。
 * 返回 0 表示当前暂无空间或数据，负数、超出请求长度和非有限输入均会报告 ATCP_ERR_IO。 */
typedef struct {
    /* 播放端接收 n_samples * n_channels 个交错 float。
     * 默认双声道 [x,-x]，tx_channels=1 时为单声道。仅返回实际接受的前缀长度。 */
    int (*audio_write)(const float *samples, int n_samples, int n_channels, void *user_data);

    /* 采集端始终请求单声道基带。双声道差分输入需由平台先还原为 (L-R)/2。 */
    int (*audio_read)(float *samples, int n_samples, int n_channels, void *user_data);

    /* 单调毫秒计数器，支持 uint32_t 自然回绕。 */
    uint32_t (*get_time_ms)(void *user_data);

    /* 保持有效直到 atcp_destroy 返回。 */
    void *user_data;

    /* 可选的内存池接口，必须成对指定。创建时只分配一次，返回值需满足 malloc
     * 的对齐要求，失败返回 NULL。未指定时使用系统堆，ATCP_NO_HEAP 构建除外。 */
    void *(*allocate)(size_t bytes, void *user_data);
    void (*deallocate)(void *memory, void *user_data);

    /* 可选，同步报告连接变化及错误。message 为只读 UTF-8 字符串，不可重入。 */
    void (*log)(atcp_status_t status, const char *message, void *user_data);
} atcp_platform_t;

#endif /* ATCP_PLATFORM_H */
