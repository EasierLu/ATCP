/*
 * test_profiles.c - 真实 API 双端档位和采样时钟回归。
 * 默认运行小型矩阵。传入 matrix 跑相同噪声种子和时基的完整对照，CSV 输出至 stdout。
 */
#include "link_fixture.h"
#include "modulation/qam.h"

#define HALF 16
#define RES 1024
#define PI_D 3.14159265358979323846

typedef struct {
    double phase, step;
    float buf[2 * HALF + 441], leftovers[452];
    int rest, adc_bits, adc_gain;
    int started, pos;
    uint32_t tick;
    uint32_t clipped;
} clock_state_t;

static clock_state_t reader[2];
static float coeff[RES + 1][2 * HALF];

/* 测试侧采用 32 抽头窗化 sinc，独立于库内的频域和时域补偿算法。 */
static void init_coeffs(void)
{
    for (int r = 0; r <= RES; r++) {
        double sum = 0;
        for (int j = 0; j < 2 * HALF; j++) {
            double d = j - (HALF - 1) - (double)r / RES;
            double a = PI_D * d, b = a / HALF;
            coeff[r][j] = (float)(d == 0 ? 1 : sin(a) * sin(b) / (a * b));
            sum += coeff[r][j];
        }
        for (int j = 0; j < 2 * HALF; j++) coeff[r][j] = (float)(coeff[r][j] / sum);
    }
}

/* 一次 tick 可能跨越环形队列末尾，分两次或更多次读取同一批样本。
 * 仅按虚拟时钟推进信道，不能让回调调用次数改变采样速率。 */
static int read_continuous(float *s, int n, int c, void *ud)
{
    endpoint_t *ep = (endpoint_t *)ud;
    clock_state_t *r = &reader[ep->is_a];
    if (!r->started || r->tick != g_now_ms) {
        r->started = 1;
        r->tick = g_now_ms;
        r->rest = 441;
    }
    int count = n > r->rest ? r->rest : n;
    int got = cb_read(s, count, c, ud);
    for (int i = got; i < count; i++) s[i] = 0;
    r->rest -= count;
    return count;
}

static int read_clock(float *s, int n, int c, void *ud)
{
    endpoint_t *ep = (endpoint_t *)ud;
    clock_state_t *r = &reader[ep->is_a];
    if (!r->started || r->tick != g_now_ms) {
        if (r->rest) { fprintf(stderr, "undrained clock samples\n"); exit(1); }
        r->started = 1;
        r->tick = g_now_ms;
        r->pos = 0;
        int got = cb_read(r->buf + 2 * HALF, 441, c, ud);
        for (int i = got; i < 441; i++) r->buf[2 * HALF + i] = 0;
        while (r->phase < 441) {
            int k = (int)r->phase;
            int frac = (int)((r->phase - k) * RES + 0.5);
            double sum = 0;
            for (int j = 0; j < 2 * HALF; j++) sum += coeff[frac][j] * r->buf[k + j];
            if (r->rest >= 452) { fprintf(stderr, "clock fixture overflow\n"); exit(1); }
            r->leftovers[r->rest++] = (float)sum;
            r->phase += r->step;
        }
        r->phase -= 441;
        memmove(r->buf, r->buf + 441, 2 * HALF * sizeof(float));
    }
    int out = n < r->rest ? n : r->rest;
    memcpy(s, r->leftovers + r->pos, (size_t)out * sizeof(float));
    r->rest -= out;
    r->pos += out;
    /* 接收端按自身采样时钟取样，再做线性增益、有符号 PCM 饱和与量化。 */
    if (r->adc_bits) {
        float scale = (float)(1 << (r->adc_bits - 1));
        for (int i = 0; i < out; i++) {
            float code = roundf(s[i] * r->adc_gain * scale);
            if (code < -scale) { code = -scale; r->clipped++; }
            if (code >= scale) { code = scale - 1; r->clipped++; }
            s[i] = code / scale;
        }
    }
    return out;
}

