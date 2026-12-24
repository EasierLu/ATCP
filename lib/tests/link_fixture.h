#ifndef ATCP_TEST_LINK_FIXTURE_H
#define ATCP_TEST_LINK_FIXTURE_H

/* 双端顺序 tick 的确定性内存信道。每个测试进程独占自己的时钟和 FIFO。 */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <math.h>

#include "atcp/atcp.h"
#include "atcp/config.h"
#include "test_platform.h"
#include "atcp/types.h"
#include "link/frame.h"
#include "physical/diff_signal.h"

static int g_pass = 0, g_fail = 0;
#define CHECK(cond, msg) do { \
    if (cond) { g_pass++; printf("  [PASS] %s\n", msg); } \
    else { g_fail++; printf("  [FAIL] %s\n", msg); } \
} while (0)

/* ================= 虚拟时钟 + 信道速率预算 ================= */
static uint32_t g_now_ms = 0;
#define STEP_MS 10
/* 真实感速率限制（可调）：设大值=整帧交付(近似 TCP 传输，接收端一次读到整帧)。 */
#define TICK_BUDGET (1 << 30)
static int g_bud_a2b, g_bud_b2a;
static int g_rate_limit = 0;   /* >0: 每 tick 每方向最多传输的样本数(实时限速)；0=整帧不限速 */
static long g_tx_a2b = 0;       /* A->B 已传输的单声道样本数(按空口时间计吞吐) */
#define MP_HIST 48   /* 多径 FIR 历史长度（应 > 最大抽头延迟） */

/* ================= 浮点 FIFO ================= */
#define FIFO_CAP (1 << 20)
typedef struct { float *buf; int head, tail; } fifo_t;
static void fifo_init(fifo_t *f) { f->buf = (float *)malloc(sizeof(float) * FIFO_CAP); if (!f->buf) exit(1); f->head = f->tail = 0; }
static void fifo_free(fifo_t *f) { free(f->buf); f->buf = NULL; }
static inline void fifo_clear(fifo_t *f) { f->head = f->tail = 0; }
static void fifo_push(fifo_t *f, const float *s, int n)
{
    for (int i = 0; i < n; i++) {
        int nt = (f->tail + 1) % FIFO_CAP;
        if (nt == f->head) { fprintf(stderr, "test FIFO overflow\n"); exit(1); }
        f->buf[f->tail] = s[i];
        f->tail = nt;
    }
}
static int fifo_pop(fifo_t *f, float *s, int n)
{
    int i = 0;
    while (i < n && f->head != f->tail) { s[i++] = f->buf[f->head]; f->head = (f->head + 1) % FIFO_CAP; }
    return i;
}

/* ================= 信道（双向 FIFO + 损伤） ================= */
typedef struct {
    fifo_t a2b, b2a;   /* 单声道基带 */
    double snr_db;     /* AWGN 目标 SNR；>=100 视为无噪 */
    int blackout;      /* 1 = 两方向均丢弃（模拟完全断链） */
    int block_a2b;     /* 1 = 仅阻断 A->B */
    int block_b2a;     /* 1 = 仅阻断 B->A */
    uint32_t rng;
    /* 多径 FIR（频率选择性），各方向独立历史 */
    int mp_n; int mp_delay[8]; double mp_gain[8];
    float mp_hist_a2b[MP_HIST], mp_hist_b2a[MP_HIST];
    /* 幅度失真 */
    int dist_en; double gain_lin, clip;
    /* 瑞利慢衰落（乘性包络），各方向独立时间 */
    int fade_en; double doppler; double fade_t_a2b, fade_t_b2a;
} channel_t;

static float gauss(channel_t *ch)
{
    ch->rng = ch->rng * 1664525u + 1013904223u; float u1 = ((ch->rng >> 8) & 0xFFFFFF) / (float)0x1000000;
    ch->rng = ch->rng * 1664525u + 1013904223u; float u2 = ((ch->rng >> 8) & 0xFFFFFF) / (float)0x1000000;
    if (u1 < 1e-7f) u1 = 1e-7f;
    return sqrtf(-2.0f * logf(u1)) * cosf(6.2831853f * u2);
}
static void apply_multipath(channel_t *ch, float *mono, int n, int is_a)
{
    if (ch->mp_n <= 1) return;   /* 仅直达径 → 无多径 */
    float *hist = is_a ? ch->mp_hist_a2b : ch->mp_hist_b2a;
    static float ybuf[65536];
    for (int i = 0; i < n; i++) {
        double acc = 0;
        for (int k = 0; k < ch->mp_n; k++) {
            int j = i - ch->mp_delay[k];
            float x = (j >= 0) ? mono[j] : hist[MP_HIST + j];
            acc += ch->mp_gain[k] * x;
        }
        ybuf[i] = (float)acc;
    }
    if (n >= MP_HIST) memcpy(hist, mono + (n - MP_HIST), MP_HIST * sizeof(float));
    else { memmove(hist, hist + n, (MP_HIST - n) * sizeof(float)); memcpy(hist + (MP_HIST - n), mono, (size_t)n * sizeof(float)); }
    memcpy(mono, ybuf, (size_t)n * sizeof(float));
}

