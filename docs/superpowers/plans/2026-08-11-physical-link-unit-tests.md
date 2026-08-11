# 物理层+链路层单元测试补齐 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 为 ATCP 物理层 agc/cfo/sfo/diff_signal 与链路层 heartbeat/handshake 六个无测试模块补齐高覆盖单元测试。

**Architecture:** 每模块一个独立测试可执行文件（`lib/tests/test_*.c`），遵循仓库现有测试约定：纯 C99、`TEST_ASSERT`/`TEST_SUMMARY` 宏、链接 `atcp_static`、直接包含内部头文件（`include_directories` 已配置 `../src`）。实现已存在，测试为表征测试：断言依据头文件语义 + 已读实现；失败时用 systematic-debugging 判定是实现 bug（修源码）还是语义误解（修测试）。

**Tech Stack:** C99、CMake/CTest、Windows pwsh；构建目录 `build_dbg`（已存在，MinGW Makefiles，Debug）。

**设计文档：** `docs/superpowers/specs/2026-08-11-physical-link-unit-tests-design.md`

**通用测试宏模板**（每个测试文件顶部，与 `test_crc.c` 一致）：

```c
#include <stdio.h>
#include <stdlib.h>
#include <math.h>
#include <string.h>

#define TEST_ASSERT(cond, msg) do { \
    if (!(cond)) { \
        printf("FAIL: %s (line %d): %s\n", __FILE__, __LINE__, msg); \
        failures++; \
    } else { \
        passes++; \
    } \
} while(0)

#define TEST_SUMMARY() do { \
    printf("\n=== %d passed, %d failed ===\n", passes, failures); \
    return failures > 0 ? 1 : 0; \
} while(0)
```

**通用构建/运行命令**（pwsh，工作区根目录 `d:\Repos\ATCP`）：

```powershell
cmake --build build_dbg --target <test_name>
.\build_dbg\lib\tests\<test_name>.exe
```

预期：进程退出码 0，输出 `=== N passed, 0 failed ===`。

---

### Task 1: test_agc.c（physical/agc）

**Files:**
- Create: `lib/tests/test_agc.c`
- Modify: `lib/tests/CMakeLists.txt`（`TEST_SOURCES` 列表追加 `test_agc`）

**已确认的实现语义**（`lib/src/physical/agc.c`）：峰值追踪 attack=0.01/release=0.001；目标增益 = target/(peak+1e-10)，钳位 [0.1, 100]；增益按 0.01 平滑；`reset` 保留 target 重新 init；NULL/n<=0 返回 `ATCP_ERR_INVALID_PARAM`（-1）。

- [ ] **Step 1: 创建 `lib/tests/test_agc.c`**

```c
#include <stdio.h>
#include <stdlib.h>
#include <math.h>
#include <string.h>

#include "physical/agc.h"

#define TEST_ASSERT(cond, msg) do { \
    if (!(cond)) { \
        printf("FAIL: %s (line %d): %s\n", __FILE__, __LINE__, msg); \
        failures++; \
    } else { \
        passes++; \
    } \
} while(0)

#define TEST_SUMMARY() do { \
    printf("\n=== %d passed, %d failed ===\n", passes, failures); \
    return failures > 0 ? 1 : 0; \
} while(0)

static void fill_const(float *buf, int n, float v)
{
    for (int i = 0; i < n; i++) buf[i] = v;
}

int main(void)
{
    int passes = 0, failures = 0;
    enum { N = 8192 };
    static float buf[N];

    /* Test 1: init 设置默认参数 */
    printf("--- Test 1: init defaults ---\n");
    {
        atcp_agc_t agc;
        atcp_agc_init(&agc, 0.5f);
        TEST_ASSERT(agc.target_amplitude == 0.5f, "target_amplitude set");
        TEST_ASSERT(agc.attack_coeff == 0.01f, "attack coeff default");
        TEST_ASSERT(agc.release_coeff == 0.001f, "release coeff default");
        TEST_ASSERT(agc.current_gain == 1.0f, "initial gain 1.0");
        TEST_ASSERT(agc.peak_level == 0.0f, "initial peak 0.0");
        TEST_ASSERT(atcp_agc_get_gain(&agc) == 1.0f, "get_gain after init");
    }

    /* Test 2: 低幅度输入收敛到目标幅度（增益升） */
    printf("--- Test 2: convergence from low amplitude ---\n");
    {
        atcp_agc_t agc;
        atcp_agc_init(&agc, 0.5f);
        fill_const(buf, N, 0.1f);
        TEST_ASSERT(atcp_agc_process(&agc, buf, N) == ATCP_OK, "process ok");
        float out = buf[N - 1];
        printf("  last output = %.4f (target 0.5)\n", out);
        TEST_ASSERT(fabsf(out - 0.5f) < 0.05f, "output converges to target");
        TEST_ASSERT(atcp_agc_get_gain(&agc) > 3.0f, "gain raised above 3");
    }

    /* Test 3: 高幅度输入收敛到目标幅度（增益降） */
    printf("--- Test 3: convergence from high amplitude ---\n");
    {
        atcp_agc_t agc;
        atcp_agc_init(&agc, 0.5f);
        fill_const(buf, N, 2.0f);
        TEST_ASSERT(atcp_agc_process(&agc, buf, N) == ATCP_OK, "process ok");
        float out = buf[N - 1];
        printf("  last output = %.4f (target 0.5)\n", out);
        TEST_ASSERT(fabsf(out - 0.5f) < 0.05f, "output converges to target");
        TEST_ASSERT(atcp_agc_get_gain(&agc) < 0.5f, "gain lowered below 0.5");
    }

    /* Test 4: 幅度突增后增益快速下降（attack） */
    printf("--- Test 4: fast attack on amplitude jump ---\n");
    {
        atcp_agc_t agc;
        atcp_agc_init(&agc, 0.5f);
        fill_const(buf, 2048, 0.1f);
        atcp_agc_process(&agc, buf, 2048);
        float gain_before = atcp_agc_get_gain(&agc);
        TEST_ASSERT(gain_before > 3.0f, "gain high before jump");
        fill_const(buf, 512, 2.0f);
        atcp_agc_process(&agc, buf, 512);
        float gain_after = atcp_agc_get_gain(&agc);
        printf("  gain before=%.3f after jump 512 samples=%.3f\n", gain_before, gain_after);
        TEST_ASSERT(gain_after < gain_before * 0.2f, "gain drops fast on jump");
    }

    /* Test 5: 幅度回落后增益缓慢恢复（release 慢于 attack） */
    printf("--- Test 5: slow release after drop ---\n");
    {
        atcp_agc_t agc;
        atcp_agc_init(&agc, 0.5f);
        fill_const(buf, 2048, 2.0f);
        atcp_agc_process(&agc, buf, 2048);
        float gain_low = atcp_agc_get_gain(&agc);
        TEST_ASSERT(gain_low < 0.5f, "gain low after loud input");
        fill_const(buf, 512, 0.1f);
        atcp_agc_process(&agc, buf, 512);
        float gain_recover = atcp_agc_get_gain(&agc);
        printf("  gain low=%.3f, after 512 quiet samples=%.3f\n", gain_low, gain_recover);
        /* release 系数 0.001：512 采样后峰值仅回落约 40%，增益恢复有限 */
        TEST_ASSERT(gain_recover < 2.0f, "recovery is slow (release)");
        TEST_ASSERT(gain_recover > gain_low, "but recovery is in progress");
    }

    /* Test 6: reset 恢复初始状态且保留目标幅度 */
    printf("--- Test 6: reset ---\n");
    {
        atcp_agc_t agc;
        atcp_agc_init(&agc, 0.3f);
        fill_const(buf, 2048, 0.05f);
        atcp_agc_process(&agc, buf, 2048);
        TEST_ASSERT(atcp_agc_get_gain(&agc) != 1.0f, "gain changed before reset");
        atcp_agc_reset(&agc);
        TEST_ASSERT(agc.current_gain == 1.0f, "gain back to 1.0");
        TEST_ASSERT(agc.peak_level == 0.0f, "peak back to 0.0");
        TEST_ASSERT(agc.target_amplitude == 0.3f, "target preserved");
    }

    /* Test 7: 参数校验 */
    printf("--- Test 7: invalid params ---\n");
    {
        atcp_agc_t agc;
        atcp_agc_init(&agc, 0.5f);
        float one = 0.1f;
        TEST_ASSERT(atcp_agc_process(NULL, &one, 1) == ATCP_ERR_INVALID_PARAM, "NULL agc");
        TEST_ASSERT(atcp_agc_process(&agc, NULL, 1) == ATCP_ERR_INVALID_PARAM, "NULL samples");
        TEST_ASSERT(atcp_agc_process(&agc, &one, 0) == ATCP_ERR_INVALID_PARAM, "n=0");
        TEST_ASSERT(atcp_agc_process(&agc, &one, -3) == ATCP_ERR_INVALID_PARAM, "n<0");
        TEST_ASSERT(atcp_agc_get_gain(NULL) == 1.0f, "get_gain NULL safe");
        atcp_agc_reset(NULL); /* 不应崩溃 */
        TEST_ASSERT(1, "reset NULL no crash");
    }

    TEST_SUMMARY();
}
```