typedef struct {
    int ok;
    int order;
    uint32_t retx;
    uint32_t changes;
    float ppm;
    float snr;
    double kbps;
} result_t;

enum { FAST, CONTINUOUS, RESAMPLED };

/* 对两端使用相同的增益和 ADC 位深，可叠加 5 个采样延迟的弱回波。 */
typedef struct { int bits, gain, echo; } front_end_t;

static result_t transfer_case(atcp_config_t cfg, int snr, int seed, int mode, int ppm,
                              int chunk, int count, int duplex, const front_end_t *front)
{
    static uint8_t down[32768], up[32768];
    pair_t p;
    result_t result = {0};
    atcp_diagnostics_t tx = {0}, rx = {0};
    size_t n = (size_t)chunk * count;
    size_t a = 0, b = 0;
    int sent_a = 0, sent_b = 0, valid = 1;
    uint32_t r = 155;
    if (!n || n > sizeof(down)) exit(1);
    for (size_t i = 0; i < n; i++) {
        r = r * 1664525u + 1013904223u;
        down[i] = (uint8_t)(r >> 24);
        r = r * 1664525u + 1013904223u;
        up[i] = (uint8_t)(r >> 24);
    }
    g_now_ms = 0;
    g_rate_limit = 441;
    memset(reader, 0, sizeof(reader));
    reader[0].step = 1.0 / (1 + ppm * 1e-6);
    reader[1].step = 1.0 + ppm * 1e-6;
    if (cfg.qam_order > cfg.max_qam_order) cfg.max_qam_order = cfg.qam_order;
    pair_make_ex(&p, snr, &cfg, &cfg,
                 mode == RESAMPLED ? read_clock : mode == CONTINUOUS ? read_continuous : cb_read);
    if (front) {
        reader[0].adc_bits = reader[1].adc_bits = front->bits;
        reader[0].adc_gain = reader[1].adc_gain = front->gain;
        if (front->echo) {
            p.ch.mp_n = 2;
            p.ch.mp_gain[0] = 1.0;
            p.ch.mp_delay[1] = 5;
            p.ch.mp_gain[1] = 0.12;
        }
    }
    p.ch.rng = 0x12345678u + 19u * (uint32_t)seed;
    int connected = wait_connected(p.a, p.b, 2000);
    uint32_t start = g_now_ms;
    uint32_t progress_a = start, progress_b = start, longest = 0, first = 0;
    if (connected >= 0) {
        for (int i = 0; i < 30000; i++) {
            size_t old_a = a, old_b = b;
            if (sent_a < count && atcp_send(p.a, down + sent_a * chunk, (size_t)chunk) == ATCP_OK)
                sent_a++;
            if (duplex && sent_b < count && atcp_send(p.b, up + sent_b * chunk, (size_t)chunk) == ATCP_OK)
                sent_b++;
            tick_both(p.a, p.b);
            valid = read_and_compare(p.b, down, n, &b) && (!duplex || read_and_compare(p.a, up, n, &a));
            if (duplex && old_a < n && g_now_ms - progress_a > longest) longest = g_now_ms - progress_a;
            if (old_b < n && g_now_ms - progress_b > longest) longest = g_now_ms - progress_b;
            if (b && !first) first = g_now_ms - start;
            if (old_a != a) progress_a = g_now_ms;
            if (old_b != b) progress_b = g_now_ms;
            if (!valid || (b == n && (!duplex || a == n)) ||
                atcp_get_state(p.a) != ATCP_STATE_CONNECTED || atcp_get_state(p.b) != ATCP_STATE_CONNECTED)
                break;
        }
    }
    uint32_t elapsed = g_now_ms - start;
    atcp_stats_t sa = atcp_get_stats(p.a), sb = atcp_get_stats(p.b);
    atcp_get_diagnostics(p.a, &tx);
    atcp_get_diagnostics(p.b, &rx);
    result.ok = valid && b == n && (!duplex || a == n) && !sa.reconnect_count && !sb.reconnect_count;
    result.order = sa.qam_order_current;
    result.retx = sa.retransmit_count + sb.retransmit_count;
    result.changes = tx.rate_changes;
    result.ppm = rx.clock_offset_ppm;
    result.snr = sb.snr_ema;
    result.kbps = elapsed ? b * 8.0 / elapsed : 0.0;
    printf("%d,%d,%d,%d,%d,%d,%d,%d,%d,%d,%zu,%zu,%zu,%d,%u,%u,%u,%u,%u,%.3f,%.2f,%.2f,%u,%u,%d,%d,%d,%u,%d\n",
           cfg.qam_order, cfg.adaptive_modulation, cfg.sub_high - cfg.sub_low + 1, cfg.n_train,
           snr, seed, mode, ppm, chunk, duplex, n, b, a, result.ok, result.retx, elapsed,
           longest, tx.data_bursts, tx.control_bursts, result.kbps, result.snr, result.ppm,
           start, first, reader[0].adc_bits, reader[0].adc_gain, p.ch.mp_n > 1,
           reader[0].clipped + reader[1].clipped, result.order);
    pair_free(&p);
    g_rate_limit = 0;
    return result;
}

