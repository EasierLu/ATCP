# ATCP 开发者指南

[用户指南](USER_GUIDE.md) · [协议布局与基准](../docs/PROTOCOL.md)

## 1. 项目概览

ATCP 第一版通过两条音频通道在 PC 与 MCU 之间提供有序字节流。核心是 C99 库，依赖标准 C 运行库和数学库。Windows 仿真器作为独立消费者，通过真实 DLL 和内存采样队列验证双端行为。

## 2. 目录结构

| 路径 | 职责 |
|---|---|
| [include/atcp/atcp.h](include/atcp/atcp.h) | 公开 API，依赖同目录的配置、类型和平台回调头 |
| [src/atcp.c](src/atcp.c) | 实例、音频缓存、调度、反馈、跨层调用和生命周期 |
| [src/common](src/common) | FFT、复数运算、PRNG、环形缓冲工具 |
| [src/physical](src/physical) | 声道转换、AGC、频偏与采样时钟补偿 |
| [src/modulation](src/modulation) | OFDM、QAM、训练、同步、信道估计、信令、位流和导频 |
| [src/coding](src/coding) | CRC32、GF(256)、RS 编解码 |
| [src/link](src/link) | 握手、帧布局、选档、ARQ、ACK 和心跳 |
| [tests](tests) | 模块测试、公开 API 消费者、双端信道及长测 |
| [SimCommon](../simulator/SimCommon) | 原生绑定、双端驱动、信道、PRBS、文件 |
| [SimControlCenter](../simulator/SimControlCenter) | WPF、指标快照、扫描、无头检查 |

## 3. 架构设计

### 3.1 五层协议栈

```text
用户调用 → API (atcp.c)
             ├─ Link        协商、序号、流量控制、可靠性
             ├─ Coding      独立码字、检错和纠错
             ├─ Modulation  训练、信令、QAM 和 OFDM
             └─ Physical    差分基带、增益和时钟
                  Common    共享基础算法
```

### 3.2 层间依赖规则

- 上层可调用下层，依赖方向为 Link → Coding → Modulation → Physical。Common 位于最底层，不调用其他业务层。
- 只有 `src/atcp.c` 编排跨层流程。握手、帧规划、速率选择等纯规则保留在 Link，调制只接收已经选定的参数。下层不持有 `atcp_instance_t`。
- C# 端只绑定公开 C 函数。内部结构、源码调试用聚合头和静态测试入口不进入安装接口。

### 3.3 实例和状态

`atcp_config_validate`、`atcp_memory_required` 和 `atcp_create` 共用一套配置检查与内存布局。实例、输入队列、输出符号、同步器延迟线和训练波形一次分配。`atcp_destroy` 经配对的释放函数归还整块内存。单个实例只能由同一线程串行使用，回调不可重入。C 测试夹具顺序驱动两个端点，WPF 仿真器另外隔离两份模块的全局数据。

`inst_reset_link_state` 清空在途波形、ARQ、ACK、半帧、当前业务暂存和估算器。普通重连保留累计指标，显式 `atcp_reset` 清零全部统计。记住运行时的 `session_id`，即使连续两次状态均为 CONNECTED，也要处理会话被替换的情况。

## 4. 数据流

### 4.1 发送

1. `atcp_send` 复制一次提交。发送槽尚未完全切分时返回忙。
2. `inst_prepare_data` 按可用窗口、最大帧长和待发字节决定合并几个码字。仅在双方协商了捎带 ACK 且剩余容量允许时添加前缀。各槽只保存原数据和末块标志。
3. 每个码字生成帧头，计算带会话标识的 CRC 并独立 RS 编码。短帧删除已知填充，再按序连接、加扰。`inst_queue_burst` 固定这一帧的码字、阶数与导频。`inst_render_symbol` 每次生成一个训练、信令或载荷符号，差分输出从尾向前原地扩展。
4. `inst_transmit` 先写完上次余量，每轮最多发完三个物理帧，至多调用 128 次写回调。回调部分接收时记录偏移，最后一个采样被接受后启动相应重传计时。回调复用缓冲时务必先复制数据。

### 4.2 接收

