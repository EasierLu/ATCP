# ATCP 用户指南

[返回项目](../README_CN.md) · [线路协议和实测](../docs/PROTOCOL.md) · [内部实现](DEVELOPER_GUIDE.md)

## 1. 接入前提

ATCP 把两个方向的音频采样转换成有序字节流。PC 一般负责主动连接，MCU 负责等待连接。每端需要一个独立的播放方向、一个采集方向和单调毫秒时钟。真实音频设备的打开、采样格式转换、缓存和关闭由平台代码负责。库不会切换硬件采样率。

协议号为 `1`。双方必须预先匹配采样率、FFT、循环前缀、子载波、训练个数和种子、RS 校验字节数。握手验证这些参数，并交换起始档位、最高档位、聚合数量、导频间距、功能位和连接 ID。

## 2. 构建和安装

需要 C99 编译器和 CMake。项目最低声明 3.10，示例命令使用较新的 CMake。以下从仓库根目录执行。

```sh
cmake -S . -B build -DBUILD_SHARED_LIBS=ON -DBUILD_TESTS=ON -DCMAKE_BUILD_TYPE=Release
cmake --build build --config Release
ctest --test-dir build -C Release --no-tests=error --output-on-failure
cmake --install build --config Release --prefix out/package
```

静态构建使用另一个目录，改为 `-DBUILD_SHARED_LIBS=OFF`。只发布库时可指定 `-DBUILD_TESTS=OFF`。把消费项目的 `CMAKE_PREFIX_PATH` 指向安装目录，然后链接安装包。

```cmake
find_package(ATCP CONFIG REQUIRED)
target_link_libraries(my_device PRIVATE ATCP::atcp)
```

也可以 `add_subdirectory` 引入仓库根目录并链接同一目标。静态目标自动传递 `ATCP_STATIC`。手动链接静态库时定义该宏，Unix 平台按工具链要求链接数学库。库与应用的目标架构必须一致。Visual Studio 生成器下，若原生库使用 `-A Win32`，消费工程也要在新构建目录用 `-A Win32` 配置。64 位版本双方使用 `-A x64`。DLL 还需能被加载器找到。

发布头为 `atcp/atcp.h`、`atcp/config.h`、`atcp/platform.h`、`atcp/types.h`。应用只需包含首个文件。源码树的其他聚合头依赖内部目录，适用于静态调试。

## 3. 快速上手

在一个线程上创建、驱动、查询并销毁实例。回调同步执行，不能重入协议栈。共享 FFT 表和工作区要求每份原生模块的调用串行执行。一个加载的库建议只服务一个端点。

### 3.1 创建和连接

```c
#include <atcp/atcp.h>

atcp_instance_t *open_endpoint(const atcp_platform_t *io, int host, uint32_t boot_seed)
{
    atcp_config_t cfg = atcp_config_default();
    cfg.tx_channels = host ? 2 : 1;
    cfg.session_seed = boot_seed;
    atcp_instance_t *p = atcp_create(&cfg, io);
    if (!p) return NULL;
    atcp_status_t rc = host ? atcp_connect(p) : atcp_accept(p);
    if (rc != ATCP_OK) {
        atcp_destroy(p);
        return NULL;
    }
    return p;
}
```

先用 `atcp_platform_t io = {0};` 初始化整张表，再设置音频写、音频读、时钟和 `user_data`。`atcp_create` 复制配置和回调表，`user_data` 指向的对象要一直有效。传入 `NULL` 配置会使用全套默认值，包括双声道输出。创建失败返回 `NULL`。可设置 `log` 回调接收状态码和只读 UTF-8 消息，记录创建错误、握手拒绝、连接成功、重连和 I/O 故障。

默认用系统堆分配一次，销毁时释放。使用内存池时同时设置 `allocate` 和 `deallocate`，通过 `user_data` 传入池的上下文。返回的地址须满足 `malloc` 的对齐要求，无需预先清零。分配失败时返回 `NULL`，库不会改用另一分配器。重置、重连和收发均不再次申请内存。构建 MCU 静态库时可加 `-DATCP_NO_HEAP=ON` 去除系统堆引用，此时内存回调必填。

### 3.2 每个调度周期

下面的例子只演示一条会话内的数据泵。调用方维护 `session`，初始为 0。收到 `ATCP_ERR_DISCONNECTED` 后清空应用解析器，依据业务回执决定是否重发，并将 `session` 置零。不要把上一次发送偏移接入新连接。`consume` 需在返回前处理或复制数据。