- [ ] **Step 2: 注册到 CMake**

`lib/tests/CMakeLists.txt` 的 `TEST_SOURCES` 列表末尾追加一行：

```cmake
    test_agc
```

- [ ] **Step 3: 构建并运行**

```powershell
cmake --build build_dbg --target test_agc
.\build_dbg\lib\tests\test_agc.exe
```

预期：`=== N passed, 0 failed ===`，退出码 0。失败处理：先 systematic-debugging 判定根因；实现 bug 修 `lib/src/physical/agc.c`（最小改动），语义误解修测试断言（但不得为迁就 bug 改弱断言）。

---

### Task 2: test_diff_signal.c（physical/diff_signal）

**Files:**
- Create: `lib/tests/test_diff_signal.c`
- Modify: `lib/tests/CMakeLists.txt`（追加 `test_diff_signal`）

**已确认语义**（`lib/src/physical/diff_signal.c`）：encode: L=+s, R=-s；decode: (L-R)/2；交错格式 [L0,R0,L1,R1,...]；NULL/n<=0 → `ATCP_ERR_INVALID_PARAM`。

- [ ] **Step 1: 创建 `lib/tests/test_diff_signal.c`**

```c
#include <stdio.h>
#include <stdlib.h>
#include <math.h>
#include <string.h>

#include "physical/diff_signal.h"

#define TEST_ASSERT(cond, msg) do { \
    if (!(cond)) { \
        printf("FAIL: %s (line %d): %s\n", __FILE__, __LINE__, msg); \
        failures++; \
    } else { \
        passes++; \
    } \
} while(0)

#define TEST_SUMMARY() do { \
    printf("\n=== %d passed, %d failed ===\n", passes, failures); \
    return failures > 0 ? 1 : 0; \
} while(0)

int main(void)
{
    int passes = 0, failures = 0;
    enum { N = 64 };
    static float sig[N], left[N], right[N], out[N], intl[2 * N];
    for (int i = 0; i < N; i++) sig[i] = 0.9f * sinf(0.13f * i) + 0.1f;

    /* Test 1: encode 极性 */
    printf("--- Test 1: encode polarity ---\n");
    {
        TEST_ASSERT(atcp_diff_encode(sig, N, left, right) == ATCP_OK, "encode ok");
        int ok = 1;
        for (int i = 0; i < N; i++)
            if (fabsf(left[i] - sig[i]) > 1e-6f || fabsf(right[i] + sig[i]) > 1e-6f) ok = 0;
        TEST_ASSERT(ok, "left=+sig, right=-sig");
    }

    /* Test 2: encode→decode 往返恒等 */
    printf("--- Test 2: roundtrip ---\n");
    {
        TEST_ASSERT(atcp_diff_decode(left, right, N, out) == ATCP_OK, "decode ok");
        int ok = 1;
        for (int i = 0; i < N; i++)
            if (fabsf(out[i] - sig[i]) > 1e-5f) ok = 0;
        TEST_ASSERT(ok, "roundtrip identity");
    }

    /* Test 3: 共模噪声完全抑制 */
    printf("--- Test 3: common-mode noise rejection ---\n");
    {
        static float ln[N], rn[N];
        for (int i = 0; i < N; i++) {
            float noise = 0.3f * sinf(0.71f * i);
            ln[i] = left[i] + noise;
            rn[i] = right[i] + noise;
        }
        TEST_ASSERT(atcp_diff_decode(ln, rn, N, out) == ATCP_OK, "decode ok");
        int ok = 1;
        for (int i = 0; i < N; i++)
            if (fabsf(out[i] - sig[i]) > 1e-5f) ok = 0;
        TEST_ASSERT(ok, "common-mode noise cancelled");
    }

    /* Test 4: 交错格式布局与往返 */
    printf("--- Test 4: interleaved ---\n");
    {
        TEST_ASSERT(atcp_diff_encode_interleaved(sig, N, intl) == ATCP_OK, "encode intl ok");
        int ok = 1;
        for (int i = 0; i < N; i++)
            if (fabsf(intl[2 * i] - sig[i]) > 1e-6f || fabsf(intl[2 * i + 1] + sig[i]) > 1e-6f) ok = 0;
        TEST_ASSERT(ok, "interleaved layout L,R,L,R");
        TEST_ASSERT(atcp_diff_decode_interleaved(intl, N, out) == ATCP_OK, "decode intl ok");
        ok = 1;
        for (int i = 0; i < N; i++)
            if (fabsf(out[i] - sig[i]) > 1e-5f) ok = 0;
        TEST_ASSERT(ok, "interleaved roundtrip identity");
    }

    /* Test 5: 参数校验 */
    printf("--- Test 5: invalid params ---\n");
    {
        TEST_ASSERT(atcp_diff_encode(NULL, N, left, right) == ATCP_ERR_INVALID_PARAM, "enc NULL sig");
        TEST_ASSERT(atcp_diff_encode(sig, N, NULL, right) == ATCP_ERR_INVALID_PARAM, "enc NULL left");
        TEST_ASSERT(atcp_diff_encode(sig, N, left, NULL) == ATCP_ERR_INVALID_PARAM, "enc NULL right");
        TEST_ASSERT(atcp_diff_encode(sig, 0, left, right) == ATCP_ERR_INVALID_PARAM, "enc n=0");
        TEST_ASSERT(atcp_diff_decode(NULL, right, N, out) == ATCP_ERR_INVALID_PARAM, "dec NULL left");
        TEST_ASSERT(atcp_diff_decode(left, NULL, N, out) == ATCP_ERR_INVALID_PARAM, "dec NULL right");
        TEST_ASSERT(atcp_diff_decode(left, right, N, NULL) == ATCP_ERR_INVALID_PARAM, "dec NULL out");
        TEST_ASSERT(atcp_diff_decode(left, right, -1, out) == ATCP_ERR_INVALID_PARAM, "dec n<0");
        TEST_ASSERT(atcp_diff_encode_interleaved(NULL, N, intl) == ATCP_ERR_INVALID_PARAM, "intl enc NULL");
        TEST_ASSERT(atcp_diff_encode_interleaved(sig, 0, intl) == ATCP_ERR_INVALID_PARAM, "intl enc n=0");
        TEST_ASSERT(atcp_diff_decode_interleaved(NULL, N, out) == ATCP_ERR_INVALID_PARAM, "intl dec NULL");
        TEST_ASSERT(atcp_diff_decode_interleaved(intl, 0, out) == ATCP_ERR_INVALID_PARAM, "intl dec n=0");
    }

    TEST_SUMMARY();
}
```