1. 直接读入[环形队列](src/common/ring_buffer.c)的连续区，每轮至多 128 次读回调且总量不超过最长帧。同步器用滑动循环前缀相关定位候选，再匹配训练波形。搜索不中时只留最后一个符号和相关状态。同步后跳过较早的重复训练，最多保存两份训练和一份信令。跨队尾的符号借用同步器延迟线拼接。
2. `inst_read_signal` 估计训练信道，用该估计对重复信令位加权投票。按协议检查信令，再重建信令作为第二次观测。相位斜率用于时钟跟踪，两次对齐后的差异估计噪声。
3. `inst_read_symbol` 按符号均衡、补偿相位、跟踪剩余导频误差，恢复压紧位流并解扰。`inst_process_words` 对每个码字分别纠错和检验。一个码字损坏不妨碍其他码字进入接收窗口。
4. 通过校验后分别处理握手、ACK、窗口探测、速率反馈和数据。应用暂存区腾空时搬入有序前缀，必要时回复新窗口。`atcp_recv` 可分多次交付同一批数据。

### 4.3 tick 调度

连接中按当前握手状态答复或重试。已连接时先接收，再判断心跳、刷新统计和确定速率反馈，最后发送。待发 ACK 有延迟上限，数据繁忙时可捎带。空窗口探测、心跳、超时重传和新数据均经过同一发射缓冲。重连退避期间保持调用 `atcp_tick`，不要并行调用 `atcp_connect`。

## 5. 模块边界

### 5.1 Common

[FFT](src/common/fft.c) 支持 2–1024 点的二次幂长度。FFT 原地计算，IFFT 归一化。首次变换用双精度递推生成旋转因子，每 64 步重新定位。各点数按步长共用此表，切换点数无需重新分配。训练、信令与数据加扰按帧确定性复位 [PRNG](src/common/prng.c)，修改种子或输出次序会改变线路格式。

### 5.2 Physical

[差分映射](src/physical/diff_signal.c) 使用 `[x, −x]` 和 `(L−R)/2`。[AGC](src/physical/agc.c) 在训练期间跟踪峰值，单帧内使用一致增益。[SFO](src/physical/sfo.c) 以子载波相位斜率估计采样率差，并对高阶或高信噪比数据进一步处理 FFT 窗内的采样偏差。超过 400 ppm 的估计会被拒绝。这个判定上限不能当作已验证容差。独立的 [CFO](src/physical/cfo.c) 接口有单测，主接收路径使用基带采样时钟补偿。

### 5.3 Modulation

[OFDM](src/modulation/ofdm.c) 仅使用正频率有效子载波与共轭镜像，复数工作区固定为 1024 点。`atcp_ofdm_bins` 暴露有效正频点和镜像区，供发送映射、接收判决和参考符号复用。每次解调后才可填写参考序列，下次变换前须保存需要保留的信道估计。频域估计数组最多 256 个载波。同步后 FFT 窗最多提前 4 个采样，受 CP 长度约束。窄带时增加斜率估计的时间平滑。

[QAM 表](src/modulation/qam.c) 是代码、阶数、位宽、两轴电平数和归一化系数的唯一来源。接收端按轴直接判决。[burst.c](src/modulation/burst.c) 处理信令、压紧位流和可选导频。奇数位宽须覆盖字节边界和尾部补零。

### 5.4 Coding

[Reed–Solomon](src/coding/reed_solomon.c) 以 255 字节为母码。缩短码字时保留长度字节及所有校验字节，接收恢复已知零后计算伴随式。纠错后重新验证伴随式和长度。GF 表仅初始化一次，CRC32 表单独初始化。[参考测试](tests/test_rs.c) 用独立的标量多项式计算核对输出，并覆盖从 1 到 253 个校验字节。链路还有 36 字节握手正文，实际配置上限为 208。

### 5.5 Link

[握手](src/link/handshake.c) 负责大端序编解码、能力校验、重试和换会话状态机。[帧规划](src/link/frame.c) 统一推导每个码字长度、物理符号数、可用导频和等速选档。[ARQ](src/link/arq.c) 用 8 位图管理 8 个接收槽，发送侧分别维护已确认序号和对端窗口左边界。拥塞窗口缩小时仍扫描所有在途块。超时采用未重传码字的 RTT 估计。所有序号、毫秒差值按无符号回绕处理。

协议号、能力交集与必需位、四步握手、承载格式和调制代码详见[协议规范](../docs/PROTOCOL.md)。

## 6. 构建系统

### 6.1 CMake 选项