```c
atcp_status_t drive_endpoint(atcp_instance_t *p, uint32_t *session,
                             const uint8_t *src, size_t size, size_t *submitted,
                             void (*consume)(const uint8_t *, size_t))
{
    atcp_status_t rc = atcp_tick(p);
    atcp_diagnostics_t d;
    if (rc != ATCP_OK) return rc;
    rc = atcp_get_diagnostics(p, &d);
    if (rc != ATCP_OK) return rc;
    if (*session && d.session_id != *session) return ATCP_ERR_DISCONNECTED;
    if (!d.session_id) return ATCP_ERR_NOT_CONNECTED;
    *session = d.session_id;

    if (*submitted < size) {
        size_t n = size - *submitted;
        if (n > ATCP_MAX_SEND_BYTES) n = ATCP_MAX_SEND_BYTES;
        rc = atcp_send(p, src + *submitted, n);
        if (rc == ATCP_OK) *submitted += n;
        else if (rc != ATCP_ERR_BUSY) return rc;
    }

    for (;;) {
        uint8_t buf[256];
        size_t n = 0;
        rc = atcp_recv(p, buf, sizeof(buf), &n);
        if (rc == ATCP_ERR_BUFFER_EMPTY) return ATCP_OK;
        if (rc != ATCP_OK) return rc;
        consume(buf, n);
    }
}
```

- 一次 `tick` 可多次调用读写回调。读回调按采集时钟提供尚未取走的采样，写回调只接受设备可容纳的前缀。短读或短写后本轮停止该方向的回调。默认 44.1 kHz 可从每 10 ms 一次开始。即使未连接、发送忙、暂时无数据或自动重连中，也要继续驱动。`DISCONNECTED` 表示此次自动尝试已结束，可由应用决定何时重新发起。
- 一次成功提交 1–8192 字节。忙时保持原缓冲和偏移，后续周期重试。接收端可以慢读，仍需让协议处理 ACK 和心跳。每次接收的长度取决于当前可交付的连续数据，不保证与发送调用一一对应。
- `submitted == size` 表示所有数据已被本地接收。若需要确认对方已处理、写盘或可断开，应用应返回明确的完成回执。
- 结束时 `atcp_destroy(p)`。可运行的最小平台回调见[公开接口测试](tests/test_public_api.c)，完整双端驱动见[链路夹具](tests/link_fixture.h)。

## 4. API 与会话

| 接口 | 行为 |
|---|---|
| `atcp_check_abi` | 跨语言绑定在首次传递结构体之前，传入 `ATCP_ABI_VERSION` 和配置、回调表、统计、诊断四个结构体的字节数 |
| `atcp_config_validate` | 无分配检查配置，返回 `ATCP_OK` 或 `ATCP_ERR_INVALID_PARAM`。空配置使用默认值 |
| `atcp_memory_required` | 获取本配置单次申请的字节数，空配置使用默认值，无效配置返回 0 |
| `atcp_create / atcp_destroy` | 创建时分配一块实例内存，销毁时归还。销毁允许空指针 |
| `atcp_connect / atcp_accept` | 仅从 IDLE 或 DISCONNECTED 启动，非阻塞。双方各选一个角色 |
| `atcp_tick` | 推进接收、状态、时钟补偿、反馈、重传和发射 |
| `atcp_send / atcp_recv` | 复制本地发送块，读取有序字节流。接收时 `received` 必填，失败置零 |
| `atcp_disconnect` | 本地立即清空窗口和缓存并进入 DISCONNECTED。对端通过超时发现 |
| `atcp_reset` | 清空链路、统计和诊断，保留创建参数，返回 IDLE |
| `atcp_get_state` | 当前状态。被动端被有效的新会话替换时，连续两次查询都可能返回 CONNECTED |
| `atcp_get_stats / atcp_get_diagnostics` | 运行统计、协商结果、错误和资源计数。切换会话时同时检查 `session_id` |
| `atcp_get_audio_buf_size` | 单次读或写回调的最大 float 元素数，包含全部声道。默认 1632。可按设备剩余容量短读写 |
| `atcp_get_link_quality` | 0–100 的启发式评分，综合 SNR、重传和近期失败，仅用于监控 |

