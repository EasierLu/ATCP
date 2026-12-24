# 物理层 + 链路层单元测试补齐 — 设计文档

日期：2026-08-11
状态：已批准（用户确认设计与高覆盖/允许修复两项决策）
流程：Superpowers brainstorming → writing-plans → TDD 执行

## 1. 背景与目标

ATCP 核心库 51 个 C 源文件中，物理层 `agc`、`cfo`、`sfo`、`diff_signal` 与链路层
`heartbeat`、`handshake` 六个模块没有任何单元测试（现有 12 个测试覆盖 fft/qam/ofdm/
rs/crc/frame_sync/arq/loopback/reconnect/adaptive_rate/link_robustness）。这些模块位于
AGENTS.md 标记的高风险区。本任务为这 6 个模块补齐高覆盖单元测试，采用 TDD 流程，
测试暴露的实现缺陷允许顺手修复。

## 2. 文件组织

在 `lib/tests/` 新增 6 个测试文件，遵循现有约定（纯 C99、`TEST_ASSERT`/`TEST_SUMMARY`
宏、链接 `atcp_static`、直接包含内部头文件），并注册进
`lib/tests/CMakeLists.txt` 的 `TEST_SOURCES` 列表：

| 测试文件 | 被测模块 |
|---|---|
| `test_agc.c` | `lib/src/physical/agc.c` |
| `test_cfo.c` | `lib/src/physical/cfo.c` |
| `test_sfo.c` | `lib/src/physical/sfo.c` |
| `test_diff_signal.c` | `lib/src/physical/diff_signal.c` |
| `test_heartbeat.c` | `lib/src/link/heartbeat.c` |
| `test_handshake.c` | `lib/src/link/handshake.c` |

## 3. 各模块覆盖设计（高覆盖）

### 3.1 AGC
- 增益收敛：输入幅度远小于/远大于目标幅度时，经足够多采样后输出幅度收敛到目标附近。
- attack/release 不对称性：幅度突增时增益快速下降（attack），幅度回落时增益缓慢恢复（release）。
- `atcp_agc_reset` 恢复初始状态；`atcp_agc_get_gain` 返回当前增益。
- 错误分支：NULL 指针、`n <= 0` 返回 `ATCP_ERR_INVALID_PARAM`（以实现实际行为为准，
  若实现未校验则视为缺陷并修复）。

### 3.2 CFO
- `atcp_cfo_estimate_frac`（Moose 算法）：构造一个 OFDM 符号（CP + 数据），对整体乘以
  已知相位旋转 `exp(j·2π·ε·n/N)` 注入小数频偏 ε，验证估计值误差在容限内（如 |err| < 0.02）。
  注意接口为实数采样，按实现的实信号语义构造（先读实现再定构造方式）。
- `atcp_cfo_estimate_int`：构造两个频域训练符号，按整数子载波偏移移位，验证恢复的偏移量。
- `atcp_cfo_compensate`：注入已知 Δf 的余弦相位旋转后补偿，验证信号恢复。
- `atcp_cfo_to_hz`：公式换算验证。
- 错误分支：NULL/非法长度。

### 3.3 SFO
- `atcp_sfo_estimate`：注入与符号索引成线性关系的相位漂移，验证 ppm 估计值接近理论值。
- `atcp_sfo_compensate`：对频域数据补偿后与原值回环一致（先估后补）。
- 退化输入：`n_pilots <= 1` 等边界行为（以实现语义为准）。
- 错误分支：NULL。

### 3.4 diff_signal
- `atcp_diff_encode`：left = +signal、right = -signal 逐点验证。
- encode → decode 往返恒等；交错格式 encode/decode 往返恒等。
- 共模噪声抑制：左右声道叠加相同噪声后 decode，输出与原信号一致。
- 错误分支：NULL、n <= 0。

### 3.5 heartbeat
- 时间推进模拟（纯逻辑、无真实时钟）：
  - `need_send` 在 `interval_ms` 到达时触发；RX 刷新 `last_rx_time_ms`。
  - `is_timeout` 在超过 `timeout_ms` 未收到帧时为真，收到帧后复位。
  - `need_probe` 在 timeout 的 70% 附近触发，且 `probe_sent` 后不重复触发。
  - `set_active` 切换 active/idle 间隔，`need_send` 周期随之变化。
  - miss_count 语义（`get_miss_count`）。
  - uint32 时间回绕场景（如当前时间接近 0xFFFFFFFF 后回绕）。
- 错误分支：NULL。

### 3.6 handshake
- 双实例（发起方 A / 响应方 B，不同 local_caps）消息对驱完整状态机：
  IDLE → PHASE1 → PHASE2 → PHASE3_TESTING → report_quality → PHASE3_DONE →
  PHASE4 → CONNECTED；验证每一步状态迁移与 `msg_out_len`。
- 协商规则验证：普通参数取双方 min，`rs_nsym` 取 max；CONNECTED 后
  `atcp_handshake_get_config` 输出与协商结果一致。
- 拒绝分支：`msg_in_len < 14`、NULL 参数返回 `ATCP_ERR_INVALID_PARAM`。
- `report_quality` 三分支：优（ber<1e-4 且 loss<=0）→ DONE；良（ber<1e-2 且 loss<0.05）
  → DONE；差 → 触发降级。
- 降级链：256→64→16→4（QPSK）→ 增大 rs_nsym（+16，上限 128）→ 返回 FALSE。
- 超过 `max_retries`（3）后 `report_quality` 返回 `ATCP_ERR_HANDSHAKE_FAIL` 且状态 FAILED。
- 未 CONNECTED 时 `get_config` 返回 `ATCP_ERR_NOT_CONNECTED`。
- 非法状态下的 process/report_quality 返回错误。

## 4. TDD 流程（test-driven-development skill）

现有实现已存在，采用表征测试（characterization test）变体：

1. 每模块：先读实现源码确认真实语义 → 按头文件注释语义编写测试 → 构建运行。
2. 测试失败时，先用 systematic-debugging 判定根因：
   - 实现 bug → 修复源码（最小改动，不重构），测试保持严格断言；
   - 语义误解 → 修正测试。
3. 禁止为迁就错误实现而改弱断言。
4. 每完成一个模块即构建+运行该测试，全绿后再进入下一个。

## 5. 验证标准（verification-before-completion）

- `cmake --build build_dbg`（或等效）构建成功；
- `ctest --test-dir build_dbg -C Debug --output-on-failure` 全部 18 个测试通过
  （原有 12 个 + 新增 6 个），以实际命令输出作为证据；
- 若有源码修复，确认原有测试无回归。

## 6. 交付物与提交

- 6 个新测试文件 + `lib/tests/CMakeLists.txt` 注册；
- 源码修复（如有）；
- 分块提交：测试一块（`test(core): ...`），源码修复单独一块（`fix(core): ...`，如有）。