根目录负责设置 C99、MSVC 源码编码、`BUILD_SHARED_LIBS` 和 `BUILD_TESTS`。两项默认开启。测试开启时可增加 `-DATCP_EXTENDED_TESTS=ON`。关闭测试可只编译产品库。`-DATCP_NO_HEAP=ON` 移除系统堆调用，必须提供成对的平台内存回调。该选项会随安装目标传递。

### 6.2 源文件收集

[lib/CMakeLists.txt](CMakeLists.txt) 通过 `GLOB_RECURSE` 收集 `src/*.c`。新增、移动或删除源文件后要重新运行 CMake 配置步骤。测试源文件要显式加入 [tests/CMakeLists.txt](tests/CMakeLists.txt)。

### 6.3 安装与绑定

`ATCP::atcp` 同时用于源码树与安装包。共享构建时只导出带 `ATCP_API` 的公开函数，另建 `atcp_static` 供内部测试使用。静态构建复用产品目标并传递 `ATCP_STATIC`。发布目录只有统一接口和三个依赖头。安装示例见[用户指南](USER_GUIDE.md)。

## 7. 测试

从仓库根目录执行。重新配置后检查测试数量与退出码。

```sh
cmake -S . -B build -DBUILD_SHARED_LIBS=ON -DBUILD_TESTS=ON -DCMAKE_BUILD_TYPE=Release
cmake --build build --config Release
ctest --test-dir build -C Release --no-tests=error --output-on-failure
```

| 组 | 默认 CTest 名称 |
|---|---|
| 数学与物理 | `test_fft`、`test_ring_buffer`、`test_agc`、`test_diff_signal`、`test_cfo`、`test_sfo` |
| 调制与编码 | `test_qam`、`test_ofdm`、`test_frame_sync`、`test_burst`、`test_rs`、`test_crc` |
| 链路 | `test_handshake`、`test_arq`、`test_arq_enhanced`、`test_heartbeat`、`test_adaptive_rate` |
| 集成 | `test_loopback`、`test_reconnect`、`test_link_robustness`、`test_streaming`、`test_profiles` |
| 安装接口 | `test_public_api`，只引用 `atcp/atcp.h`，直接链接产品库 |

扩展测试的 `extended` 标签包含 `test_streaming_matrix`、`test_profiles_matrix`、`test_profiles_wide`、`test_profiles_analog`、`test_profiles_soak`。检查完整数据、单向进度、重传和重连。具体参数和 CSV 命令见[复现说明](../docs/PROTOCOL.md)。链路回归的 `tp` 模式按发射采样时间统计，不能直接与限速回环的建链后计时结果混用。

新增模块测试时直接调用生产实现。对于线格式，可用固定字节向量或独立参考算法。需要双端链路时复用 [link_fixture.h](tests/link_fixture.h)，保留随机种子、时钟、分块、逐字节比较和失败退出码。

## 8. 开发规范

C99，4 空格缩进，函数和类型以 `atcp_` 开头，宏和常量以 `ATCP_` 开头。公开头支持 C++ 引用。检查参数、乘加溢出、分配结果和回调返回的实际长度。接口使用 `atcp_status_t`，成功为 `ATCP_OK`，错误为负值。保留造成失败的原因，遇到暂时的缓冲压力要保留尚未消费的数据。

音频热路径优先复用缓冲。任何新增候选缓存都应纳入 MCU 内存预算。应用、模拟器和核心都要避免跨会话保留半条消息。

## 9. 扩展指南

### 9.1 协议和功能

保持握手首字节的版本位置，版本固定在 `ATCP_PROTOCOL_VERSION`。当前只接受 1，不能根据超时猜测版本。新增可选功能时更新 `ATCP_SUPPORTED_FEATURES` 和 C# 能力声明，基于协商交集判断能否使用。测试双方都支持、只有一方支持、缺少必需位、未知可选位和握手期间能力变更。

### 9.2 新调制阶数或帧类型

现有 DATA 信令的三位阶数代码已全部用完。新增第九档需要先设计可区分的信令格式。不要重排现有表项。增加调制时同时检查归一化、星座边界、跨字节映射、速率决策与整帧符号成本。扩大码字数要核对 ARQ 槽位、最大物理帧、缓冲区和超时。