```text
IDLE → CONNECTING → CONNECTED
             ↘          ↓
              RECONNECTING → CONNECTING
                     ↓
               DISCONNECTED
```

主动或被动两端都会在握手停滞、长期收不到有效对端帧或重传耗尽时按配置退避。重连保持原角色，重置数据序号、应用暂存和在途音频。主动端单独重启时，被动端收到有效回显后可以直接更换会话。需要跨重启恢复的文件或命令应使用应用传输 ID、已确认偏移和最终回执。

## 5. 配置表

从 [`atcp_config_default()`](include/atcp/config.h) 开始覆盖。配置创建时复制，修改配置对象不会影响已有实例。改变设置时按需重建一端或两端。

| 字段 | 默认值 | 作用和约束 |
|---|---|---|
| `sample_rate` | 44100 | 正整数，Hz，双方设备必须匹配 |
| `n_fft / cp_len` | 512 / 32 | FFT 点数为 2 的幂且 ≤1024。前缀长度 1..`n_fft` |
| `sub_low / sub_high` | 2 / 200 | 含两端，最低为 1，最高小于 `n_fft/2`。支持 17–256 个载波，满长 QPSK 码字最多占 63 个载荷符号 |
| `n_train / train_seed` | 2 / 42 | 1–65535 个重复训练符号，种子 32 位。超长训练仍需满足帧时长限制并调整心跳周期 |
| `rs_nsym` | 48 | 1–208 字节，确保容纳握手。每个码字最多携带 `244 − rs_nsym` 字节正文 |
| `lead_in / lead_out` | 0 / 0 | 非负，每声道采样数。每次握手首个本地帧前、本地最终确认后各发送一次静音。设备需要唤醒时间时再设置 |
| `amplitude` | 0.85 | 有限值，范围 (0,1]。IFFT 波形的线性倍数，实际峰值还取决于数据和设备增益 |
| `tx_channels` | 2 | 2 表示差分交错，1 表示单声道。两端可不同 |
| `qam_order` | 16 | 起始或固定阶数，支持 4、16、64、256、512、1024、2048、4096。起始值取双方较小值 |
| `max_qam_order` | 1024 | 收发能力上限，须为支持的阶数且不小于起始值，双方取较小值 |
| `max_codewords` | 3 | 1–3，双方取较小值。实际数量还受最长帧、窗口和本次提交的剩余量限制 |
| `adaptive_modulation` | 1 | 非零启用。固定档测试在两端都设为 0 并设置相同起始阶数 |
| `snr_margin_db` | 3.0 | 选档余量，须有限。增大使升档更保守 |
| `window_size` | 4 | 本地频域平滑 0–256。0 或 1 关闭，偶数升到下一奇数并按有效载波数封顶 |
| `pilot_interval` | 10 | 0–256，双方取较小值。0 关闭，实际导频数受空余子载波限制 |
| `ack_timeout_ms` | 500 | 正数，基础重传期限。实际期限还考虑帧时长和 RTT |
| `max_ack_miss` | 3 | 自适应发送连续超时达到门限后以 QPSK 重传，0 关闭 |
| `ack_repeat` | 2 | 重复块、满窗重新开放时的 ACK 总次数上限 0–16。0 或 1 都只发一次 |
| `heartbeat_interval_ms / heartbeat_timeout_ms` | 3000 / 10000 | 均为正数。超时应大于对端发送间隔，并留出最长物理帧和驱动排队时间 |
| `reconnect_max_attempts / reconnect_backoff_ms` | 5 / 2000 | 非负。0 次关闭自动重连。退避按尝试次数翻倍，最多 8000 ms |
| `session_seed` | 0 | 每次开机可换不同值，降低会话标识重复概率 |
| `supported_features / required_features` | 1 / 0 | 本端支持与必需功能位，必需位必须在本端支持集合内。现有位 0 为 `ATCP_FEATURE_PIGGYBACK_ACK` |

建议先用默认参数验证双工。需要验证宽带时，两端设置 `sub_high=205` 得 204 个载波。扩展到 `sub_high=228` 得 227 个载波。固定 2048 或 4096 阶必须同时提高 `max_qam_order`，建议限于实验。详见[速率比较](../docs/PROTOCOL.md)。

## 6. 平台回调

