#ifndef ATCP_H
#define ATCP_H

#include "types.h"
#include "config.h"
#include "platform.h"

#ifdef __cplusplus
extern "C" {
#endif

/* 单线程、不可重入。包括查询和销毁在内的所有调用都由同一线程执行。
 * 平台回调内不要再次调用 ATCP。每个原生库使用一份共享 FFT 工作区。 */
typedef struct atcp_instance atcp_instance_t;

#define ATCP_MAX_SEND_BYTES 8192
#define ATCP_ABI_VERSION 1

/* 供跨语言绑定在传递结构体前检查布局。ABI 版本独立于握手协议号。 */
ATCP_API atcp_status_t atcp_check_abi(uint32_t version, size_t config_size, size_t platform_size,
                                      size_t stats_size, size_t diagnostics_size);

/* === 生命周期 === */

/* 仅检查配置，不分配内存。此处及以下接口的 config 为 NULL 时使用默认值。 */
ATCP_API atcp_status_t atcp_config_validate(const atcp_config_t *config);

/* 单次实例分配的精确字节数，不含共享工作区和线程栈。配置无效时返回 0。 */
ATCP_API size_t atcp_memory_required(const atcp_config_t *config);

/* 创建时复制配置和回调表。音频读写、时钟必填，user_data 由调用方持有。
 * config 为 NULL 时使用默认值。配置不合法或分配失败时返回 NULL。 */
ATCP_API atcp_instance_t *atcp_create(const atcp_config_t *config, const atcp_platform_t *platform);

/* 销毁实例，允许 NULL。 */
ATCP_API void atcp_destroy(atcp_instance_t *inst);

/* === 连接管理 === */

/* 发起连接（主动端，执行握手）
 * 非阻塞：调用后通过atcp_tick()推进握手流程 */
ATCP_API atcp_status_t atcp_connect(atcp_instance_t *inst);

/* 等待连接（被动端）
 * 非阻塞：调用后通过atcp_tick()监听握手请求 */
ATCP_API atcp_status_t atcp_accept(atcp_instance_t *inst);

/* 本地立即断开，未确认或未读取的数据会丢弃。对端通过超时发现断开。 */
ATCP_API atcp_status_t atcp_disconnect(atcp_instance_t *inst);

/* === 数据传输 === */

/* 每次复制 1 到 ATCP_MAX_SEND_BYTES 字节，成功仅表示本地已接受。
 * 发送槽占用返回 ATCP_ERR_BUSY，继续 tick 后原样重试。超长返回 ATCP_ERR_BUFFER_FULL。
 * 重连会清空旧会话，跨会话交付需要应用协议确认。 */
ATCP_API atcp_status_t atcp_send(atcp_instance_t *inst, const uint8_t *data, size_t len);

/* 有序字节流，单次可能仅读到部分数据。received 必填，失败时置零。
 * 暂无数据返回 ATCP_ERR_BUFFER_EMPTY。慢读期间继续 tick 以便更新窗口。 */
ATCP_API atcp_status_t atcp_recv(atcp_instance_t *inst, uint8_t *buf, size_t buf_len, size_t *received);

/* === 主循环 === */

/* 定期驱动收发与超时处理。默认配置可从每 10 ms 调用一次开始。
 * 音频设备缓冲、采样率与每次可处理的采样数必须匹配，空闲时仍需调用。 */
ATCP_API atcp_status_t atcp_tick(atcp_instance_t *inst);

/* === 状态查询 === */

/* 获取当前连接状态 */
ATCP_API atcp_state_t atcp_get_state(const atcp_instance_t *inst);

/* 获取统计信息 */
ATCP_API atcp_stats_t atcp_get_stats(const atcp_instance_t *inst);

/* 查询当前协商结果、流控、解码和采样统计，out 必填。 */
ATCP_API atcp_status_t atcp_get_diagnostics(const atcp_instance_t *inst, atcp_diagnostics_t *out);

/* 单次读或写回调的最大 float 数，含全部交错声道。回调允许分次处理。 */
ATCP_API int atcp_get_audio_buf_size(const atcp_instance_t *inst);

/* 重置实例到IDLE状态（不销毁，可重新连接） */
ATCP_API atcp_status_t atcp_reset(atcp_instance_t *inst);

/* 获取链路质量评分(0-100) */
ATCP_API int atcp_get_link_quality(const atcp_instance_t *inst);

#ifdef __cplusplus
}
#endif

#endif /* ATCP_H */