static double fade_env(double t, double fd)
{
    /* Jakes 正弦和法，N=8 振荡器 → 瑞利包络，归一化到单位均值功率 */
    const int N = 8;
    double I = 0, Q = 0;
    for (int nn = 0; nn < N; nn++) {
        double theta = 6.28318530718 * (nn + 1) / (4 * N + 2);
        double phi   = 6.28318530718 * ((nn * 37 + 11) % N) / N;
        double w = 6.28318530718 * fd * cos(theta);
        I += cos(w * t + phi);
        Q += sin(w * t + phi);
    }
    return sqrt((I * I + Q * Q) / N);
}

static void impair(channel_t *ch, float *mono, int n, int is_a)
{
    apply_multipath(ch, mono, n, is_a);   /* 多径（线性时不变） */

    /* 噪声底噪参考功率：取衰落前(未衰落)信号功率，使深衰落时有效 SNR 正确下降 */
    double refp = 0; for (int i = 0; i < n; i++) refp += (double)mono[i] * mono[i];
    refp /= (n > 0 ? n : 1);

    if (ch->fade_en && ch->doppler > 0) {   /* 瑞利慢衰落（乘性包络） */
        double *tp = is_a ? &ch->fade_t_a2b : &ch->fade_t_b2a;
        double dt = 1.0 / 44100.0;
        for (int i = 0; i < n; i++) mono[i] = (float)(mono[i] * fade_env(*tp + i * dt, ch->doppler));
        *tp += n * dt;
    }
    if (ch->dist_en) {                      /* 幅度失真：增益 + tanh 软削波 */
        double c = ch->clip;
        for (int i = 0; i < n; i++) {
            float v = (float)(mono[i] * ch->gain_lin);
            if (c > 0) v = (float)(c * tanh(v / c));
            mono[i] = v;
        }
    }
    if (ch->snr_db < 100.0 && refp >= 1e-12) {  /* AWGN：噪声底噪相对未衰落功率固定 */
        double npow = refp / pow(10.0, ch->snr_db / 10.0);
        float nstd = (float)sqrt(npow);
        for (int i = 0; i < n; i++) mono[i] += nstd * gauss(ch);
    }
}

/* ================= 端点 ================= */
typedef struct { channel_t *ch; int is_a; } endpoint_t;

static uint32_t cb_time(void *ud) { (void)ud; return g_now_ms; }

static int cb_write(const float *s, int n, int ch_count, void *ud)
{
    endpoint_t *ep = (endpoint_t *)ud; channel_t *ch = ep->ch;
    if (n <= 0) return 0;
    static float mono[65536];
    if (n > 65536) n = 65536;
    if (ch_count == 1) memcpy(mono, s, sizeof(float) * (size_t)n);
    else atcp_diff_decode_interleaved(s, n, mono);   /* 交错立体声 -> 单声道基带 */
    int blocked = ch->blackout || (ep->is_a ? ch->block_a2b : ch->block_b2a);
    if (blocked) return n;   /* 阻断：假装已发送但丢弃（模拟信道中断） */
    int *bud = ep->is_a ? &g_bud_a2b : &g_bud_b2a;
    int allow = n; if (allow > *bud) allow = *bud; if (allow < 0) allow = 0;
    if (allow > 0) {
        impair(ch, mono, allow, ep->is_a);
        fifo_push(ep->is_a ? &ch->a2b : &ch->b2a, mono, allow);
        *bud -= allow;
        if (ep->is_a) g_tx_a2b += allow;
    }
    return allow;   /* 部分写入：实例保留剩余下 tick 继续（背压） */
}

static int cb_read(float *s, int n, int ch_count, void *ud)
{
    (void)ch_count;
    endpoint_t *ep = (endpoint_t *)ud; channel_t *ch = ep->ch;
    fifo_t *f = ep->is_a ? &ch->b2a : &ch->a2b;
    return fifo_pop(f, s, n);
}

/* ================= 测试基础设施 ================= */