- [ ] **Step 2: 注册到 CMake**（`TEST_SOURCES` 追加 `test_diff_signal`）
- [ ] **Step 3: 构建并运行**

```powershell
cmake --build build_dbg --target test_diff_signal
.\build_dbg\lib\tests\test_diff_signal.exe
```

预期：`0 failed`。失败处理同 Task 1 Step 3。

---

### Task 3: test_cfo.c（physical/cfo）

**Files:**
- Create: `lib/tests/test_cfo.c`
- Modify: `lib/tests/CMakeLists.txt`（追加 `test_cfo`）

**已确认语义**（`lib/src/physical/cfo.c`）：
- `estimate_frac`：CP 自相关 + 1 采样延迟近似正交分量，`atan2(p_im,p_re)/2π`，输出钳 [-0.5,0.5]；NULL/cp<=0/n_fft<=0 返回 0.0f。对实信号是启发式估计 → 测试其定性性质（零偏≈0、方向正确、|est| 随注入频偏单调、界内）。
- `estimate_int`：相关搜索 d∈[-n_subs/4, n_subs/4]；若 `rx1[j]=tx[j-d_true]` 则峰值在 `d=-d_true`。
- `compensate`：`samples[k] *= cos(2πΔf·k/fs)`；NULL/n<=0/fs<=0 → `ATCP_ERR_INVALID_PARAM`。
- `to_hz`：`norm * fs / n_fft`；n_fft<=0 → 0。

- [ ] **Step 1: 创建 `lib/tests/test_cfo.c`**

```c
#include <stdio.h>
#include <stdlib.h>
#include <math.h>
#include <string.h>

#include "physical/cfo.h"
#include "common/math_utils.h"

#ifndef M_PI
#define M_PI 3.14159265358979323846
#endif

#define TEST_ASSERT(cond, msg) do { \
    if (!(cond)) { \
        printf("FAIL: %s (line %d): %s\n", __FILE__, __LINE__, msg); \
        failures++; \
    } else { \
        passes++; \
    } \
} while(0)

#define TEST_SUMMARY() do { \
    printf("\n=== %d passed, %d failed ===\n", passes, failures); \
    return failures > 0 ? 1 : 0; \
} while(0)

/* 构造带 CP 的实数 OFDM 样符号：带限多音信号 + 尾部拷贝为 CP，
 * 再整体乘以 cos(2π·eps·n/N) 注入（近似）小数频偏 eps（子载波间距单位） */
static void make_cfo_symbol(float *buf, int cp_len, int n_fft, float eps)
{
    int total = cp_len + n_fft;
    for (int i = 0; i < total; i++) {
        float v = 0.0f;
        for (int m = 1; m <= 6; m++)
            v += cosf(2.0f * (float)M_PI * (float)m * (float)i / (float)n_fft + 0.7f * m);
        buf[i] = v;
    }
    if (eps != 0.0f) {
        for (int i = 0; i < total; i++)
            buf[i] *= cosf(2.0f * (float)M_PI * eps * (float)i / (float)n_fft);
    }
    /* CP：末尾 cp_len 个采样拷到前面 */
    memmove(buf + cp_len, buf, (size_t)n_fft * sizeof(float));
    for (int i = 0; i < cp_len; i++)
        buf[i] = buf[cp_len + n_fft - cp_len + i];
}

int main(void)
{
    int passes = 0, failures = 0;
    enum { NFFT = 256, CP = 64, TOTAL = NFFT + CP, NSUBS = 32 };
    static float buf[TOTAL];

    /* Test 1: 零频偏估计接近 0 */
    printf("--- Test 1: frac CFO zero offset ---\n");
    {
        make_cfo_symbol(buf, CP, NFFT, 0.0f);
        float est = atcp_cfo_estimate_frac(buf, CP, NFFT);
        printf("  est=%.4f\n", est);
        TEST_ASSERT(fabsf(est) < 0.05f, "zero CFO estimate near 0");
    }

    /* Test 2: 正频偏方向正确且界内 */
    printf("--- Test 2: frac CFO positive offset ---\n");
    {
        make_cfo_symbol(buf, CP, NFFT, 0.10f);
        float est = atcp_cfo_estimate_frac(buf, CP, NFFT);
        printf("  injected=0.10 est=%.4f\n", est);
        TEST_ASSERT(est > 0.0f, "positive direction detected");
        TEST_ASSERT(est >= -0.5f && est <= 0.5f, "estimate in [-0.5,0.5]");
    }

    /* Test 3: |估计值| 随注入频偏单调增大 */
    printf("--- Test 3: frac CFO monotonicity ---\n");
    {
        make_cfo_symbol(buf, CP, NFFT, 0.05f);
        float e1 = fabsf(atcp_cfo_estimate_frac(buf, CP, NFFT));
        make_cfo_symbol(buf, CP, NFFT, 0.20f);
        float e2 = fabsf(atcp_cfo_estimate_frac(buf, CP, NFFT));
        printf("  |est(0.05)|=%.4f |est(0.20)|=%.4f\n", e1, e2);
        TEST_ASSERT(e2 > e1, "magnitude grows with injected CFO");
    }

    /* Test 4: 非法输入返回 0 */
    printf("--- Test 4: frac CFO invalid input ---\n");
    {
        TEST_ASSERT(atcp_cfo_estimate_frac(NULL, CP, NFFT) == 0.0f, "NULL samples");
        make_cfo_symbol(buf, CP, NFFT, 0.0f);
        TEST_ASSERT(atcp_cfo_estimate_frac(buf, 0, NFFT) == 0.0f, "cp_len=0");
        TEST_ASSERT(atcp_cfo_estimate_frac(buf, CP, 0) == 0.0f, "n_fft=0");
    }

    /* Test 5: 整数 CFO：rx1[j]=tx[j-d_true] 时恢复 d=-d_true */
    printf("--- Test 5: int CFO estimation ---\n");
    {
        static atcp_complex_t tx[NSUBS], rx2[NSUBS], rx1[NSUBS];
        for (int k = 0; k < NSUBS; k++) {
            tx[k] = atcp_complex_from_polar(1.0f, 0.3f * k + 0.2f);
            rx2[k] = tx[k];
        }
        for (int d_true = -3; d_true <= 3; d_true++) {
            for (int j = 0; j < NSUBS; j++) {
                int src = j - d_true;
                if (src >= 0 && src < NSUBS) rx1[j] = tx[src];
                else { rx1[j].re = 0.0f; rx1[j].im = 0.0f; }
            }
            int est = atcp_cfo_estimate_int(rx1, rx2, tx, NSUBS, 2);
            printf("  d_true=%+d est=%+d\n", d_true, est);
            TEST_ASSERT(est == -d_true, "int CFO recovered (sign convention d=-d_true)");
        }
        TEST_ASSERT(atcp_cfo_estimate_int(NULL, rx2, tx, NSUBS, 2) == 0, "NULL rx1");
        TEST_ASSERT(atcp_cfo_estimate_int(rx1, rx2, tx, 0, 2) == 0, "n_subs=0");
    }

    /* Test 6: 时域补偿把纯余弦搬回 DC */
    printf("--- Test 6: compensate shifts tone to DC ---\n");
    {
        enum { FS = 48000, M = 4800, F0 = 2000 }; /* 整周期 200 个 */
        static float s[M];
        for (int k = 0; k < M; k++) s[k] = cosf(2.0f * (float)M_PI * F0 * k / FS);
        TEST_ASSERT(atcp_cfo_compensate(s, M, -(float)F0, FS) == ATCP_OK, "compensate ok");
        double mean = 0.0;
        for (int k = 0; k < M; k++) mean += s[k];
        mean /= M;
        printf("  mean after compensate=%.4f (expect ~0.5)\n", mean);
        TEST_ASSERT(fabs(mean - 0.5) < 0.02, "cos(f0)*cos(-f0) -> DC 0.5");
    }

    /* Test 7: compensate 参数校验 */
    printf("--- Test 7: compensate invalid params ---\n");
    {
        float one = 1.0f;
        TEST_ASSERT(atcp_cfo_compensate(NULL, 8, 100.0f, 48000) == ATCP_ERR_INVALID_PARAM, "NULL");
        TEST_ASSERT(atcp_cfo_compensate(&one, 0, 100.0f, 48000) == ATCP_ERR_INVALID_PARAM, "n=0");
        TEST_ASSERT(atcp_cfo_compensate(&one, 8, 100.0f, 0) == ATCP_ERR_INVALID_PARAM, "fs=0");
    }

    /* Test 8: to_hz 换算 */
    printf("--- Test 8: to_hz ---\n");
    {
        float hz = atcp_cfo_to_hz(0.25f, 256, 48000);
        printf("  0.25*48000/256=%.2f\n", hz);
        TEST_ASSERT(fabsf(hz - 46.875f) < 0.01f, "0.25 norm -> 46.875 Hz");
        TEST_ASSERT(atcp_cfo_to_hz(0.25f, 0, 48000) == 0.0f, "n_fft=0 -> 0");
    }

    TEST_SUMMARY();
}
```