增加控制帧时处理帧类型、合法标志、载荷长度、会话 CRC、调度优先级和重复帧。独立短控制正文最多 3 字节。超出此范围要定义新的承载规则。

### 9.3 C 接口、FFT 和平台移植

修改公开结构字段、枚举值、函数签名或调用约定时同步 C# 绑定。破坏二进制布局时更新 `ATCP_ABI_VERSION`。`atcp_check_abi` 能发现版本和结构大小差异，相同大小的字段错位仍需通过语义测试发现。

更换 FFT 后端时保留正反变换符号、IFFT 归一化和实信号镜像布局。为新平台实现非阻塞音频回调和自然回绕的单调毫秒时钟。验证目标工具链的整数宽度、浮点类型、内存对齐、数学库、分配器及 DMA 行为。

## 10. MCU 资源核算

默认最长帧为 `(2 + 1 + 6) × 544 = 4896` 个每声道采样。收发按符号推进。实例占用 `sizeof(atcp_instance_t) + (5 + tx_channels) × (n_fft + cp_len) × sizeof(float)`，五个符号分别用于单声道输入队列的三个位置、同步延迟线、已知训练波形。输出每声道占一个符号。增加训练次数或改变调制阶数不增加实例大小。

| Windows x64 参考 | 字节或说明 |
|---|---:|
| 单声道实例总分配 | 32,504 |
| 双声道实例总分配 | 34,680 |
| 每份原生模块的 OFDM 复数工作区 | 8,192 |
| 各 FFT 点数共享的旋转因子 | 4,096 |
| GF 表及 CRC 表 | 768 + 1024 |
| GCC 15.2 Release 的独立函数栈帧 | `inst_process_input` 576、`inst_prepare_output` 1072、`atcp_rs_decode_short` 1776 |

实例用量来自 `atcp_memory_required`，由 `atcp_get_diagnostics` 再次核对。MSVC Win32 无系统堆构建的单、双声道实例分别为 32,456 和 34,632 字节。以上是开发机结果，移植时用本机编译的查询函数确认。栈帧来自 `-fstack-usage`，会受优化、内联和编译器影响。预算还需包括调用链叠加、其他静态数据、分配器、设备缓冲、任务和中断栈。上板必须用实际链接映射和栈水位确认。

## 11. 仿真器架构