static result_t transfer(atcp_config_t cfg, int snr, int seed, int mode, int ppm,
                         int chunk, int count, int duplex)
{
    return transfer_case(cfg, snr, seed, mode, ppm, chunk, count, duplex, NULL);
}

static int run_front_end(void)
{
    int failures = 0;
    atcp_config_t cfg = atcp_config_default();
    cfg.sub_high = 205;
    const int bits[] = {8, 10, 12, 16};
    const int gains[] = {1, 4, 8};
    for (int b = 0; b < 4; b++) {
        for (int g = 0; g < 3; g++) {
            for (int echo = 0; echo <= 1; echo++) {
                front_end_t front = { bits[b], gains[g], echo };
                for (int ppm = -100; ppm <= 100; ppm += 200) {
                    for (int seed = 0; seed < 4; seed++)
                        failures += !transfer_case(cfg, 40, seed, RESAMPLED, ppm, 2048, 8, 1, &front).ok;
                }
            }
        }
    }
    return failures != 0;
}

static int run_matrix(void)
{
    int failures = 0;
    atcp_config_t cfg = atcp_config_default();
    for (int mode = FAST; mode <= CONTINUOUS; mode++) {
        for (int adaptive = 0; adaptive <= 1; adaptive++) {
            cfg.adaptive_modulation = adaptive;
            cfg.qam_order = adaptive ? 16 : 4;
            for (int snr = 12; snr <= 17; snr++)
                for (int seed = 0; seed < 100; seed++)
                    failures += !transfer(cfg, snr, seed, mode, 0, 2048, 8, 0).ok;
        }
    }
    const int offsets[] = {0, 50, 100, 200, -50, -100, -200};
    const int qam[] = {16, 256, 1024, 2048, 4096};
    for (int snr = 30; snr <= 45; snr += 5) {
        for (int i = 0; i < 7; i++) {
            for (int seed = 0; seed < 4; seed++) {
                for (int k = 0; k < 5; k++) {
                    if ((k == 2 && snr < 35) || (k >= 3 && snr < 40)) continue;
                    cfg.adaptive_modulation = k == 0;
                    cfg.qam_order = qam[k];
                    failures += !transfer(cfg, snr, seed, RESAMPLED, offsets[i], 2048, 8, 0).ok;
                }
            }
        }
    }
    return failures != 0;
}