- [ ] **Step 2: 注册到 CMake**（`TEST_SOURCES` 追加 `test_cfo`）
- [ ] **Step 3: 构建并运行**

```powershell
cmake --build build_dbg --target test_cfo
.\build_dbg\lib\tests\test_cfo.exe
```

预期：`0 failed`。注意：`estimate_frac` 为实信号启发式，若 Test 2/3 失败，用 systematic-debugging 检查构造信号是否合理；确属估计器对带限实信号失效才考虑修实现，否则调整测试构造（但保留"方向正确+单调"的定性断言）。

---

### Task 4: test_sfo.c（physical/sfo）

**Files:**
- Create: `lib/tests/test_sfo.c`
- Modify: `lib/tests/CMakeLists.txt`（追加 `test_sfo`）

**已确认语义**（`lib/src/physical/sfo.c`）：最小二乘拟合相位斜率 a（rad/符号），`sfo_ppm = a·N_FFT/(2π(N_FFT+CP))·1e6`；n_pilots<2/NULL/n_fft<=0 → 0.0；denom≈0 → 0.0。补偿：`θ(k) = -2π·(sub_low+k)·ppm·1e-6·symbol_idx·(N_FFT+CP)/N_FFT`，乘以 exp(jθ)。

- [ ] **Step 1: 创建 `lib/tests/test_sfo.c`**

```c
#include <stdio.h>
#include <stdlib.h>
#include <math.h>
#include <string.h>

#include "physical/sfo.h"

#ifndef M_PI
#define M_PI 3.14159265358979323846
#endif

#define TEST_ASSERT(cond, msg) do { \
    if (!(cond)) { \
        printf("FAIL: %s (line %d): %s\n", __FILE__, __LINE__, msg); \
        failures++; \
    } else { \
        passes++; \
    } \
} while(0)

#define TEST_SUMMARY() do { \
    printf("\n=== %d passed, %d failed ===\n", passes, failures); \
    return failures > 0 ? 1 : 0; \
} while(0)

int main(void)
{
    int passes = 0, failures = 0;
    enum { NFFT = 512, CP = 32, FS = 48000, NP = 8, NSUBS = 16, SUB_LOW = 10 };

    /* Test 1: 已知线性相位漂移恢复 ppm */
    printf("--- Test 1: estimate from linear phase drift ---\n");
    {
        float phases[NP];
        int idx[NP];
        const float target_ppm = 50.0f;
        /* 反推每符号相位斜率：a = ppm*1e-6*2π(N_FFT+CP)/N_FFT */
        float a = target_ppm * 1e-6f * 2.0f * (float)M_PI * (NFFT + CP) / (float)NFFT;
        for (int i = 0; i < NP; i++) {
            idx[i] = i * 5;                 /* 导频符号索引 0,5,...,35 */
            phases[i] = a * (float)idx[i];  /* 无截距 */
        }
        float est = atcp_sfo_estimate(phases, idx, NP, NFFT, CP, FS);
        printf("  target=50 ppm est=%.4f\n", est);
        TEST_ASSERT(fabsf(est - target_ppm) < 1e-2f, "SFO estimate matches 50 ppm");
    }

    /* Test 2: 带截距的漂移同样恢复（拟合只取斜率） */
    printf("--- Test 2: estimate with phase intercept ---\n");
    {
        float phases[NP];
        int idx[NP];
        const float target_ppm = -30.0f;
        float a = target_ppm * 1e-6f * 2.0f * (float)M_PI * (NFFT + CP) / (float)NFFT;
        for (int i = 0; i < NP; i++) {
            idx[i] = i * 3 + 1;
            phases[i] = a * (float)idx[i] + 1.234f; /* 任意截距 */
        }
        float est = atcp_sfo_estimate(phases, idx, NP, NFFT, CP, FS);
        printf("  target=-30 ppm est=%.4f\n", est);
        TEST_ASSERT(fabsf(est - target_ppm) < 1e-2f, "intercept does not bias slope");
    }

    /* Test 3: 退化输入返回 0 */
    printf("--- Test 3: degenerate inputs ---\n");
    {
        float phases[2] = {0.1f, 0.2f};
        int idx[2] = {0, 1};
        TEST_ASSERT(atcp_sfo_estimate(NULL, idx, 2, NFFT, CP, FS) == 0.0f, "NULL phases");
        TEST_ASSERT(atcp_sfo_estimate(phases, NULL, 2, NFFT, CP, FS) == 0.0f, "NULL indices");
        TEST_ASSERT(atcp_sfo_estimate(phases, idx, 1, NFFT, CP, FS) == 0.0f, "n_pilots=1");
        TEST_ASSERT(atcp_sfo_estimate(phases, idx, 2, 0, CP, FS) == 0.0f, "n_fft=0");
        int same[2] = {7, 7}; /* denom=0 */
        TEST_ASSERT(atcp_sfo_estimate(phases, same, 2, NFFT, CP, FS) == 0.0f, "identical indices");
    }

    /* Test 4: 补偿回环：旋转 -θ 后再补偿 +θ 恢复原值 */
    printf("--- Test 4: compensate roundtrip ---\n");
    {
        const float ppm = 40.0f;
        const int symbol_idx = 12;
        static atcp_complex_t sym[NSUBS], orig[NSUBS];
        for (int k = 0; k < NSUBS; k++) {
            orig[k].re = 0.5f * (k + 1);
            orig[k].im = -0.25f * (k + 2);
            sym[k] = orig[k];
        }
        /* 模拟损伤：乘以 exp(-jθ)，θ 与实现的补偿相位公式一致 */
        float ratio = (float)(NFFT + CP) / (float)NFFT;
        float base = -2.0f * (float)M_PI * ppm * 1e-6f * (float)symbol_idx * ratio;
        for (int k = 0; k < NSUBS; k++) {
            float theta = base * (float)(SUB_LOW + k);
            float c = cosf(-theta), s = sinf(-theta);
            float re = sym[k].re, im = sym[k].im;
            sym[k].re = re * c - im * s;
            sym[k].im = re * s + im * c;
        }
        TEST_ASSERT(atcp_sfo_compensate(sym, NSUBS, ppm, symbol_idx, SUB_LOW, NFFT, CP)
                    == ATCP_OK, "compensate ok");
        int ok = 1;
        float max_err = 0.0f;
        for (int k = 0; k < NSUBS; k++) {
            float err = fabsf(sym[k].re - orig[k].re) + fabsf(sym[k].im - orig[k].im);
            if (err > max_err) max_err = err;
            if (err > 1e-3f) ok = 0;
        }
        printf("  max roundtrip err=%.2e\n", max_err);
        TEST_ASSERT(ok, "compensate inverts impairment");
    }

    /* Test 5: compensate 参数校验 */
    printf("--- Test 5: compensate invalid params ---\n");
    {
        atcp_complex_t one = {1.0f, 0.0f};
        TEST_ASSERT(atcp_sfo_compensate(NULL, 4, 10.0f, 1, SUB_LOW, NFFT, CP)
                    == ATCP_ERR_INVALID_PARAM, "NULL symbols");
        TEST_ASSERT(atcp_sfo_compensate(&one, 0, 10.0f, 1, SUB_LOW, NFFT, CP)
                    == ATCP_ERR_INVALID_PARAM, "n_subs=0");
        TEST_ASSERT(atcp_sfo_compensate(&one, 1, 10.0f, 1, SUB_LOW, 0, CP)
                    == ATCP_ERR_INVALID_PARAM, "n_fft=0");
    }

    TEST_SUMMARY();
}
```