- [AtcpLib](../simulator/SimCommon/AtcpLib.cs) 用 `NativeLibrary` 解析导出，先校验 ABI。[AtcpNative](../simulator/SimCommon/AtcpNative.cs) 定义委托、结构和枚举。`InMemoryAudioTransport` 持有回调委托，用 `AllocHGlobal` 和 `FreeHGlobal` 管理原生实例。上位机加载 `atcp.dll`，下位机加载同内容的独立副本 `atcp2.dll`。
- [LoopbackSimulator](../simulator/SimCommon/LoopbackSimulator.cs) 在一条仿真线程依次创建、驱动、销毁两个端点。上位机双声道差分输出，下位机单声道输出。GUI 读取快照。仿真器将心跳间隔和超时分别限制到最多 1 秒和 4 秒，退避从 500 ms 开始。
- [InMemoryChannel](../simulator/SimCommon/InMemoryChannel.cs) 每方向有独立 FIFO 和信道模型。快速模式采用电脑运行时间，连续模式按虚拟时钟给每端分配采样预算，空闲补零。下位机可设 ±200 ppm 内的固定偏差。时钟重采样后可加入 ADC 量化并统计削波。
- [ChannelModel](../simulator/SimCommon/ChannelModel.cs) 管理过采样、AGC、增益、软饱和、偏置、衰落、多径、抖动与噪声。C# 的噪声功率跟踪和 C 夹具的逐块加噪方法不同。
- [RoleEngine](../simulator/SimCommon/RoleEngine.cs) 每轮先收后发，优先处理回显和手动文本，其次是文件分块，空闲时产生后台流量。返回忙时保留同一记录，成功提交后才推进计数。`SetTraffic` 在下一对 tick 前同时切换两端的后台流量与 PRBS 长度，已提交记录仍可正常接收。
- [SimFrame](../simulator/SimCommon/SimFrame.cs) 从有序字节流重组记录，处理拆分和合并。沿用 PRBS 的 8 字节头，依次为两个 ASCII 字节、4 字节小端 ID 和 2 字节小端净荷长度。`PR` 为 PRBS，`TX` / `TE` 为 UTF-8 文本及回显（各至多 1024 字节），`FD` 为文件分块，`FC` 以空净荷取消同 ID 文件。仿真两端须使用匹配的记录封装。原生 C API 和线路协议 v1 保持不变。
- [文件封装](../simulator/SimCommon/FileTransfer.cs) 为 `AFT1`、4 字节内容长度、2 字节文件名字节数、32 字节 SHA-256、UTF-8 文件名和正文。内层长度均为大端。文件名至多 1024 字节，单文件上限 `2³²−1` 字节。磁盘文件分段计算摘要和读写，单次提交至多 2040 字节文件流加 8 字节记录头。接收先写临时文件，校验通过后再改名，已有同名文件保留。
- [SimulatorOutbox](../simulator/SimCommon/SimulatorOutbox.cs) 每方向限制 8 个等待文件、16 MiB 排队内存快照和 16 条待发文本。`TransferTicket` 跟踪摘要、本地提交、对端接收和保存路径。文件内容走 ATCP，两端在仿真线程内按 ID 反馈进度和落盘结果。已部分提交的文件等待对端处理取消记录后才结束。会话变化中断在途文件并保留待发项，停止仿真取消队列。
- [主窗口](../simulator/SimControlCenter/MainWindow.xaml.cs) 和[独立监控窗口](../simulator/SimControlCenter/InspectorWindow.xaml.cs) 共用一个 [MainViewModel](../simulator/SimControlCenter/MainViewModel.cs) 和一个 250 ms 刷新定时器。可见的频谱视图共用每方向一次 1024 点 FFT，各自保存冻结帧。最小化主窗口不影响独立窗口。任何窗口都不直接驱动原生实例。
- [SNR 扫描](../simulator/SimControlCenter/MainViewModel.Sweep.cs) 自动预热 PRBS，按整段驻留时间计算下行吞吐，发送方向提供重传和档位，接收方向提供交付量和 PRBS 误码。净荷吞吐按窗口内收到的正文字节计算，交付 BER 按完成校验的帧计算，无可校验位时显示横线。CSV 携带时基、采样率、子载波、偏差和 ADC 设置。首个测点完成后才替换旧结果，退出时恢复原流量和信道参数。

Windows 使用 .NET 9 SDK。先构建对应配置的 DLL，然后从仓库根目录执行以下命令。

```powershell
dotnet build simulator/ATCP.Simulator.sln -c Release
$app = "simulator/SimControlCenter/bin/Release/net9.0-windows/SimControlCenter.dll"
foreach ($test in "--channeltest", "--livetest", "--filetest", "--uitest", "--selftest", "--diagtest") {
    dotnet $app $test
    if ($LASTEXITCODE -ne 0) { throw $test }
}
```

可用 `simulator\build.bat` 增量构建。其他 DLL 目录可用 `-p:AtcpNativePath=绝对路径`。默认输出被运行中的 GUI 占用时，可给 `dotnet build` 加 `--artifacts-path out/sim-check`，然后使用 `out/sim-check/bin/SimControlCenter/release/SimControlCenter.dll`。

仿真测试在应用目录生成日志。[混合业务回归](../simulator/SimControlCenter/SelfTest.Live.cs)覆盖运行时切换、暂停、取消和失败隔离。[WPF 回归](../simulator/SimControlCenter/SelfTest.Ui.cs)覆盖多窗口生命周期、窄窗布局、拖放数据、传输、重连、扫描取消及 CSV。`dotnet $app --uitest --capture` 额外将实际界面渲染到程序旁的 `ui-preview/`。系统文件对话框、物理屏幕摆放和真实音频设备需单独验证。

## 12. 已知限制

- 只有一种线路协议，物理参数须预先匹配。解不出握手的设备可能只表现为超时。
- `ATCP_MAX_SEND_BYTES` 为 8192，接收提供字节流。慢读可以通过流控暂停，长时间停止 tick 会导致对端超时。
- 线路层不提供保密、身份认证、跨会话恰好一次交付或文件续传。仿真器分别显示本地提交和对端接收。未开始的文件在重连时保持排队，中断的当前文件需要重新提交。
- 时钟偏差、噪声、采样位深与吞吐结果来自软件。高阶 QAM 对实际模拟带宽、串扰、失真与处理余量的要求需要真机确认。
