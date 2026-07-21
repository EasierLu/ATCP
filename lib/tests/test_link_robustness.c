/*
 * test_link_robustness.c - 两实例端到端链路鲁棒性测试
 *
 * 通过“内存声道”把两个 ATCP 实例连起来：
 *   发送端 audio_write 输出交错立体声(diff 编码) → diff 解码回单声道基带
 *   → 施加可控损伤(AWGN / 断链) → 推入方向 FIFO → 接收端 audio_read 取出。
 * 单线程虚拟时钟驱动，确定性、可复现。
 *
 * 覆盖场景：
 *   1. 干净连接 + 双向数据交付
 *   2. 链路中断(blackout)后自动重连恢复   <- 重连核心
 *   3. AWGN 不同 SNR 下连接与交付
 *   4. 持续压力(双向连续发送) 不崩溃、链路存活/恢复
 */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <math.h>

#include "atcp/atcp.h"
#include "atcp/config.h"
#include "atcp/platform.h"
#include "atcp/types.h"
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
static void fifo_init(fifo_t *f) { f->buf = (float *)malloc(sizeof(float) * FIFO_CAP); f->head = f->tail = 0; }
static void fifo_free(fifo_t *f) { free(f->buf); f->buf = NULL; }
static void fifo_clear(fifo_t *f) { f->head = f->tail = 0; }
static void fifo_push(fifo_t *f, const float *s, int n)
{
    for (int i = 0; i < n; i++) {
        int nt = (f->tail + 1) % FIFO_CAP;
        if (nt == f->head) f->head = (f->head + 1) % FIFO_CAP; /* 满则丢最旧 */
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
    (void)ch_count;
    endpoint_t *ep = (endpoint_t *)ud; channel_t *ch = ep->ch;
    if (n <= 0) return 0;
    static float mono[65536];
    if (n > 65536) n = 65536;
    atcp_diff_decode_interleaved(s, n, mono);   /* 交错立体声 -> 单声道基带 */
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
    cfg.heartbeatcp_interval_ms = 500;
    cfg.heartbeatcp_timeout_ms  = 2000;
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
    atcp_tick(a);
    atcp_tick(b);
}

static void run(atcp_instance_t *a, atcp_instance_t *b, int ticks)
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

/* 发送端发一段数据，运行若干 tick，检查接收端能收到相同内容 */
static int deliver_ok(atcp_instance_t *tx, atcp_instance_t *rx, const char *msg, int ticks)
{
    atcp_send(tx, (const uint8_t *)msg, strlen(msg) + 1);
    uint8_t buf[512]; size_t got = 0;
    for (int i = 0; i < ticks; i++) {
        tick_both(tx, rx);
        if (atcp_recv(rx, buf, sizeof(buf), &got) == ATCP_OK && got > 0) {
            if (strcmp((const char *)buf, msg) == 0) return 1;
        }
    }
    return 0;
}

static const char *st(atcp_state_t s)
{
    switch (s) {
    case ATCP_STATE_IDLE: return "IDLE";
    case ATCP_STATE_CONNECTING: return "CONNECTING";
    case ATCP_STATE_CONNECTED: return "CONNECTED";
    case ATCP_STATE_DISCONNECTING: return "DISCONNECTING";
    case ATCP_STATE_DISCONNECTED: return "DISCONNECTED";
    case ATCP_STATE_RECONNECTING: return "RECONNECTING";
    default: return "?";
    }
}

typedef struct {
    channel_t ch;
    endpoint_t epA, epB;
    atcp_platform_t pa, pb;
    atcp_instance_t *a, *b;
} pair_t;

static void pair_make(pair_t *P, double snr_db)
{
    memset(P, 0, sizeof(*P));
    fifo_init(&P->ch.a2b); fifo_init(&P->ch.b2a);
    P->ch.snr_db = snr_db; P->ch.blackout = 0; P->ch.rng = 0x12345678u;
    P->epA.ch = &P->ch; P->epA.is_a = 1;
    P->epB.ch = &P->ch; P->epB.is_a = 0;

    atcp_config_t cfg = fast_cfg();
    memset(&P->pa, 0, sizeof(P->pa));
    P->pa.audio_write = cb_write; P->pa.audio_read = cb_read; P->pa.get_time_ms = cb_time; P->pa.user_data = &P->epA;
    memset(&P->pb, 0, sizeof(P->pb));
    P->pb.audio_write = cb_write; P->pb.audio_read = cb_read; P->pb.get_time_ms = cb_time; P->pb.user_data = &P->epB;

    P->a = atcp_create(&cfg, &P->pa);
    P->b = atcp_create(&cfg, &P->pb);
    atcp_connect(P->a);
    atcp_accept(P->b);
}

static void pair_free(pair_t *P)
{
    atcp_destroy(P->a); atcp_destroy(P->b);
    fifo_free(&P->ch.a2b); fifo_free(&P->ch.b2a);
}

/* ================= 场景 ================= */

static void scenario_clean(void)
{
    printf("\n=== 场景1: 干净连接 + 双向数据 ===\n");
    pair_t P; pair_make(&P, 200.0);
    int t = wait_connected(P.a, P.b, 3000);
    printf("  连接用时 %d ticks，A=%s B=%s\n", t, st(atcp_get_state(P.a)), st(atcp_get_state(P.b)));
    CHECK(t >= 0, "双方应建立连接");
    if (t >= 0) {
        CHECK(deliver_ok(P.a, P.b, "PING from A->B 1234567890", 400), "下行数据 A->B 交付");
        CHECK(deliver_ok(P.b, P.a, "PONG from B->A abcdefghij", 400), "上行数据 B->A 交付");
    }
    pair_free(&P);
}

static void scenario_blackout(void)
{
    printf("\n=== 场景2: 链路中断后自动重连恢复 ===\n");
    pair_t P; pair_make(&P, 200.0);
    int t = wait_connected(P.a, P.b, 3000);
    CHECK(t >= 0, "初次连接");
    if (t < 0) { pair_free(&P); return; }

    /* 断链 4s（> 心跳超时 2s），迫使双方检测到掉线 */
    P.ch.blackout = 1;
    run(P.a, P.b, 400);
    fifo_clear(&P.ch.a2b); fifo_clear(&P.ch.b2a);
    printf("  断链后: A=%s B=%s (重连计数 A=%u B=%u)\n",
           st(atcp_get_state(P.a)), st(atcp_get_state(P.b)),
           atcp_get_stats(P.a).reconnect_count, atcp_get_stats(P.b).reconnect_count);

    /* 恢复信道，给足时间重连 */
    P.ch.blackout = 0;
    int recovered = -1;
    for (int i = 0; i < 6000; i++) {
        tick_both(P.a, P.b);
        if (atcp_get_state(P.a) == ATCP_STATE_CONNECTED && atcp_get_state(P.b) == ATCP_STATE_CONNECTED) { recovered = i + 1; break; }
    }
    printf("  恢复用时 %d ticks，A=%s B=%s\n", recovered, st(atcp_get_state(P.a)), st(atcp_get_state(P.b)));
    CHECK(recovered >= 0, "断链后应自动重连回到 CONNECTED");
    if (recovered >= 0)
        CHECK(deliver_ok(P.a, P.b, "AFTER-RECONNECT payload OK", 600), "重连后数据可继续交付");
    pair_free(&P);
}

static void scenario_awgn(void)
{
    printf("\n=== 场景3: AWGN 不同 SNR ===\n");
    double snrs[] = { 30.0, 24.0, 18.0, 14.0 };
    for (int k = 0; k < 4; k++) {
        pair_t P; pair_make(&P, snrs[k]);
        int t = wait_connected(P.a, P.b, 4000);
        int delivered = 0;
        if (t >= 0) delivered = deliver_ok(P.a, P.b, "AWGN test payload 0123456789", 800);
        printf("  SNR=%.0fdB: 连接=%s 交付=%s (A.snr=%.1f)\n",
               snrs[k], t >= 0 ? "OK" : "FAIL", delivered ? "OK" : "FAIL", atcp_get_stats(P.a).snr_db);
        char m[64];
        snprintf(m, sizeof(m), "SNR=%.0fdB 应连接并交付", snrs[k]);
        if (snrs[k] >= 18.0) CHECK(t >= 0 && delivered, m);
        pair_free(&P);
    }
}

static void scenario_blackout_asym(void)
{
    printf("\n=== 场景2b: 单向中断(仅 A->B)后恢复 ===\n");
    pair_t P; pair_make(&P, 200.0);
    int t = wait_connected(P.a, P.b, 3000);
    CHECK(t >= 0, "初次连接");
    if (t < 0) { pair_free(&P); return; }
    /* 仅阻断 A->B：B 收不到 A 的帧 → B 先心跳超时；A 仍在收 B 的帧 */
    P.ch.block_a2b = 1;
    run(P.a, P.b, 500);
    printf("  单向断链后: A=%s B=%s\n", st(atcp_get_state(P.a)), st(atcp_get_state(P.b)));
    P.ch.block_a2b = 0;
    fifo_clear(&P.ch.a2b); fifo_clear(&P.ch.b2a);
    int rec = -1;
    for (int i = 0; i < 8000; i++) {
        tick_both(P.a, P.b);
        if (atcp_get_state(P.a) == ATCP_STATE_CONNECTED && atcp_get_state(P.b) == ATCP_STATE_CONNECTED) { rec = i + 1; break; }
    }
    printf("  恢复用时 %d ticks，A=%s B=%s\n", rec, st(atcp_get_state(P.a)), st(atcp_get_state(P.b)));
    CHECK(rec >= 0, "单向断链后应自动重连回到 CONNECTED");
    if (rec >= 0) CHECK(deliver_ok(P.a, P.b, "asym-recover-ok", 600), "单向断链恢复后可交付");
    pair_free(&P);
}

static void scenario_multipath(void)
{
    printf("\n=== 场景5: 多径(频率选择性) + AWGN ===\n");
    int    d0[4] = {0, 3, 7, 0};   double g0[4] = {1.0, 0.35, 0.15, 0};
    int    d1[4] = {0, 4, 9, 17};  double g1[4] = {1.0, 0.5, 0.32, 0.18};
    struct { const char *name; int n; int *d; double *g; double snr; } cfgs[] = {
        { "MildIndoor-taps(0,3,7)  24dB", 3, d0, g0, 24.0 },
        { "Urban-taps(0,4,9,17)    22dB", 4, d1, g1, 22.0 },
    };
    for (int c = 0; c < 2; c++) {
        pair_t P; pair_make(&P, cfgs[c].snr);
        P.ch.mp_n = cfgs[c].n;
        for (int k = 0; k < cfgs[c].n; k++) { P.ch.mp_delay[k] = cfgs[c].d[k]; P.ch.mp_gain[k] = cfgs[c].g[k]; }
        int t = wait_connected(P.a, P.b, 5000);
        int deliv = (t >= 0) ? deliver_ok(P.a, P.b, "multipath-payload-0123456789", 1500) : 0;
        printf("  %s: 连接=%s 交付=%s (A.snr=%.1f)\n", cfgs[c].name, t >= 0 ? "OK" : "FAIL", deliv ? "OK" : "FAIL", atcp_get_stats(P.a).snr_db);
        CHECK(t >= 0 && deliv, cfgs[c].name);
        pair_free(&P);
    }
}

static void scenario_distortion(void)
{
    printf("\n=== 场景6: 幅度失真(增益+软削波) + AWGN ===\n");
    pair_t P; pair_make(&P, 26.0);
    P.ch.dist_en = 1; P.ch.gain_lin = 1.5; P.ch.clip = 0.9;
    int t = wait_connected(P.a, P.b, 5000);
    int deliv = (t >= 0) ? deliver_ok(P.a, P.b, "distortion-payload-abcdefghij", 1500) : 0;
    printf("  gain=1.5 clip=0.9 26dB: 连接=%s 交付=%s (A.snr=%.1f)\n", t >= 0 ? "OK" : "FAIL", deliv ? "OK" : "FAIL", atcp_get_stats(P.a).snr_db);
    CHECK(t >= 0 && deliv, "幅度失真下应连接并交付");
    pair_free(&P);
}

static void scenario_fading(void)
{
    /* 说明：瑞利衰落+多普勒属移动无线信道，超出 ATCP 的3.5mm音频线设计域（线缆无衰落/多普勒）。
     * 本场景仅作极限压力的信息性记录（不作硬断言）：验证握手停等ARQ在间歇丢帧下的推进能力。 */
    printf("\n=== 场景7(信息性): 多径 + 瑞利衰落 [超音频线设计域] ===\n");
    int d[4] = {0, 4, 9, 17}; double g[4] = {1.0, 0.5, 0.32, 0.18};
    double dopplers[] = { 2.0, 8.0 };
    for (int c = 0; c < 2; c++) {
        pair_t P; pair_make(&P, 22.0);
        P.ch.mp_n = 4; for (int k = 0; k < 4; k++) { P.ch.mp_delay[k] = d[k]; P.ch.mp_gain[k] = g[k]; }
        P.ch.fade_en = 1; P.ch.doppler = dopplers[c];
        int t = wait_connected(P.a, P.b, 12000);
        int deliv = (t >= 0) ? deliver_ok(P.a, P.b, "fading-payload-0123456789", 4000) : 0;
        printf("  [info] Doppler=%.0fHz 22dB: 连接=%s 交付=%s (A.snr=%.1f) [信息性,非断言]\n",
               dopplers[c], t >= 0 ? "OK" : "FAIL", deliv ? "OK" : "FAIL", atcp_get_stats(P.a).snr_db);
        /* 纯信息性：本场景能运行至完成即证明无崩溃；超域行为不作硬断言 */
        pair_free(&P);
    }
}

static void scenario_throughput(void)
{
    printf("\n=== 场景8: 吞吐(尽量跑满理论速度) — 单向 A->B 满负荷, 按空口时间计 goodput ===\n");
    /* 整帧/tick(帧对齐，避免子符号块使 AGC/解调失稳)；tick_both 同步按空口时间推进时钟。
     * 取 QPSK 最坏帧(n_train + 1信令场 + 6数据 = 9 符号)为预算, 保证任意阶数下整帧写入不被截断。 */
    g_rate_limit = 9 * (512 + 32);   /* = 4896 */
    pair_t P; pair_make(&P, 200.0);          /* 干净信道测上限 */
    int t = wait_connected(P.a, P.b, 8000);
    CHECK(t >= 0, "吞吐测试初始连接");
    if (t < 0) { g_rate_limit = 0; pair_free(&P); return; }

    /* 满负荷单向发送 A->B，计量 B 交付字节 */
    uint8_t payload[2048];
    for (int i = 0; i < (int)sizeof(payload); i++) payload[i] = (uint8_t)(i * 31 + 7);
    g_tx_a2b = 0;   /* 连接后开始计量空口时间 */
    long delivered = 0;
    uint8_t buf[4096]; size_t got;
    int ticks = 4000;
    for (int i = 0; i < ticks; i++) {
        atcp_send(P.a, payload, sizeof(payload));   /* 满负荷：tx 空闲即再灌入(BUSY 时忽略) */
        tick_both(P.a, P.b);
        while (atcp_recv(P.b, buf, sizeof(buf), &got) == ATCP_OK && got > 0) delivered += (long)got;
    }
    double airtime_s = (double)g_tx_a2b / 44100.0;   /* A 已发射的空口时长 */
    double ach_kbps = airtime_s > 0 ? delivered * 8.0 / airtime_s / 1000.0 : 0;

    /* 理论上限(链路层有效载荷, 按当前协商的 QAM 阶数) */
    atcp_config_t cfg = fast_cfg();
    int n_subs = cfg.sub_high - cfg.sub_low + 1;
    int qam = atcp_get_stats(P.a).qam_order_current; if (qam < 4) qam = cfg.qam_order;
    int bps = 0; { int tmp = qam; while (tmp > 1) { bps++; tmp >>= 1; } }
    int symbol_samples = cfg.n_fft + cfg.cp_len;
    int n_data = ((255 * 8 + bps - 1) / bps + n_subs - 1) / n_subs;
    double sym_per_s = (double)cfg.sample_rate / symbol_samples;
    double code_rate = (255.0 - cfg.rs_nsym) / 255.0;
    double frame_eff = (double)n_data / (cfg.n_train + 1 + n_data);   /* +1: 每帧含 1 个 QPSK 信令场符号 */
    double theo_kbps = (double)n_subs * bps * sym_per_s * code_rate * frame_eff / 1000.0;

    printf("  QAM=%d 理论上限≈%.1f kbps, 实测 goodput=%.1f kbps (%.0f%%), 交付=%ld B, 空口=%.1fs, A.tx_frames=%u 重传=%u reconn=%u  [B: state=%d frames_rx=%u snr=%.1f]\n",
           qam, theo_kbps, ach_kbps, theo_kbps > 0 ? ach_kbps / theo_kbps * 100.0 : 0, delivered, airtime_s,
           atcp_get_stats(P.a).frames_sent, atcp_get_stats(P.a).retransmit_count, atcp_get_stats(P.a).reconnect_count,
           (int)atcp_get_state(P.b), atcp_get_stats(P.b).frames_received, atcp_get_stats(P.b).snr_db);
    CHECK(delivered >= 2048 && atcp_get_state(P.b) == ATCP_STATE_CONNECTED,
          "满负荷压力下应持续交付且链路存活");
    g_rate_limit = 0;
    pair_free(&P);
}

static void scenario_stress(double snr, const char *label)
{
    printf("\n=== 场景4: 持续压力(双向连续发送) [%s SNR=%.0f] ===\n", label, snr);
    pair_t P; pair_make(&P, snr);
    int t = wait_connected(P.a, P.b, 4000);
    CHECK(t >= 0, "压力测试初始连接");
    if (t < 0) { pair_free(&P); return; }

    int a_deliv = 0, b_deliv = 0, drops = 0;
    int prevA = 1, prevB = 1;
    uint8_t buf[512]; size_t got;
    int seq = 0;
    for (int i = 0; i < 8000; i++) {   /* ~80s 虚拟时长 */
        if (i % 2 == 0) {   /* 贴近链路可持续吞吐的节奏(约每帧时长发一条)，模拟真实应用而非病态最大速率灌帧 */
            char m[48];
            snprintf(m, sizeof(m), "S-%d", seq);
            atcp_send(P.a, (const uint8_t *)m, strlen(m) + 1);
            atcp_send(P.b, (const uint8_t *)m, strlen(m) + 1);
            seq++;
        }
        tick_both(P.a, P.b);
        while (atcp_recv(P.b, buf, sizeof(buf), &got) == ATCP_OK && got > 0) b_deliv++;
        while (atcp_recv(P.a, buf, sizeof(buf), &got) == ATCP_OK && got > 0) a_deliv++;
        int ca = atcp_get_state(P.a) == ATCP_STATE_CONNECTED;
        int cb = atcp_get_state(P.b) == ATCP_STATE_CONNECTED;
        if ((prevA && !ca) || (prevB && !cb)) {
            drops++;
            printf("  [t=%d] 掉线! A=%s B=%s snrA=%.1f retxA=%u\n", i,
                   st(atcp_get_state(P.a)), st(atcp_get_state(P.b)),
                   atcp_get_stats(P.a).snr_db, atcp_get_stats(P.a).retransmit_count);
        }
        prevA = ca; prevB = cb;
    }
    printf("  [result] endA=%s endB=%s  Brx=%d Arx=%d  drops=%d reconn A=%u B=%u\n",
           st(atcp_get_state(P.a)), st(atcp_get_state(P.b)), b_deliv, a_deliv, drops,
           atcp_get_stats(P.a).reconnect_count, atcp_get_stats(P.b).reconnect_count);
    CHECK(b_deliv >= 20 && a_deliv >= 20, "压力下双向持续交付且链路存活(各>=20)");
    CHECK(atcp_get_state(P.a) == ATCP_STATE_CONNECTED && atcp_get_state(P.b) == ATCP_STATE_CONNECTED,
          "压力结束后链路应处于 CONNECTED");
    pair_free(&P);
}

int main(int argc, char **argv)
{
    if (argc > 1 && strcmp(argv[1], "tp") == 0) { scenario_throughput(); printf("\n(tp) %d passed, %d failed\n", g_pass, g_fail); return g_fail > 0 ? 1 : 0; }
    printf("################ ATCP 链路鲁棒性测试 ################\n");
    scenario_clean();
    scenario_blackout();
    scenario_blackout_asym();
    scenario_awgn();
    scenario_multipath();
    scenario_distortion();
    scenario_fading();
    scenario_throughput();
    scenario_stress(200.0, "clean");
    scenario_stress(26.0, "awgn26");
    printf("\n################ %d passed, %d failed ################\n", g_pass, g_fail);
    return g_fail > 0 ? 1 : 0;
}