- [ ] **Step 2: 注册到 CMake**（`TEST_SOURCES` 追加 `test_sfo`）
- [ ] **Step 3: 构建并运行**

```powershell
cmake --build build_dbg --target test_sfo
.\build_dbg\lib\tests\test_sfo.exe
```

预期：`0 failed`。

---

### Task 5: test_heartbeat.c（link/heartbeat）

**Files:**
- Create: `lib/tests/test_heartbeat.c`
- Modify: `lib/tests/CMakeLists.txt`（追加 `test_heartbeat`）

**已确认语义**（`lib/src/link/heartbeat.c`）：init 后 active=1、active_interval=interval、idle_interval=2×interval、last_rx/tx=0；`need_send` = (now-last_tx) >= 当前间隔；`is_timeout` = (now-last_rx) >= timeout；`need_probe` = elapsed >= 0.7×timeout 且 !probe_sent（probe_sent 由调用方置位，见 atcp.c:1099）；`rx_update` 重置 miss_count/probe_sent；uint32 减法自然回绕。注意：模块内无任何递增 miss_count 的路径（调用方语义），测试只验证复位行为与 getter。

- [ ] **Step 1: 创建 `lib/tests/test_heartbeat.c`**

```c
#include <stdio.h>
#include <stdlib.h>
#include <math.h>
#include <string.h>

#include "link/heartbeat.h"

#define TEST_ASSERT(cond, msg) do { \
    if (!(cond)) { \
        printf("FAIL: %s (line %d): %s\n", __FILE__, __LINE__, msg); \
        failures++; \
    } else { \
        passes++; \
    } \
} while(0)

#define TEST_SUMMARY() do { \
    printf("\n=== %d passed, %d failed ===\n", passes, failures); \
    return failures > 0 ? 1 : 0; \
} while(0)

int main(void)
{
    int passes = 0, failures = 0;
    atcp_heartbeatcp_t hb;

    /* Test 1: init 默认状态 */
    printf("--- Test 1: init defaults ---\n");
    {
        atcp_heartbeatcp_init(&hb, 500, 3000);
        TEST_ASSERT(hb.interval_ms == 500, "interval stored");
        TEST_ASSERT(hb.timeout_ms == 3000, "timeout stored");
        TEST_ASSERT(hb.active_interval_ms == 500, "active interval = base");
        TEST_ASSERT(hb.idle_interval_ms == 1000, "idle interval = 2x base");
        TEST_ASSERT(hb.is_active == 1, "active by default");
        TEST_ASSERT(hb.miss_count == 0 && hb.probe_sent == 0, "counters zero");
        TEST_ASSERT(atcp_heartbeatcp_get_miss_count(&hb) == 0, "miss count 0");
    }

    /* Test 2: need_send 间隔触发与 tx_update 复位 */
    printf("--- Test 2: need_send cadence ---\n");
    {
        atcp_heartbeatcp_init(&hb, 500, 3000);
        TEST_ASSERT(atcp_heartbeatcp_need_send(&hb, 0) == ATCP_FALSE, "t=0 not yet");
        TEST_ASSERT(atcp_heartbeatcp_need_send(&hb, 499) == ATCP_FALSE, "t=499 not yet");
        TEST_ASSERT(atcp_heartbeatcp_need_send(&hb, 500) == ATCP_TRUE, "t=500 due");
        atcp_heartbeatcp_tx_update(&hb, 500);
        TEST_ASSERT(atcp_heartbeatcp_need_send(&hb, 999) == ATCP_FALSE, "after tx not yet");
        TEST_ASSERT(atcp_heartbeatcp_need_send(&hb, 1000) == ATCP_TRUE, "next period due");
    }

    /* Test 3: idle 模式间隔加倍 */
    printf("--- Test 3: idle interval ---\n");
    {
        atcp_heartbeatcp_init(&hb, 500, 3000);
        atcp_heartbeatcp_set_active(&hb, 0);
        TEST_ASSERT(atcp_heartbeatcp_need_send(&hb, 500) == ATCP_FALSE, "idle: 500 not due");
        TEST_ASSERT(atcp_heartbeatcp_need_send(&hb, 999) == ATCP_FALSE, "idle: 999 not due");
        TEST_ASSERT(atcp_heartbeatcp_need_send(&hb, 1000) == ATCP_TRUE, "idle: 1000 due");
        atcp_heartbeatcp_set_active(&hb, 1);
        TEST_ASSERT(atcp_heartbeatcp_need_send(&hb, 500) == ATCP_TRUE, "active again: 500 due");
    }

    /* Test 4: is_timeout 与 rx_update 复位 */
    printf("--- Test 4: timeout ---\n");
    {
        atcp_heartbeatcp_init(&hb, 500, 3000);
        TEST_ASSERT(atcp_heartbeatcp_is_timeout(&hb, 2999) == ATCP_FALSE, "2999 no timeout");
        TEST_ASSERT(atcp_heartbeatcp_is_timeout(&hb, 3000) == ATCP_TRUE, "3000 timeout");
        atcp_heartbeatcp_rx_update(&hb, 2500);
        TEST_ASSERT(atcp_heartbeatcp_is_timeout(&hb, 5499) == ATCP_FALSE, "rx refresh resets");
        TEST_ASSERT(atcp_heartbeatcp_is_timeout(&hb, 5500) == ATCP_TRUE, "timeout again");
    }

    /* Test 5: need_probe 在 70% 触发，probe_sent 后抑制，rx 后重新武装 */
    printf("--- Test 5: probe logic ---\n");
    {
        atcp_heartbeatcp_init(&hb, 500, 1000); /* 阈值 700 */
        TEST_ASSERT(atcp_heartbeatcp_need_probe(&hb, 699) == ATCP_FALSE, "699 no probe");
        TEST_ASSERT(atcp_heartbeatcp_need_probe(&hb, 700) == ATCP_TRUE, "700 probe due");
        hb.probe_sent = 1; /* 调用方（如 atcp.c）发送探测后置位 */
        TEST_ASSERT(atcp_heartbeatcp_need_probe(&hb, 900) == ATCP_FALSE, "suppressed after sent");
        atcp_heartbeatcp_rx_update(&hb, 950);
        TEST_ASSERT(hb.probe_sent == 0, "rx_update clears probe_sent");
        TEST_ASSERT(atcp_heartbeatcp_need_probe(&hb, 950 + 699) == ATCP_FALSE, "rearmed: 699 no");
        TEST_ASSERT(atcp_heartbeatcp_need_probe(&hb, 950 + 700) == ATCP_TRUE, "rearmed: 700 yes");
    }

    /* Test 6: rx_update 重置 miss_count */
    printf("--- Test 6: miss count semantics ---\n");
    {
        atcp_heartbeatcp_init(&hb, 500, 3000);
        hb.miss_count = 5; /* 模拟调用方记账 */
        TEST_ASSERT(atcp_heartbeatcp_get_miss_count(&hb) == 5, "getter reflects value");
        atcp_heartbeatcp_rx_update(&hb, 100);
        TEST_ASSERT(atcp_heartbeatcp_get_miss_count(&hb) == 0, "rx resets miss count");
    }

    /* Test 7: reset 清时间与计数，保留参数 */
    printf("--- Test 7: reset ---\n");
    {
        atcp_heartbeatcp_init(&hb, 500, 3000);
        atcp_heartbeatcp_tx_update(&hb, 1234);
        atcp_heartbeatcp_rx_update(&hb, 5678);
        hb.probe_sent = 1;
        atcp_heartbeatcp_reset(&hb);
        TEST_ASSERT(hb.last_rx_time_ms == 0 && hb.last_tx_time_ms == 0, "times zeroed");
        TEST_ASSERT(hb.miss_count == 0 && hb.probe_sent == 0, "flags zeroed");
        TEST_ASSERT(hb.interval_ms == 500 && hb.timeout_ms == 3000, "params preserved");
    }

    /* Test 8: uint32 时间回绕 */
    printf("--- Test 8: uint32 wraparound ---\n");
    {
        atcp_heartbeatcp_init(&hb, 500, 3000);
        uint32_t t0 = 0xFFFFFFF0u;
        atcp_heartbeatcp_rx_update(&hb, t0);
        atcp_heartbeatcp_tx_update(&hb, t0);
        /* 回绕后 now=0x20，elapsed = 0x20 - 0xFFFFFFF0 = 0x30 = 48 */
        TEST_ASSERT(atcp_heartbeatcp_is_timeout(&hb, 0x20u) == ATCP_FALSE, "wrap: 48ms no timeout");
        TEST_ASSERT(atcp_heartbeatcp_need_send(&hb, 0x20u) == ATCP_FALSE, "wrap: 48ms no send");
        /* elapsed = 0xB98 = 2968 < 3000 */
        TEST_ASSERT(atcp_heartbeatcp_is_timeout(&hb, t0 + 2968u) == ATCP_FALSE, "wrap: 2968 no timeout");
        TEST_ASSERT(atcp_heartbeatcp_is_timeout(&hb, t0 + 3000u) == ATCP_TRUE, "wrap: 3000 timeout");
        TEST_ASSERT(atcp_heartbeatcp_need_send(&hb, t0 + 500u) == ATCP_TRUE, "wrap: 500 send due");
    }

    /* Test 9: NULL 安全 */
    printf("--- Test 9: NULL safety ---\n");
    {
        atcp_heartbeatcp_init(NULL, 500, 3000);
        atcp_heartbeatcp_rx_update(NULL, 10);
        atcp_heartbeatcp_tx_update(NULL, 10);
        atcp_heartbeatcp_reset(NULL);
        atcp_heartbeatcp_set_active(NULL, 0);
        TEST_ASSERT(atcp_heartbeatcp_need_send(NULL, 10) == ATCP_FALSE, "need_send NULL");
        TEST_ASSERT(atcp_heartbeatcp_is_timeout(NULL, 10) == ATCP_FALSE, "is_timeout NULL");
        TEST_ASSERT(atcp_heartbeatcp_need_probe(NULL, 10) == ATCP_FALSE, "need_probe NULL");
        TEST_ASSERT(atcp_heartbeatcp_get_miss_count(NULL) == 0, "get_miss_count NULL");
        TEST_ASSERT(1, "void functions survive NULL");
    }

    TEST_SUMMARY();
}
```