/* 额外扫描覆盖 512 阶、204/227 子载波和双向负载。计时与快速回归相同。 */
static int run_wide_matrix(void)
{
    const int subs[] = { 199, 204, 227 };
    const int orders[] = { 64, 256, 512, 1024, 2048, 4096 };
    const int snr[] = { 24, 30, 35, 35, 40, 40 };
    const int offsets[] = { -200, -100, 0, 100, 200 };
    int failures = 0;
    atcp_config_t cfg = atcp_config_default();
    cfg.adaptive_modulation = 0;
    for (int i = 0; i < 3; i++) {
        cfg.sub_high = cfg.sub_low + subs[i] - 1;
        for (int j = 0; j < 6; j++) {
            cfg.qam_order = orders[j];
            for (int k = 0; k < 5; k++) {
                for (int seed = 0; seed < 4; seed++)
                    failures += !transfer(cfg, snr[j], seed, RESAMPLED, offsets[k], 2048, 8, 1).ok;
            }
        }
    }
    return failures != 0;
}

/* 用绝对偏移生成数据，避免跨块或跨序号回绕的错误被重复载荷掩盖。 */
static uint8_t stream_byte(size_t pos, uint32_t salt)
{
    uint32_t x = (uint32_t)pos + salt;
    x = (x ^ (x >> 16)) * 2654435761u;
    return (uint8_t)(x >> 24);
}

static int pump_stream(atcp_instance_t *tx, atcp_instance_t *rx, size_t *sent,
                       size_t *received, size_t target, uint32_t salt)
{
    uint8_t block[8192], got[73];
    size_t n = 0;
    if (*sent < target) {
        for (size_t i = 0; i < sizeof(block); i++) block[i] = stream_byte(*sent + i, salt);
        atcp_status_t rc = atcp_send(tx, block, sizeof(block));
        if (rc == ATCP_OK) *sent += sizeof(block);
        else if (rc != ATCP_ERR_BUSY) return 0;
    }
    while (atcp_recv(rx, got, sizeof(got), &n) == ATCP_OK) {
        if (n == 0 || n > target - *received) return 0;
        for (size_t i = 0; i < n; i++)
            if (got[i] != stream_byte(*received + i, salt)) return 0;
        *received += n;
    }
    return 1;
}

static int run_soak(void)
{
    const size_t target = 16u << 20;
    size_t sent_a = 0, sent_b = 0, a = 0, b = 0;
    pair_t p;
    atcp_config_t cfg = atcp_config_default();
    cfg.sub_high = 205;
    g_now_ms = UINT32_MAX - 5000;
    g_rate_limit = 441;
    reader[0].step = 1.0 / 1.0001;
    reader[1].step = 1.0001;
    pair_make_ex(&p, 40, &cfg, &cfg, read_clock);
    int valid = wait_connected(p.a, p.b, 1000) >= 0;
    uint32_t start = g_now_ms;
    uint32_t gap_a = start, gap_b = start, longest = 0;
    while (valid && (a < target || b < target)) {
        size_t old_a = a, old_b = b;
        tick_both(p.a, p.b);
        valid = pump_stream(p.a, p.b, &sent_a, &b, target, 1) &&
                pump_stream(p.b, p.a, &sent_b, &a, target, 16777259u);
        if (a != target && g_now_ms - gap_a > longest) longest = g_now_ms - gap_a;
        if (b != target && g_now_ms - gap_b > longest) longest = g_now_ms - gap_b;
        if (a != old_a) gap_a = g_now_ms;
        if (b != old_b) gap_b = g_now_ms;
        if (longest > 5000 || atcp_get_state(p.a) != ATCP_STATE_CONNECTED ||
            atcp_get_state(p.b) != ATCP_STATE_CONNECTED) valid = 0;
    }
    uint32_t elapsed = g_now_ms - start;
    run(p.a, p.b, 100);
    atcp_stats_t up = atcp_get_stats(p.a), down = atcp_get_stats(p.b);
    printf("soak: down=%zu up=%zu words=%u/%u retries=%u/%u reconnects=%u/%u max_gap=%u ms elapsed=%u ms\n",
           b, a, up.frames_received, down.frames_received, up.retransmit_count, down.retransmit_count,
           up.reconnect_count, down.reconnect_count, longest, elapsed);
    valid = valid && up.frames_received > UINT16_MAX && down.frames_received > UINT16_MAX &&
            !up.reconnect_count && !down.reconnect_count && g_now_ms < start;
    pair_free(&p);
    return !valid;
}

