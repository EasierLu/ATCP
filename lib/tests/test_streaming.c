/* 可复现的分段读写回归。把 FFT、前缀、训练和 RS 尺寸变化与真实短写叠加。 */
#include "link_fixture.h"
#include "modulation/qam.h"

static uint32_t split_rng;

static int split_read(float *s, int n, int channels, void *ud)
{
    split_rng = 1664525u * split_rng + 1013904223u;
    int chunk = (int)(split_rng >> 21);
    if ((split_rng & 15) == 0) chunk = 0;
    if ((split_rng & 15) == 1) chunk = 1;
    return cb_read(s, n > chunk ? chunk : n, channels, ud);
}

static int split_case(atcp_config_t cfg, int length, uint32_t seed)
{
    uint8_t down[ATCP_MAX_SEND_BYTES], up[ATCP_MAX_SEND_BYTES];
    pair_t p;
    size_t a = 0, b = 0;
    split_rng = seed;
    g_now_ms = UINT32_MAX - 115;
    g_rate_limit = 441;
    for (int i = 0; i < length; i++) {
        down[i] = (uint8_t)(i * 51 + i / 13);
        up[i] = (uint8_t)(i * 37 + i / 23);
    }
    atcp_config_t peer = cfg;
    peer.tx_channels = 1;
    pair_make_ex(&p, 200, &cfg, &peer, split_read);
    int setup = wait_connected(p.a, p.b, 2000);
    int valid = setup > 0 &&
                atcp_send(p.a, down, (size_t)length) == ATCP_OK &&
                atcp_send(p.b, up, (size_t)length) == ATCP_OK;
    for (int i = 0; i < 40000 && valid && (a < (size_t)length || b < (size_t)length); i++) {
        tick_both(p.a, p.b);
        valid = read_and_compare(p.a, up, (size_t)length, &a) && read_and_compare(p.b, down, (size_t)length, &b) &&
                atcp_get_state(p.a) == ATCP_STATE_CONNECTED && atcp_get_state(p.b) == ATCP_STATE_CONNECTED;
    }
    atcp_stats_t sa = atcp_get_stats(p.a), sb = atcp_get_stats(p.b);
    int ok = valid && a == (size_t)length && b == (size_t)length && !sa.reconnect_count && !sb.reconnect_count;
    if (!ok) {
        atcp_diagnostics_t da, db;
        atcp_get_diagnostics(p.a, &da);
        atcp_get_diagnostics(p.b, &db);
        printf("FAIL seed=%u fft=%d cp=%d lo=%d hi=%d train=%d rs=%d q=%d setup=%d pos=%zu/%zu n=%d retx=%u/%u reconn=%u/%u sync=%u/%u hs=%u/%u err=%d/%d\n",
               seed, cfg.n_fft, cfg.cp_len, cfg.sub_low, cfg.sub_high, cfg.n_train, cfg.rs_nsym, cfg.qam_order, setup, a, b, length,
               sa.retransmit_count, sb.retransmit_count, sa.reconnect_count, sb.reconnect_count,
               da.sync_failures, db.sync_failures,
               da.handshake_failures, db.handshake_failures, da.last_error, db.last_error);
    }
    pair_free(&p);
    g_rate_limit = 0;
    return ok;
}

/* 组合覆盖 64..1024 点、最窄可用载波数和频带端点，以及 1..208 字节校验。 */
static int matrix_case(int seed)
{
    const int parity[] = { 1, 2, 12, 24, 48, 89, 147, 163, 206, 207, 208 };
    atcp_config_t cfg = atcp_config_default();
    cfg.n_fft = 64 << (seed % 5);
    int limit = cfg.n_fft > 512 ? 256 : cfg.n_fft / 2 - 1;
    int subs = 17 + (seed * 1337) % (limit - 16);
    if (seed % 7 == 0) subs = 17;
    if (seed % 7 == 1) subs = limit;
    cfg.sub_low = 1 + (seed * 17) % (cfg.n_fft / 2 - subs);
    cfg.sub_high = cfg.sub_low + subs - 1;
    switch (seed % 6) {
    case 0: cfg.cp_len = 1; break;
    case 1: cfg.cp_len = cfg.n_fft; break;
    case 2: cfg.cp_len = cfg.n_fft / 2; break;
    default: cfg.cp_len = 1 + seed * 7 % cfg.n_fft; break;
    }
    cfg.n_train = 1 + (seed * 2111) % 4;
    cfg.rs_nsym = parity[(seed * 13) % 11];
    cfg.train_seed = (uint32_t)seed * 17u;
    cfg.qam_order = atcp_qam_order(seed % ATCP_QAM_ORDERS);
    cfg.adaptive_modulation = 0;
    cfg.max_qam_order = 4096;
    cfg.lead_in = (seed * 171) % 4072;
    cfg.lead_out = (seed * 139) % 441;
    cfg.max_codewords = 1 + seed % 3;
    cfg.pilot_interval = seed % 13;
    cfg.window_size = (seed * 3) % 257;
    return split_case(cfg, 1 + (seed * 153) % 875, (uint32_t)seed);
}

/* 即使平台始终可写，长训练也要让出调度，并在下一轮从原位置继续。 */
static int long_training(void)
{
    atcp_config_t cfg = atcp_config_default();
    cfg.n_fft = 64;
    cfg.cp_len = 16;
    cfg.sub_high = 31;
    size_t bytes = atcp_memory_required(&cfg);
    cfg.n_train = 131;
    if (!bytes || atcp_memory_required(&cfg) != bytes) return 0;
    pair_t p;
    pair_make_config(&p, 200, cfg);
    tick_both(p.a, p.b);
    atcp_diagnostics_t d;
    int ok = atcp_get_diagnostics(p.a, &d) == ATCP_OK &&
             !d.control_bursts && d.control_samples == 128u * 80 &&
             wait_connected(p.a, p.b, 100) > 0;
    pair_free(&p);
    return ok;
}

int main(int argc, char **argv)
{
    int full = argc == 2 && !strcmp(argv[1], "matrix");
    if (argc != 1 && !full) return 2;
    int total = full ? 10512 : 64;
    int failed = 0;
    for (int seed = 0; seed < total; seed++) {
        if (!matrix_case(seed)) failed++;
    }
    printf("streaming cases=%d failures=%d\n", total, failed);
    CHECK(!failed, "irregular reads, mixed channels, timer wrap and exact duplex bytes");
    CHECK(long_training(), "long training yields across ticks with constant memory");
    atcp_config_t cfg = atcp_config_default();
    cfg.qam_order = cfg.max_qam_order = 2048;
    cfg.adaptive_modulation = 0;
    cfg.lead_in = 3 * (cfg.n_fft + cfg.cp_len) - 1;
    CHECK(split_case(cfg, ATCP_MAX_SEND_BYTES, 2026), "maximum submission across a ring boundary");
    return g_fail || !g_pass;
}