- [ ] **Step 2: 注册到 CMake**（`TEST_SOURCES` 追加 `test_heartbeat`）
- [ ] **Step 3: 构建并运行**

```powershell
cmake --build build_dbg --target test_heartbeat
.\build_dbg\lib\tests\test_heartbeat.exe
```

预期：`0 failed`。

---

### Task 6: test_handshake.c（link/handshake）

**Files:**
- Create: `lib/tests/test_handshake.c`
- Modify: `lib/tests/CMakeLists.txt`（追加 `test_handshake`）

**已确认语义**（`lib/src/link/handshake.c` + `atcp.c` 真实驱动方式）：
- 消息固定 14 字节；协商：普通参数取 min，`rs_nsym` 取 max。
- 完整消息序列（与 atcp.c 一致）：
  1. A `initiate` → m1，A=PHASE1_SENT
  2. B `process(m1)` → resp，B=PHASE1_RECEIVED
  3. A `process(resp)` → m2（negotiated），A=PHASE2_SENT
  4. B `process(m2)` → resp，B=PHASE2_RECEIVED
  5. A `process(resp)` → len=0，A=PHASE3_TESTING
  6. B `process(m2)` → len=0，B=PHASE3_TESTING
  7. 双方 `report_quality(0,0)` → PHASE3_DONE
  8. A 从 `negotiated` 手工序列化 14B p4d，`process(p4d)` → resp 14B，A=PHASE4_RECEIVED
  9. B `process(p4d)` → resp 14B，B=PHASE4_RECEIVED
  10. B `process(p4d)` → len=0，B=CONNECTED
  11. A `process(p4d)` → len=0，A=CONNECTED
- 差质量（ber≥1e-2 或 loss≥0.05）触发 `downgrade`（256→64→16→4→rs_nsym+16≤128）并 retry_count++；retry_count>3 → FAILED + `ATCP_ERR_HANDSHAKE_FAIL`；QPSK 且 rs 满 → FAILED + `ATCP_ERR_QUALITY_LOW`。
- 短消息/NULL → `ATCP_ERR_INVALID_PARAM`；未 CONNECTED 时 `get_config` → `ATCP_ERR_NOT_CONNECTED`（-12）。
- 测试链接 atcp_static，可直接读写结构体字段（atcp.c 亦如此使用）。

- [ ] **Step 1: 创建 `lib/tests/test_handshake.c`**