static void test_selective_retry(void)
{
    pair_t p;
    atcp_config_t cfg = fast_cfg();
    cfg.adaptive_modulation = 0;
    cfg.sub_high = 205;
    cfg.qam_order = 1024;
    pair_make_config(&p, 200.0, cfg);
    int connected = wait_connected(p.a, p.b, 500);
    uint8_t data[588];
    for (int i = 0; i < 588; i++) data[i] = (uint8_t)(i * 13);
    CHECK(connected >= 0 && atcp_send(p.a, data, sizeof(data)) == ATCP_OK, "aggregate three words");
    g_bud_a2b = TICK_BUDGET;
    atcp_tick(p.a);
    int samples = cfg.n_fft + cfg.cp_len;
    fifo_t *fifo = &p.ch.a2b;
    CHECK((fifo->tail - fifo->head + FIFO_CAP) % FIFO_CAP == 6 * samples,
          "three RS words in three data symbols at 204 carriers");
    /* 第二个数据符号被整个擦掉，首尾两个码字应仍可独立确认。 */
    for (int i = 4 * samples; i < 5 * samples; i++)
        fifo->buf[(fifo->head + i) % FIFO_CAP] = 0;
    size_t n = 0;
    int valid = 1;
    for (int i = 0; i < 400 && n < sizeof(data); i++) {
        tick_both(p.a, p.b);
        if (!read_and_compare(p.b, data, sizeof(data), &n)) { valid = 0; break; }
    }
    run(p.a, p.b, 100);
    atcp_diagnostics_t diag = {0};
    atcp_get_diagnostics(p.b, &diag);
    CHECK(n == sizeof(data) && valid && atcp_get_stats(p.a).retransmit_count == 1 &&
          diag.data_failures == 1 && diag.control_failures == 0, "only damaged word is retransmitted");
    pair_free(&p);
}

static void test_control_loss(void)
{
    pair_t p;
    atcp_config_t cfg = fast_cfg();
    cfg.adaptive_modulation = 0;
    pair_make_config(&p, 200.0, cfg);
    uint8_t data = 7;
    CHECK(wait_connected(p.a, p.b, 500) > 0 && atcp_send(p.a, &data, 1) == ATCP_OK, "single byte");
    tick_both(p.a, p.b);
    int samples = cfg.n_fft + cfg.cp_len;
    atcp_diagnostics_t diag = {0};
    atcp_get_diagnostics(p.a, &diag);
    CHECK(diag.data_samples == 4u * samples, "short data uses one payload symbol");
    fifo_t *fifo = &p.ch.b2a;
    CHECK((fifo->tail - fifo->head + FIFO_CAP) % FIFO_CAP == 5 * samples, "short QPSK ACK");
    for (int i = 3 * samples; i < 5 * samples; i++)
        fifo->buf[(fifo->head + i) % FIFO_CAP] = 0;
    run(p.a, p.b, 200);
    atcp_get_diagnostics(p.a, &diag);
    CHECK(diag.control_failures == 1 && diag.data_failures == 0 &&
          atcp_get_stats(p.a).consecutive_data_failures == 0 &&
          atcp_get_stats(p.b).frames_received == 1, "ACK loss does not penalize data modulation");
    pair_free(&p);
}

