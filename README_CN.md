# ATCP — Audio Transmission Control Protocol

[![Language](https://img.shields.io/badge/language-C99-blue.svg)]()
[![Build](https://img.shields.io/badge/build-CMake%203.10%2B-green.svg)]()
[![License](https://img.shields.io/badge/license-MIT-lightgrey.svg)](LICENSE)

**中文** | [English](README.md)

ATCP 是一套纯 C99、无第三方依赖的音频数据链路库。PC 和 MCU 通过播放、采集两条音频通道双向传输有序字节流。接入方提供音频读写回调和单调毫秒时钟。没有硬件时，可以用 Windows 仿真器验证完整链路。

```text
PC 播放端  ──►  MCU ADC       PC 调用 atcp_connect()
PC 采集端  ◄──  MCU DAC       MCU 调用 atcp_accept()
```

[集成与配置](lib/USER_GUIDE.md) · [开发指南](lib/DEVELOPER_GUIDE.md) · [协议与实测](docs/PROTOCOL.md)

## 核心能力

- OFDM 数据帧逐帧标明调制方式，支持 QPSK 和 16、64、256、512、1024、2048、4096-QAM。握手和独立 ACK 都使用 QPSK。
- 每帧最多合并 3 个独立的 Reed–Solomon 码字，损坏的码字单独重传。控制帧和短消息会略去已知零填充。
- 8 个接收槽提供流量控制。反向数据可捎带完整 ACK，窗口更新丢失时通过探测恢复。
- 接收端校验训练波形，用两次独立观测估计信噪比并跟踪采样时钟偏差。自适应调制按整帧的符号开销选档，跳过用时相同的更高阶数。
- 当前协议号为 `1`。四步握手交换版本、物理参数、支持与必需功能位、调制能力和会话标识。未知版本或缺少必需功能时拒绝建链。`session_id` 变化后，应用应按新的字节流处理。

## 构建与测试

在仓库根目录运行。工程声明最低 CMake 3.10，以下命令使用支持 `-S`、`--test-dir` 和 `--install` 的较新 CMake。

```sh
cmake -S . -B build -DBUILD_SHARED_LIBS=ON -DBUILD_TESTS=ON -DCMAKE_BUILD_TYPE=Release
cmake --build build --config Release
ctest --test-dir build -C Release --no-tests=error --output-on-failure
cmake --install build --config Release --prefix out/package
```

嵌入式或其他静态构建可使用单独的目录。

```sh
cmake -S . -B out/static -DBUILD_SHARED_LIBS=OFF -DBUILD_TESTS=ON -DCMAKE_BUILD_TYPE=Release
cmake --build out/static --config Release
ctest --test-dir out/static -C Release --no-tests=error --output-on-failure
```

消费工程可以通过 `add_subdirectory` 引用源码，也可以把 `CMAKE_PREFIX_PATH` 指向安装目录后引用安装包。

```cmake
find_package(ATCP CONFIG REQUIRED)
target_link_libraries(my_device PRIVATE ATCP::atcp)
```

静态目标会传递 `ATCP_STATIC`。手动链接静态库时请自行定义。安装包提供 `include/atcp` 下的 `atcp.h`、`types.h`、`config.h`、`platform.h`。其他聚合头仅供源码树内静态调试使用。

## 接入

先将 `atcp_platform_t` 清零并填写音频读写、时钟回调和 `user_data`。`atcp_config_validate` 可在创建前检查配置，`atcp_memory_required` 返回单次分配大小。收发按符号推进，默认单声道实例在 Windows x64 占 32,504 字节，另需共享表、工作区和栈。使用平台内存池时可加 `-DATCP_NO_HEAP=ON` 并提供一对分配与释放回调。见[平台接入与内存预算](lib/USER_GUIDE.md)。

```c
#include <atcp/atcp.h>

atcp_instance_t *open_link(const atcp_platform_t *io, int is_host)
{
    atcp_config_t cfg = atcp_config_default();
    cfg.tx_channels = is_host ? 2 : 1;
    atcp_instance_t *link = atcp_create(&cfg, io);
    if (!link) return NULL;
    atcp_status_t rc = is_host ? atcp_connect(link) : atcp_accept(link);
    if (rc != ATCP_OK) {
        atcp_destroy(link);
        return NULL;
    }
    return link;
}
```

1. 在同一个线程上定期调用 `atcp_tick`，空闲和重连时也要继续。默认 44.1 kHz 配置可从 10 ms 周期开始。音频回调应保持非阻塞，避免重入。
2. 音频回调的计数单位是**每声道采样数**。输出为差分交错 `[x, -x]` 或单声道 `[x]`，输入为单声道基带。允许读写部分采样或返回 0。负数或超过请求长度的返回值会触发 I/O 错误。
3. 连接成功后，每次可提交 1 到 `ATCP_MAX_SEND_BYTES`（8192）字节。遇到 `ATCP_ERR_BUSY`，保留原数据并在后续 tick 重试。成功仅表示已复制到本地。调用 `atcp_recv` 读取有序字节流，直到 `ATCP_ERR_BUFFER_EMPTY`。一次发送可能需要多次接收。
4. 在实例所属线程上用 `atcp_get_stats` 和 `atcp_get_diagnostics` 查询状态，结束后调用 `atcp_destroy`。可运行的回调示例见[公开接口测试](lib/tests/test_public_api.c)。

每个加载的库共享 FFT 表和工作区。建议每份库只运行一个端点，所有调用串行执行。CRC 和会话标识用于检错和拒绝旧帧。需要保密性或身份认证时，应由应用层另行提供。

## 怎样选档

默认使用 512 点 FFT、32 个循环前缀采样、频点 2–200、2 个训练符号、48 个校验字节，从 16-QAM 自适应起步。默认上限为 1024 阶，实验 2048 和 4096 阶需两端提高 `max_qam_order`。要固定该档，同时设置 `qam_order` 为该值并将 `adaptive_modulation` 设为 0。

在按采样率限速的干净回环中，单向发送 32 KiB，每次提交 2048 字节。199 个子载波下，**64 阶约 39.0 kbps，256、512 和 1024 阶均约 49.2 kbps**。使用 204 个子载波时，1024 阶约 55.4 kbps。使用 227 个子载波时，512 阶也能把 3 个码字装进 3 个数据符号。更宽的配置需要相应的模拟通道带宽。上述结果来自仿真，声卡和 MCU 尚待实测。详见[方法与限制](docs/PROTOCOL.md)。

## 仿真器

Windows 上的 .NET 9 WPF 程序在一条仿真线程上驱动两份独立的原生库，用内存 FIFO 传递采样。先构建动态库，再构建解决方案。也可以直接运行批处理。

```powershell
dotnet build simulator/ATCP.Simulator.sln -c Release

simulator\build.bat            # Release（默认）
simulator\build.bat Debug      # Debug 配置
simulator\build.bat lib        # 构建所有已启用的原生目标
simulator\build.bat --pause    # 构建后始终暂停（适用于双击运行）
# build.bat 在 CI 或非交互终端下自动跳过 pause。

$app = "simulator/SimControlCenter/bin/Release/net9.0-windows/SimControlCenter.dll"
dotnet $app                    # 图形界面
dotnet $app --channeltest      # 信道、时钟偏差、PRBS 和解析器
dotnet $app --filetest         # 排队、完整性和中断恢复
dotnet $app --uitest           # 无头 WPF 布局和命令
```

批处理在可运行 CMake 时先增量构建匹配配置的 DLL。若使用其他输出目录，可给 `dotnet build` 传入 `-p:AtcpNativePath=C:\绝对路径\atcp.dll`。构建时会检查路径。

比较速率时勾选“连续采样”。快速回环按电脑运行时间计时。测 2048 字节提交请选择 2040 字节 PRBS 净荷，另有 8 字节帧头。文件模式下，每个方向允许 8 个文件等待发送。接收端校验 SHA-256 通过后才将文件发布到程序旁的 `received/` 目录。断线时正在传输的文件需要重新提交。

## 许可

[MIT](LICENSE)
