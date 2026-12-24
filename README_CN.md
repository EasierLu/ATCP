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
dotnet $app --livetest         # 同会话混合业务、暂停、取消和失败隔离
dotnet $app --uitest           # WPF 多窗口、收发与扫描。加 --capture 生成界面预览
dotnet $app --selftest         # PRBS 和白噪声扫描
dotnet $app --diagtest         # 长时间双向压测、多径文件传输和断线重连
```

批处理在可运行 CMake 时先增量构建匹配配置的 DLL。若使用其他输出目录，可给 `dotnet build` 传入 `-p:AtcpNativePath=C:\绝对路径\atcp.dll`。构建时会检查路径。

### 边收发边看链路

1. 把文件拖到「收发工作台」的 **PC → MCU** 或 **MCU → PC** 区域，或点击「选择文件」多选。未启动时自动建链，运行中可随时追加。下方可选方向发文本，按 Enter 查看对端回显。
2. 点「链路监控」或「信道与频谱」旁的 **↗** 分别打开独立窗口。两个窗口可同时置顶、单独冻结图表。最小化主窗口后仍会刷新，关闭主窗口时一起退出。频谱窗口勾选「信道参数」后可直接调节同一条链路。
3. 顶部「后台流量」可在线切换手动收发、每秒回显、下行 PRBS 和双向压测。手动文本和文件优先。每个方向最多排队 8 个文件。进度条浅色表示本地提交，深色表示对端实际接收。接收端校验 SHA-256 并落盘后才显示「已校验」。

默认接收目录是程序旁的 `received/`，没有在途任务时可更改。同名文件另存为编号副本。清除记录保留磁盘文件。链路重连后，未开始的任务继续排队，已中断的文件可点「重试」从头重发。停止仿真会取消队列。

| 主窗口快捷键 | 操作 |
| --- | --- |
| `Ctrl+O` / `Ctrl+Shift+O` | 选择下行 / 上行文件 |
| `Ctrl+1` | 从任一窗口回到收发工作台 |
| `Ctrl+2` / `Ctrl+3` | 从任一窗口打开或找回链路监控 / 信道与频谱独立窗口 |
| `F5` / `Shift+F5` | 启动 / 停止仿真 |
| `Ctrl+L` | 展开或收起日志，可筛选、复制和清空 |

### 比较性能

在「连接设置」中勾选「使用连续采样」，可按虚拟采样时钟比较速率。快速回环按电脑运行时间计时。采样率、调制等创建参数在运行中可先修改，点击「应用并重连」后生效。信道损伤和 ADC 可实时调整。

「性能测试」支持直接开始扫描。扫描时暂停手动业务和信道编辑，预热时暂时关闭白噪声。扫描使用下行 PRBS，已在双向压测时保留双向负载，结果都取下行。测 2048 字节提交请选择 2040 字节净荷，另有 8 字节帧头。完成或取消后恢复原流量与信道设置，保留完整测点供导出 CSV。

## 许可

[MIT](LICENSE)