static void test_piggyback_loss(void)
{
    pair_t p;
    uint8_t down[64], up[64];
    memset(down, 0x31, sizeof(down));
    memset(up, 0x85, sizeof(up));
    atcp_config_t cfg = atcp_config_default();
    pair_make_config(&p, 200.0, cfg);
    CHECK(wait_connected(p.a, p.b, 500) > 0 && atcp_send(p.a, down, sizeof(down)) == ATCP_OK &&
          atcp_send(p.b, up, sizeof(up)) == ATCP_OK, "simultaneous short messages");
    tick_both(p.a, p.b);
    atcp_diagnostics_t diag;
    atcp_get_diagnostics(p.b, &diag);
    CHECK(diag.piggyback_acks == 1 && diag.last_data_order > 0, "ACK included in reverse DATA");
    fifo_clear(&p.ch.b2a);
    run(p.a, p.b, 250);
    size_t a = 0, b = 0;
    CHECK(read_and_compare(p.a, up, sizeof(up), &a) && read_and_compare(p.b, down, sizeof(down), &b) &&
          a == sizeof(up) && b == sizeof(down), "lost reverse DATA and ACK recover without prefix leakage");
    CHECK(atcp_get_stats(p.a).retransmit_count == 1 && atcp_get_stats(p.b).retransmit_count == 1 &&
          atcp_get_stats(p.a).frames_received == 1 && atcp_get_stats(p.b).frames_received == 1,
          "retries contain only original payload, no duplicated delivery");
    pair_free(&p);
}

static void test_duplex_fairness(void)
{
    pair_t p;
    /* 下行整码字无捎带空间，上行小消息持续占用发送槽。 */
    uint8_t bulk[588 * 40], short_data[64 * 160];
    for (size_t i = 0; i < sizeof(bulk); i++) bulk[i] = (uint8_t)(i * 31);
    for (size_t i = 0; i < sizeof(short_data); i++) short_data[i] = (uint8_t)(i * 73);
    g_rate_limit = 441;
    atcp_config_t cfg = atcp_config_default();
    cfg.lead_in = 173;
    cfg.lead_out = 1267;
    pair_make_config(&p, 200.0, cfg);
    int ok = wait_connected(p.a, p.b, 500) > 0;
    run(p.a, p.b, 10);
    atcp_diagnostics_t tx, rx;
    atcp_get_diagnostics(p.a, &tx);
    atcp_get_diagnostics(p.b, &rx);
    uint64_t control = 2 * 5 * 544 + cfg.lead_in + cfg.lead_out;
    CHECK(ok && tx.control_samples == control && rx.control_samples == control,
          "handshake guard samples written once per direction, including partial writes");
    size_t a = 0, b = 0, sent_a = 0, sent_b = 0;
    uint32_t last_a = g_now_ms, last_b = g_now_ms;
    for (int i = 0; ok && i < 5000 && (a < sizeof(short_data) || b < sizeof(bulk)); i++) {
        size_t prev_a = a, prev_b = b;
        if (sent_a < sizeof(bulk) && atcp_send(p.a, bulk + sent_a, 588) == ATCP_OK) sent_a += 588;
        if (sent_b < sizeof(short_data) && atcp_send(p.b, short_data + sent_b, 64) == ATCP_OK) sent_b += 64;
        tick_both(p.a, p.b);
        ok = read_and_compare(p.a, short_data, sizeof(short_data), &a) &&
             read_and_compare(p.b, bulk, sizeof(bulk), &b);
        if (a != prev_a) last_a = g_now_ms;
        if (b != prev_b) last_b = g_now_ms;
        if ((a < sizeof(short_data) && g_now_ms - last_a > 500) ||
            (b < sizeof(bulk) && g_now_ms - last_b > 500)) ok = 0;
    }
    atcp_get_diagnostics(p.b, &rx);
    CHECK(ok && a == sizeof(short_data) && b == sizeof(bulk) && rx.piggyback_acks > 0,
          "asymmetric duplex progresses in both directions");
    CHECK(!atcp_get_stats(p.a).retransmit_count && !atcp_get_stats(p.b).retransmit_count,
          "standalone ACKs cannot starve queued data");
    pair_free(&p);
    g_rate_limit = 0;
}