```c
#include <stdio.h>
#include <stdlib.h>
#include <math.h>
#include <string.h>

#include "link/handshake.h"

#define TEST_ASSERT(cond, msg) do { \
    if (!(cond)) { \
        printf("FAIL: %s (line %d): %s\n", __FILE__, __LINE__, msg); \
        failures++; \
    } else { \
        passes++; \
    } \
} while(0)

#define TEST_SUMMARY() do { \
    printf("\n=== %d passed, %d failed ===\n", passes, failures); \
    return failures > 0 ? 1 : 0; \
} while(0)

/* 与 atcp.c Phase4 一致：把协商参数手工序列化为 14 字节 */
static void serialize_params(const atcp_handshake_params_t *p, uint8_t *buf)
{
    buf[0]=(uint8_t)(p->sample_rate>>24); buf[1]=(uint8_t)(p->sample_rate>>16);
    buf[2]=(uint8_t)(p->sample_rate>>8);  buf[3]=(uint8_t)(p->sample_rate);
    buf[4]=(uint8_t)(p->qam_order);
    buf[5]=(uint8_t)(p->n_fft>>8);  buf[6]=(uint8_t)(p->n_fft);
    buf[7]=(uint8_t)(p->cp_len>>8); buf[8]=(uint8_t)(p->cp_len);
    buf[9]=(uint8_t)(p->sub_low>>8); buf[10]=(uint8_t)(p->sub_low);
    buf[11]=(uint8_t)(p->sub_high>>8); buf[12]=(uint8_t)(p->sub_high);
    buf[13]=(uint8_t)(p->rs_nsym);
}

int main(void)
{
    int passes = 0, failures = 0;

    /* 两端不同能力，验证协商规则 */
    atcp_config_t cfg_a = atcp_config_default();
    cfg_a.n_fft = 512; cfg_a.cp_len = 32; cfg_a.sub_low = 2; cfg_a.sub_high = 200;
    cfg_a.qam_order = 16; cfg_a.rs_nsym = 48; cfg_a.sample_rate = 44100;

    atcp_config_t cfg_b = atcp_config_default();
    cfg_b.n_fft = 256; cfg_b.cp_len = 64; cfg_b.sub_low = 4; cfg_b.sub_high = 150;
    cfg_b.qam_order = 64; cfg_b.rs_nsym = 32; cfg_b.sample_rate = 48000;

    atcp_handshake_t A, B;

    /* Test 1: 完整状态机推进至 CONNECTED */
    printf("--- Test 1: full state machine ---\n");
    {
        atcp_handshake_init(&A, &cfg_a);
        atcp_handshake_init(&B, &cfg_b);
        TEST_ASSERT(atcp_handshake_get_state(&A) == ATCP_HS_IDLE, "A starts IDLE");
        TEST_ASSERT(atcp_handshake_get_state(&B) == ATCP_HS_IDLE, "B starts IDLE");

        uint8_t m1[14], m2[14], resp[64];
        int len = 0, rlen = 0;

        /* 1: A 发起 */
        TEST_ASSERT(atcp_handshake_initiate(&A, m1, &len) == ATCP_OK, "initiate ok");
        TEST_ASSERT(len == 14, "phase1 msg 14B");
        TEST_ASSERT(atcp_handshake_get_state(&A) == ATCP_HS_PHASE1_SENT, "A PHASE1_SENT");

        /* 2: B 收 Phase1 */
        TEST_ASSERT(atcp_handshake_process(&B, m1, len, resp, &rlen) == ATCP_OK, "B process m1");
        TEST_ASSERT(rlen == 14, "B resp 14B");
        TEST_ASSERT(atcp_handshake_get_state(&B) == ATCP_HS_PHASE1_RECEIVED, "B PHASE1_RECEIVED");

        /* 3: A 收响应，发 Phase2(negotiated) */
        TEST_ASSERT(atcp_handshake_process(&A, resp, rlen, m2, &len) == ATCP_OK, "A process resp");
        TEST_ASSERT(len == 14, "phase2 msg 14B");
        TEST_ASSERT(atcp_handshake_get_state(&A) == ATCP_HS_PHASE2_SENT, "A PHASE2_SENT");

        /* 4: B 收 Phase2 */
        TEST_ASSERT(atcp_handshake_process(&B, m2, len, resp, &rlen) == ATCP_OK, "B process m2");
        TEST_ASSERT(rlen == 14, "B ack 14B");
        TEST_ASSERT(atcp_handshake_get_state(&B) == ATCP_HS_PHASE2_RECEIVED, "B PHASE2_RECEIVED");

        /* 5: A 收确认进入测试 */
        TEST_ASSERT(atcp_handshake_process(&A, resp, rlen, m1, &len) == ATCP_OK, "A enters test");
        TEST_ASSERT(len == 0, "no payload into testing");
        TEST_ASSERT(atcp_handshake_get_state(&A) == ATCP_HS_PHASE3_TESTING, "A TESTING");

        /* 6: B 也进入测试（复用 Phase4 载荷作 14B 消息；PHASE2_RECEIVED 分支不校验内容） */
        uint8_t p4d[14];
        serialize_params(&A.negotiated, p4d);
        TEST_ASSERT(atcp_handshake_process(&B, p4d, 14, resp, &rlen) == ATCP_OK, "B enters test");
        TEST_ASSERT(atcp_handshake_get_state(&B) == ATCP_HS_PHASE3_TESTING, "B TESTING");

        /* 7: 质量优秀，双方通过 */
        TEST_ASSERT(atcp_handshake_report_quality(&A, 0.0f, 0.0f) == ATCP_OK, "A quality ok");
        TEST_ASSERT(atcp_handshake_report_quality(&B, 0.0f, 0.0f) == ATCP_OK, "B quality ok");
        TEST_ASSERT(atcp_handshake_get_state(&A) == ATCP_HS_PHASE3_DONE, "A DONE");
        TEST_ASSERT(atcp_handshake_get_state(&B) == ATCP_HS_PHASE3_DONE, "B DONE");

        /* 8-11: Phase4 往返（与 atcp.c 相同的手工序列化驱动；p4d 已在第 6 步定义） */
        TEST_ASSERT(atcp_handshake_process(&A, p4d, 14, resp, &rlen) == ATCP_OK, "A phase4 out");
        TEST_ASSERT(rlen == 14, "A phase4 payload");
        TEST_ASSERT(atcp_handshake_get_state(&A) == ATCP_HS_PHASE4_RECEIVED, "A PHASE4_RECEIVED");

        TEST_ASSERT(atcp_handshake_process(&B, p4d, 14, resp, &rlen) == ATCP_OK, "B phase4 ack");
        TEST_ASSERT(atcp_handshake_get_state(&B) == ATCP_HS_PHASE4_RECEIVED, "B PHASE4_RECEIVED");

        TEST_ASSERT(atcp_handshake_process(&B, p4d, 14, resp, &rlen) == ATCP_OK, "B final");
        TEST_ASSERT(atcp_handshake_get_state(&B) == ATCP_HS_CONNECTED, "B CONNECTED");

        TEST_ASSERT(atcp_handshake_process(&A, p4d, 14, resp, &rlen) == ATCP_OK, "A final");
        TEST_ASSERT(atcp_handshake_get_state(&A) == ATCP_HS_CONNECTED, "A CONNECTED");
    }

    /* Test 2: 协商规则（min，rs_nsym 取 max）与 get_config */
    printf("--- Test 2: negotiation result ---\n");
    {
        TEST_ASSERT(A.negotiated.n_fft == 256, "n_fft min");
        TEST_ASSERT(A.negotiated.cp_len == 32, "cp_len min");
        TEST_ASSERT(A.negotiated.sub_low == 2, "sub_low min");
        TEST_ASSERT(A.negotiated.sub_high == 150, "sub_high min");
        TEST_ASSERT(A.negotiated.qam_order == 16, "qam min");
        TEST_ASSERT(A.negotiated.sample_rate == 44100, "sample_rate min");
        TEST_ASSERT(A.negotiated.rs_nsym == 48, "rs_nsym max");
        /* 双方一致 */
        TEST_ASSERT(memcmp(&A.negotiated, &B.negotiated, sizeof(A.negotiated)) == 0,
                    "both sides agree");

        atcp_config_t out;
        TEST_ASSERT(atcp_handshake_get_config(&A, &out) == ATCP_OK, "get_config ok");
        TEST_ASSERT(out.n_fft == 256 && out.qam_order == 16 && out.rs_nsym == 48
                    && out.sample_rate == 44100 && out.sub_low == 2 && out.sub_high == 150
                    && out.cp_len == 32, "config matches negotiated");
    }

    /* Test 3: 短消息与 NULL 拒绝 */
    printf("--- Test 3: invalid input rejection ---\n");
    {
        atcp_handshake_init(&A, &cfg_a);
        uint8_t buf[14] = {0};
        uint8_t out_buf[14];
        int olen = 0;
        TEST_ASSERT(atcp_handshake_process(&A, buf, 13, out_buf, &olen)
                    == ATCP_ERR_INVALID_PARAM, "short msg rejected");
        TEST_ASSERT(atcp_handshake_process(NULL, buf, 14, out_buf, &olen)
                    == ATCP_ERR_INVALID_PARAM, "NULL hs rejected");
        TEST_ASSERT(atcp_handshake_initiate(&A, NULL, &olen) == ATCP_ERR_INVALID_PARAM,
                    "initiate NULL msg");
        TEST_ASSERT(atcp_handshake_initiate(NULL, out_buf, &olen) == ATCP_ERR_INVALID_PARAM,
                    "initiate NULL hs");
        TEST_ASSERT(atcp_handshake_get_state(NULL) == ATCP_HS_IDLE, "get_state NULL safe");
    }

    /* Test 4: 未 CONNECTED 时 get_config 拒绝 */
    printf("--- Test 4: get_config gating ---\n");
    {
        atcp_handshake_init(&A, &cfg_a);
        atcp_config_t out;
        TEST_ASSERT(atcp_handshake_get_config(&A, &out) == ATCP_ERR_NOT_CONNECTED,
                    "not connected rejected");
        TEST_ASSERT(atcp_handshake_get_config(NULL, &out) == ATCP_ERR_INVALID_PARAM, "NULL hs");
        TEST_ASSERT(atcp_handshake_get_config(&A, NULL) == ATCP_ERR_INVALID_PARAM, "NULL cfg");
    }

    /* Test 5: report_quality 分支（良通过；非法状态拒绝） */
    printf("--- Test 5: quality branches ---\n");
    {
        atcp_handshake_init(&A, &cfg_a);
        TEST_ASSERT(atcp_handshake_report_quality(&A, 0.0f, 0.0f)
                    == ATCP_ERR_INVALID_PARAM, "report outside TESTING rejected");
        A.state = ATCP_HS_PHASE3_TESTING;
        TEST_ASSERT(atcp_handshake_report_quality(&A, 5e-3f, 0.02f) == ATCP_OK,
                    "mid quality passes");
        TEST_ASSERT(atcp_handshake_get_state(&A) == ATCP_HS_PHASE3_DONE, "-> DONE");
        TEST_ASSERT(atcp_handshake_report_quality(&A, 0.0f, 0.0f)
                    == ATCP_ERR_INVALID_PARAM, "report after DONE rejected");
    }

    /* Test 6: 降级链与重试耗尽 */
    printf("--- Test 6: downgrade chain and retry exhaustion ---\n");
    {
        atcp_handshake_init(&A, &cfg_a);
        A.state = ATCP_HS_PHASE3_TESTING;
        A.negotiated.qam_order = 256;
        A.negotiated.rs_nsym = 96;

        /* 差质量 ×3：256→64→16 */
        TEST_ASSERT(atcp_handshake_report_quality(&A, 0.1f, 0.1f) == ATCP_OK, "retry 1");
        TEST_ASSERT(A.negotiated.qam_order == 64, "256 -> 64");
        TEST_ASSERT(atcp_handshake_report_quality(&A, 0.1f, 0.1f) == ATCP_OK, "retry 2");
        TEST_ASSERT(A.negotiated.qam_order == 16, "64 -> 16");
        TEST_ASSERT(atcp_handshake_report_quality(&A, 0.1f, 0.1f) == ATCP_OK, "retry 3");
        TEST_ASSERT(A.negotiated.qam_order == 4, "16 -> QPSK");

        /* 第 4 次：QPSK -> rs_nsym 96+16=112 <= 128，成功但 retry_count=4 */
        TEST_ASSERT(atcp_handshake_report_quality(&A, 0.1f, 0.1f) == ATCP_OK, "retry 4 rs bump");
        TEST_ASSERT(A.negotiated.rs_nsym == 112, "rs_nsym bumped to 112");

        /* 第 5 次：retry_count(4) > max_retries(3) -> FAILED */
        atcp_status_t rc = atcp_handshake_report_quality(&A, 0.1f, 0.1f);
        TEST_ASSERT(rc == ATCP_ERR_HANDSHAKE_FAIL, "exhausted -> HANDSHAKE_FAIL");
        TEST_ASSERT(atcp_handshake_get_state(&A) == ATCP_HS_FAILED, "state FAILED");
    }

    /* Test 7: QPSK 且 RS 冗余已满 -> QUALITY_LOW */
    printf("--- Test 7: quality low when no downgrade left ---\n");
    {
        atcp_handshake_init(&A, &cfg_a);
        A.state = ATCP_HS_PHASE3_TESTING;
        A.negotiated.qam_order = 4;
        A.negotiated.rs_nsym = 120; /* +16 > 128，无处可降 */
        atcp_status_t rc = atcp_handshake_report_quality(&A, 0.1f, 0.1f);
        TEST_ASSERT(rc == ATCP_ERR_QUALITY_LOW, "QUALITY_LOW returned");
        TEST_ASSERT(atcp_handshake_get_state(&A) == ATCP_HS_FAILED, "state FAILED");
    }

    /* Test 8: downgrade 单元边界 */
    printf("--- Test 8: downgrade edge ---\n");
    {
        atcp_handshake_init(&A, &cfg_a);
        A.negotiated.qam_order = 4;
        A.negotiated.rs_nsym = 128;
        TEST_ASSERT(atcp_handshake_downgrade(&A) == ATCP_FALSE, "no downgrade left");
        TEST_ASSERT(atcp_handshake_downgrade(NULL) == ATCP_FALSE, "NULL safe");
        A.negotiated.qam_order = 256;
        TEST_ASSERT(atcp_handshake_downgrade(&A) == ATCP_TRUE, "256 downgrade ok");
        TEST_ASSERT(A.negotiated.qam_order == 64, "256 -> 64 direct");
    }

    TEST_SUMMARY();
}
```