| 回调 | 契约 |
|---|---|
| `audio_write(samples, n, channels, user)` | 输入含 `n × channels` 个交错 float。双声道为 `[x0, −x0, x1, −x1, …]`，单声道为 `[x0, x1, …]`。返回实际接受的前缀长度，每声道计数 |
| `audio_read(samples, n, channels, user)` | 始终请求 1 声道，写入有限的基带 float。差分采集先由平台还原 `(L−R)/2`。左右直接求和会抵消信号 |
| `get_time_ms(user)` | 单调 `uint32_t` 毫秒计数器，允许自然回绕。不要用会被校时的日历时钟 |
| `allocate(bytes, user)`、`deallocate(ptr, user)` | 同时设置或同时留空。使用 `ATCP_NO_HEAP` 时由平台分配并归还整块内存 |
| `log(status, message, user)` | 可选，接收低频事件。握手成功为 `ATCP_OK`，拒绝和故障给出错误码。不要在回调中阻塞或再次调用本库 |

音频回调返回 0 表示暂时没有空间或没有输入。负数、超过请求长度的返回值或非有限输入触发 `ATCP_ERR_IO`。回调结束后不得保留传入指针。DMA 或声卡线程可操作独立的采样队列，协议栈线程通过非阻塞回调交换数据。设备消耗时间要跟得上平均采样速率，避免长时间把整帧排在驱动队列中。

## 7. 诊断与错误处理

- `ATCP_OK` 为 0。`ATCP_ERR_BUSY` 表示当前无法提交或重复启动连接。`ATCP_ERR_BUFFER_FULL` 需要缩短提交。`ATCP_ERR_BUFFER_EMPTY` 表示本轮接收完成。`ATCP_ERR_NOT_CONNECTED` 需要先检查连接状态。
- `ATCP_ERR_INVALID_PARAM` 检查空指针、长度和绑定布局。`ATCP_ERR_IO` 检查回调。`ATCP_ERR_TIMEOUT` 检查重试次数、双向音频和任务调度。握手失败可通过 `last_error` 区分 `ATCP_ERR_QUALITY_LOW` 和 `ATCP_ERR_PROFILE`。完整枚举见 [types.h](include/atcp/types.h)。
- `frames_sent / frames_received` 统计新数据码字。`retransmit_count` 单列。`data_bursts / control_bursts` 计完整写出的物理帧，`data_samples / control_samples` 计实际写出的每声道采样。计数器可跨会话累积，`atcp_reset` 清零。
- `throughput_bps` 按当前连接开始后应用实际读出的字节和时长计算。`qam_order_current` 为本端发送档，`last_data_order` 为最近实际调制的阶数。`tx_credit` 是发送窗口允许的新码字数，`atcp_send` 是否能复制一批新数据仍看其返回值。
- `sync_failures` 表示训练匹配后信令不可用。`data_failures / control_failures / handshake_failures` 分别计可辨识的解码失败。`session_drops` 包括通过 RS 后数据或控制 CRC 校验失败，无法单独判定旧会话。`clock_offset_ppm` 的正负按本端接收采样步进定义。
- `max_tx_wait_ms` 是从应用提交至开始调制的最长等待，`max_ack_wait_ms` 从 ACK 请求至编码。二者均不包括后续完整输出或对端返回所需时间。

## 8. 真机和仿真

按目标构建查询内存需求。默认配置在 Windows x64 上测得单声道实例 32,504 字节，双声道 34,680 字节。MSVC Win32 构建分别为 32,456 和 34,632 字节。`instance_bytes` 和 `atcp_memory_required` 都只计实例及其缓冲，另需预算共享 FFT、静态表、调用栈、分配器与用户音频队列。板端预算详见[开发指南](DEVELOPER_GUIDE.md)。

Windows 上先构建动态库，再按 [README 的仿真器说明](../README_CN.md#仿真器)启动。比较速率时在「连接设置」勾选「使用连续采样」。可在同一会话双向发文件、发文本和切换 PRBS 背景流量。按 `Ctrl+2` 和 `Ctrl+3` 分别打开链路监控和频谱窗口。

光看本地提交量无法确认交付。仿真器使用同进程的接收端反馈，校验 SHA-256 并保存后才显示「已校验」。中断时清理临时文件，正在传输的文件需要重新提交。真实设备需要应用层自行设计接收确认。文件校验与线路 CRC 用于完整性检查，身份验证与保密性由上层提供。