static void test_profiles(void)
{
    atcp_config_t cfg = atcp_config_default();
    result_t r;
    cfg.adaptive_modulation = 0;
    for (int i = 0; i < ATCP_QAM_ORDERS; i++) {
        cfg.qam_order = atcp_qam_order(i);
        r = transfer(cfg, 200, 0, FAST, 0, 2048, 16, 0);
        CHECK(r.ok && !r.retx && r.order == cfg.qam_order, "fixed QAM, 32 KiB, no retransmissions");
        if (cfg.qam_order == 256) CHECK(r.kbps > 45, "aggregate throughput");
    }
    cfg.qam_order = 1024;
    cfg.sub_high = 205;
    r = transfer(cfg, 200, 0, FAST, 0, 2048, 16, 0);
    CHECK(r.ok && r.kbps > 54 && !r.retx, "204 carriers at 1024 QAM");
    cfg.n_train = 1;
    cfg.tx_channels = 1;
    r = transfer(cfg, 40, 2, RESAMPLED, 100, 2048, 8, 1);
    CHECK(r.ok && !r.retx, "mono, one training symbol, simultaneous bidirectional");
    cfg = atcp_config_default();
    cfg.window_size = 1;
    r = transfer(cfg, 22, 1, CONTINUOUS, 0, 2048, 8, 0);
    CHECK(r.ok && r.snr > 17 && r.snr < 27, "independent SNR with smoothing disabled");
    cfg = atcp_config_default();
    r = transfer(cfg, 12, 0, CONTINUOUS, 0, 2048, 8, 0);
    CHECK(r.ok && r.order == 4, "weak channel starts with QPSK");
    r = transfer(cfg, 40, 0, FAST, 0, 2048, 8, 0);
    CHECK(r.ok && r.order == 256 && r.changes > 0, "adaptive mode skips equal-cost orders");
    cfg.sub_high = 205;
    r = transfer(cfg, 40, 0, RESAMPLED, 100, 2048, 8, 0);
    CHECK(r.ok && r.order == 1024 && r.changes > 0, "adaptive 1024 on wider profile");
    cfg = atcp_config_default();
    cfg.adaptive_modulation = 0;
    for (int ppm = -200; ppm <= 200; ppm += 100) {
        cfg.qam_order = 4096;
        r = transfer(cfg, 40, 2, RESAMPLED, ppm, 2048, 8, 0);
        CHECK(r.ok && !r.retx && fabs(r.ppm + ppm) < 12, "clock tracking under AWGN");
    }
    cfg = atcp_config_default();
    r = transfer(cfg, 200, 0, FAST, 0, 64, 256, 1);
    CHECK(r.ok && r.kbps > 9 && !r.retx, "short messages, duplex");
    r = transfer(cfg, 200, 0, FAST, 0, 2048, 8, 1);
    CHECK(r.ok && r.kbps > 39 && !r.retx, "bulk messages, duplex");
    cfg.sub_high = 18;
    r = transfer(cfg, 200, 0, CONTINUOUS, 0, 1024, 2, 1);
    CHECK(r.ok && !r.retx, "narrow band timers allow full length responses");
    r = transfer(cfg, 24, 1, RESAMPLED, -150, 1024, 2, 1);
    CHECK(r.ok, "narrow band with noise and clock mismatch");
}

int main(int argc, char **argv)
{
    init_coeffs();
    if (argc == 2 && !strcmp(argv[1], "soak")) return run_soak();
    puts("qam,adaptive,carriers,train,snr,seed,mode,ppm,chunk,duplex,bytes,down,up,ok,retx,ms,max_gap_ms,data_bursts,control_bursts,kbps,snr_ema,rx_ppm,setup_ms,first_ms,adc_bits,gain,echo,clips,final_order");
    if (argc == 2 && !strcmp(argv[1], "matrix")) return run_matrix();
    if (argc == 2 && !strcmp(argv[1], "analog")) return run_front_end();
    if (argc == 2 && !strcmp(argv[1], "wide")) return run_wide_matrix();
    if (argc != 1) {
        fprintf(stderr, "usage: test_profiles [matrix|wide|analog|soak]\n");
        return 2;
    }
    test_profiles();
    test_selective_retry();
    test_control_loss();
    test_piggyback_loss();
    test_duplex_fairness();
    printf("%d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