注意：第 5 步后 `len` 被置 0，而 `process` 校验 `msg_in_len < 14` 会拒绝，因此第 6 步起一律显式传 14（与 atcp.c 一致）。

- [ ] **Step 2: 注册到 CMake**（`TEST_SOURCES` 追加 `test_handshake`）
- [ ] **Step 3: 构建并运行**

```powershell
cmake --build build_dbg --target test_handshake
.\build_dbg\lib\tests\test_handshake.exe
```

预期：`0 failed`。若状态机推进与预期不符，对照 `lib/src/atcp.c:1032-1067` 的真实驱动逻辑核对。

---

### Task 7: 全量回归 + 分块提交

**Files:** 无新增

- [ ] **Step 1: 全量构建**

```powershell
cmake --build build_dbg
```

预期：构建成功，无新警告（与既有代码同等级）。

- [ ] **Step 2: 运行全部 18 个测试**

```powershell
ctest --test-dir build_dbg --output-on-failure
```

预期：`100% tests passed, 0 tests failed out of 18`。任何既有测试回归都必须先修复再提交。

- [ ] **Step 3: 提交测试块**

```powershell
git add lib/tests/test_agc.c lib/tests/test_diff_signal.c lib/tests/test_cfo.c lib/tests/test_sfo.c lib/tests/test_heartbeat.c lib/tests/test_handshake.c lib/tests/CMakeLists.txt
git commit -m "test(core): 补齐物理层agc/cfo/sfo/diff_signal与链路层heartbeat/handshake单元测试"
```

- [ ] **Step 4: 如有源码修复，单独提交**

仅当 Task 1-6 中修复了 `lib/src/` 源码时执行：

```powershell
git add <修复的源码文件>
git commit -m "fix(core): 修复单测暴露的<模块>缺陷：<一句话说明>"
```

- [ ] **Step 5: 最终验证**

```powershell
git status
ctest --test-dir build_dbg --output-on-failure
```

预期：工作区仅剩与本任务无关的既有未跟踪/修改文件；18/18 测试通过。