static atcp_config_t fast_cfg(void)
{
    atcp_config_t cfg = atcp_config_default();
    /* 加速重连相关时序，便于测试（不改变协议逻辑） */
    cfg.heartbeat_interval_ms = 500;
    cfg.heartbeat_timeout_ms  = 2000;
    cfg.reconnect_backoff_ms    = 300;
    cfg.reconnect_max_attempts  = 30;
    return cfg;
}

/* 推进一个 tick：重置本 tick 的信道预算 + 时间 + 依次驱动两实例 */
static void tick_both(atcp_instance_t *a, atcp_instance_t *b)
{
    int lim = (g_rate_limit > 0) ? g_rate_limit : TICK_BUDGET;
    g_bud_a2b = lim; g_bud_b2a = lim;
    /* 限速时，虚拟时钟按空口时间(样本/采样率)推进，使 ARQ 超时与真实 RTT 一致；否则用 STEP_MS */
    g_now_ms += (g_rate_limit > 0) ? (uint32_t)((long)g_rate_limit * 1000 / 44100) : STEP_MS;
    atcp_status_t ra = atcp_tick(a), rb = atcp_tick(b);
    if ((ra != ATCP_OK && ra != ATCP_ERR_TIMEOUT) || (rb != ATCP_OK && rb != ATCP_ERR_TIMEOUT)) {
        fprintf(stderr, "unexpected tick error at %u ms: %d / %d\n", g_now_ms, ra, rb);
        exit(1);
    }
}

static inline void run(atcp_instance_t *a, atcp_instance_t *b, int ticks)
{
    for (int i = 0; i < ticks; i++) {
        tick_both(a, b);
    }
}

/* 运行直到双方 CONNECTED 或超时，返回所用 tick 数（-1=超时） */
static int wait_connected(atcp_instance_t *a, atcp_instance_t *b, int max_ticks)
{
    for (int i = 0; i < max_ticks; i++) {
        tick_both(a, b);
        if (atcp_get_state(a) == ATCP_STATE_CONNECTED &&
            atcp_get_state(b) == ATCP_STATE_CONNECTED)
            return i + 1;
    }
    return -1;
}

typedef struct {
    channel_t ch;
    endpoint_t epA, epB;
    atcp_platform_t pa, pb;
    atcp_instance_t *a, *b;
} pair_t;

static void pair_make_ex(pair_t *P, double snr_db, const atcp_config_t *upper, const atcp_config_t *lower,
                         int (*read_samples)(float *, int, int, void *))
{
    memset(P, 0, sizeof(*P));
    fifo_init(&P->ch.a2b); fifo_init(&P->ch.b2a);
    P->ch.snr_db = snr_db; P->ch.blackout = 0; P->ch.rng = 0x12345678u;
    P->epA.ch = &P->ch; P->epA.is_a = 1;
    P->epB.ch = &P->ch; P->epB.is_a = 0;

    memset(&P->pa, 0, sizeof(P->pa));
    P->pa.audio_write = cb_write; P->pa.audio_read = read_samples; P->pa.get_time_ms = cb_time; P->pa.user_data = &P->epA;
    memset(&P->pb, 0, sizeof(P->pb));
    P->pb.audio_write = cb_write; P->pb.audio_read = read_samples; P->pb.get_time_ms = cb_time; P->pb.user_data = &P->epB;

    P->pa.allocate = P->pb.allocate = test_allocate;
    P->pa.deallocate = P->pb.deallocate = test_deallocate;
    P->a = atcp_create(upper, &P->pa);
    P->b = atcp_create(lower, &P->pb);
    if (!P->a || !P->b || atcp_connect(P->a) != ATCP_OK || atcp_accept(P->b) != ATCP_OK) {
        fprintf(stderr, "failed to set up link fixture\n");
        exit(1);
    }
}

static void pair_make_config(pair_t *P, double snr_db, atcp_config_t cfg)
{
    pair_make_ex(P, snr_db, &cfg, &cfg, cb_read);
}

static inline void pair_make(pair_t *P, double snr_db)
{
    pair_make_config(P, snr_db, fast_cfg());
}

static void pair_free(pair_t *P)
{
    atcp_destroy(P->a); atcp_destroy(P->b);
    fifo_free(&P->ch.a2b); fifo_free(&P->ch.b2a);
}

/* 连续小块读取，逐字节比较。只统计收帧数无法发现重复、丢失或错序。 */
static int read_and_compare(atcp_instance_t *rx, const uint8_t *expected, size_t size, size_t *pos)
{
    uint8_t buf[73];
    size_t got;
    while (atcp_recv(rx, buf, sizeof(buf), &got) == ATCP_OK) {
        if (!got || got > size - *pos || memcmp(expected + *pos, buf, got) != 0) return 0;
        *pos += got;
    }
    return 1;
}

#endif
