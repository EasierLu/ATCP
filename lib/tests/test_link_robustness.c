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
#include "link_fixture.h"
#include "link/handshake.h"
#include "coding/reed_solomon.h"
#include "modulation/burst.h"
#include "modulation/ofdm.h"

/* 发送端发一段数据，运行若干 tick，检查接收端能收到相同内容 */
static int deliver_ok(atcp_instance_t *tx, atcp_instance_t *rx, const char *msg, int ticks)
{
    size_t len = strlen(msg) + 1;
    if (atcp_send(tx, (const uint8_t *)msg, len) != ATCP_OK) return 0;
    uint8_t buf[512]; size_t got = 0;
    for (int i = 0; i < ticks; i++) {
        tick_both(tx, rx);
        if (atcp_recv(rx, buf, sizeof(buf), &got) == ATCP_OK && got > 0) {
            if (got == len && memcmp(buf, msg, len) == 0) return 1;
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
    case ATCP_STATE_DISCONNECTED: return "DISCONNECTED";
    case ATCP_STATE_RECONNECTING: return "RECONNECTING";
    default: return "?";
    }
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

    /* 先推进两端序号，不能只验证从未发过数据的空闲链路。 */
    CHECK(deliver_ok(P.a, P.b, "before outage A", 100), "断链前下行交付");
    CHECK(deliver_ok(P.b, P.a, "before outage B", 100), "断链前上行交付");
    run(P.a, P.b, 10);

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
    if (recovered >= 0) {
        CHECK(deliver_ok(P.a, P.b, "AFTER-RECONNECT payload OK", 600), "重连后数据可继续交付");
        CHECK(deliver_ok(P.b, P.a, "reverse after reconnect", 600), "重连后反向数据可继续交付");
    }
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
    /* 用 QPSK 整帧作每 tick 的采样预算，统计吞吐时仅计实际写出的采样。 */
    atcp_config_t cfg = fast_cfg();
    int symbol_samples = cfg.n_fft + cfg.cp_len;
    cfg.qam_order = 4;
    g_rate_limit = (cfg.n_train + 1 + atcp_frame_calc_ofdm_symbols(255, &cfg)) * symbol_samples;
    pair_t P; pair_make(&P, 200.0);          /* 干净信道测上限 */
    int t = wait_connected(P.a, P.b, 8000);
    CHECK(t >= 0, "吞吐测试初始连接");
    if (t < 0) { g_rate_limit = 0; pair_free(&P); return; }

    /* 满负荷单向发送 A->B，计量 B 交付字节 */
    uint8_t payload[2048];
    for (int i = 0; i < (int)sizeof(payload); i++) payload[i] = (uint8_t)(i * 31 + 7);
    g_tx_a2b = 0;   /* 连接后开始计量空口时间 */
    long delivered = 0;
    int intact = 1;
    uint8_t buf[4096]; size_t got;
    int ticks = 4000;
    for (int i = 0; i < ticks; i++) {
        atcp_send(P.a, payload, sizeof(payload));   /* 满负荷：tx 空闲即再灌入(BUSY 时忽略) */
        tick_both(P.a, P.b);
        while (atcp_recv(P.b, buf, sizeof(buf), &got) == ATCP_OK && got > 0) {
            for (size_t j = 0; j < got; j++) {
                if (buf[j] != payload[((size_t)delivered + j) % sizeof(payload)]) intact = 0;
            }
            delivered += (long)got;
        }
    }
    double airtime_s = (double)g_tx_a2b / 44100.0;   /* A 已发射的空口时长 */
    double ach_kbps = airtime_s > 0 ? delivered * 8.0 / airtime_s / 1000.0 : 0;

    /* 按协商后的聚合上限计算满载帧，包含训练与信令开销。 */
    int qam = atcp_get_stats(P.a).qam_order_current;
    cfg.qam_order = qam;
    atcp_diagnostics_t diag = {0};
    atcp_get_diagnostics(P.a, &diag);
    int words = atcp_frame_word_limit(&cfg, qam, diag.max_codewords);
    int n_data = atcp_frame_calc_ofdm_symbols(255 * words, &cfg);
    int frame_samples = (cfg.n_train + 1 + n_data) * symbol_samples;
    int max_payload = atcp_frame_capacity(&cfg) * words;
    double theo_kbps = max_payload * 8.0 * cfg.sample_rate / frame_samples / 1000.0;

    printf("  QAM=%d 理论上限≈%.1f kbps, 实测 goodput=%.1f kbps (%.0f%%), 交付=%ld B, 空口=%.1fs, A.tx_frames=%u 重传=%u reconn=%u  [B: state=%d frames_rx=%u snr=%.1f]\n",
           qam, theo_kbps, ach_kbps, theo_kbps > 0 ? ach_kbps / theo_kbps * 100.0 : 0, delivered, airtime_s,
           atcp_get_stats(P.a).frames_sent, atcp_get_stats(P.a).retransmit_count, atcp_get_stats(P.a).reconnect_count,
           (int)atcp_get_state(P.b), atcp_get_stats(P.b).frames_received, atcp_get_stats(P.b).snr_db);
    CHECK(delivered >= 2048 && atcp_get_state(P.b) == ATCP_STATE_CONNECTED,
          "满负荷压力下应持续交付且链路存活");
    CHECK(intact && n_data > 0 && ach_kbps <= theo_kbps, "交付字节正确且净吞吐不超过满帧上限");
    g_rate_limit = 0;
    pair_free(&P);
}

static void scenario_slow_reader(void)
{
    pair_t P;
    uint8_t bytes[8192];
    size_t n = 0;
    int valid = 1;
    atcp_diagnostics_t diag = {0};
    g_rate_limit = 441;
    pair_make(&P, 200.0);
    CHECK(wait_connected(P.a, P.b, 500) >= 0, "慢读测试建链");
    for (size_t i = 0; i < sizeof(bytes); i++) bytes[i] = (uint8_t)(i * 19 + i / 251);
    CHECK(atcp_send(P.a, bytes, sizeof(bytes)) == ATCP_OK, "提交满缓冲区");
    run(P.a, P.b, 4000);
    atcp_get_diagnostics(P.a, &diag);
    CHECK(diag.protocol_version == ATCP_PROTOCOL_VERSION && diag.tx_credit == 0 && diag.window_probes > 0,
          "接收暂停 40 秒，零窗口由低频探测维持");
    CHECK(atcp_get_stats(P.a).retransmit_count == 0 && atcp_get_stats(P.a).reconnect_count == 0 &&
          atcp_get_stats(P.b).reconnect_count == 0, "慢读期间无数据重传或重连");
    P.ch.block_b2a = 1;
    valid = read_and_compare(P.b, bytes, sizeof(bytes), &n);
    run(P.a, P.b, 40);  /* 丢弃主动窗口更新及其副本 */
    P.ch.block_b2a = 0;
    for (int i = 0; i < 1400 && valid && n < sizeof(bytes); i++) {
        tick_both(P.a, P.b);
        valid = read_and_compare(P.b, bytes, sizeof(bytes), &n);
    }
    run(P.a, P.b, 100);
    CHECK(valid && n == sizeof(bytes) && read_and_compare(P.b, bytes, sizeof(bytes), &n) &&
          atcp_get_stats(P.a).retransmit_count == 0, "探测恢复丢失的窗口更新，逐字节无重复");
    pair_free(&P);
    g_rate_limit = 0;
}

static void scenario_session_isolation(void)
{
    pair_t P;
    static float old_hello[12000], old_data[12000];
    const uint8_t stale[] = "from previous session";
    size_t n;
    uint8_t buf[64];
    pair_make(&P, 200.0);
    g_bud_a2b = TICK_BUDGET;
    atcp_tick(P.a);
    int nh = fifo_pop(&P.ch.a2b, old_hello, 12000);
    fifo_push(&P.ch.a2b, old_hello, nh);
    CHECK(nh > 0 && wait_connected(P.a, P.b, 500) >= 0, "保存第一轮握手");
    CHECK(atcp_send(P.a, stale, sizeof(stale)) == ATCP_OK, "旧会话提交");
    g_bud_a2b = TICK_BUDGET;
    atcp_tick(P.a);
    int nd = fifo_pop(&P.ch.a2b, old_data, 12000);
    CHECK(nd > 0 && atcp_disconnect(P.a) == ATCP_OK && atcp_connect(P.a) == ATCP_OK &&
          wait_connected(P.a, P.b, 300) >= 0, "主动端独立重启时响应端可安全换会话");
    fifo_push(&P.ch.a2b, old_data, nd);
    fifo_push(&P.ch.a2b, old_hello, nh);
    run(P.a, P.b, 30);
    CHECK(atcp_get_state(P.b) == ATCP_STATE_CONNECTED &&
          atcp_recv(P.b, buf, sizeof(buf), &n) == ATCP_ERR_BUFFER_EMPTY &&
          atcp_get_stats(P.b).frames_received == 0, "旧数据和旧 HELLO 不改变新会话");
    CHECK(deliver_ok(P.a, P.b, "fresh", 100) && deliver_ok(P.b, P.a, "reply", 100),
          "新会话同序号双向交付");
    pair_free(&P);
}

/* 复用真实 HELLO 的训练和信令，替换其正文后重算 CRC、RS 和调制。
 * 这样拒绝未知版本必须发生在握手层，不能靠破坏信号或校验码使测试通过。 */
static int replace_hello_version(float *wave, int count, const atcp_config_t *cfg, uint8_t version)
{
    atcp_frame_plan_t plan;
    atcp_rs_t rs;
    uint8_t msg[ATCP_HS_MSG_SIZE], payload[ATCP_CODEWORD_BYTES], coded[ATCP_CODEWORD_BYTES];
    int samples = atcp_ofdm_symbol_samples(cfg);
    int subs = atcp_ofdm_num_subcarriers(cfg);
    int size, bit = 0, pos = (cfg->n_train + 1) * samples;
    if (!samples || !subs || subs > 256 ||
        atcp_handshake_encode(cfg, 0x12345678u, 0, msg) != ATCP_OK ||
        atcp_frame_plan(cfg, ATCP_BURST_HANDSHAKE, 4, 1, sizeof(msg), 0, &plan) != ATCP_OK ||
        count != pos + samples * plan.data_symbols)
        return 0;
    msg[0] = version;
    if (atcp_frame_build_session(0, ATCP_FRAME_HANDSHAKE, ATCP_HS_HELLO, msg, sizeof(msg), 0,
                                 payload, sizeof(payload), &size) != ATCP_OK ||
        atcp_rs_init(&rs, cfg->rs_nsym) != ATCP_OK ||
        atcp_rs_encode_short(&rs, payload, size, coded, plan.bytes_per_word) != ATCP_OK)
        return 0;
    atcp_burst_scramble(coded, plan.bytes_per_word, plan.signal);
    for (int i = 0; i < plan.data_symbols; i++) {
        atcp_complex_t freq[256];
        int written;
        atcp_burst_map(coded, plan.bytes_per_word, &bit, atcp_qam_profile(4), 0, i, freq, subs);
        if (atcp_ofdm_modulate(freq, subs, cfg, wave + pos, &written) != ATCP_OK ||
            written != samples) return 0;
        for (int j = 0; j < written; j++) wave[pos++] *= cfg->amplitude;
    }
    return bit == plan.bytes_per_word * 8;
}

static void scenario_foreign_version(void)
{
    pair_t P;
    static float hello[12000];
    atcp_config_t cfg = fast_cfg();
    atcp_diagnostics_t diag = {0};
    pair_make_config(&P, 200.0, cfg);
    g_bud_a2b = g_bud_b2a = TICK_BUDGET;
    atcp_tick(P.a);
    int n = fifo_pop(&P.ch.a2b, hello, 12000);
    CHECK(replace_hello_version(hello, n, &cfg, 2), "构造携带协议号 2 的完整握手波形");
    fifo_push(&P.ch.a2b, hello, n);
    CHECK(atcp_tick(P.b) == ATCP_OK && atcp_get_diagnostics(P.b, &diag) == ATCP_OK &&
          diag.last_error == ATCP_ERR_PROFILE && diag.peer_protocol_version == 2 &&
          !diag.protocol_version && !diag.session_id && !diag.negotiated_features &&
          atcp_get_state(P.b) == ATCP_STATE_CONNECTING && P.ch.b2a.head == P.ch.b2a.tail,
          "协议号不符时保留对端版本，不发送应答或建立会话");
    CHECK(wait_connected(P.a, P.b, 100) >= 0 && atcp_get_diagnostics(P.b, &diag) == ATCP_OK &&
          diag.last_error == ATCP_OK && diag.protocol_version == ATCP_PROTOCOL_VERSION &&
          diag.peer_protocol_version == ATCP_PROTOCOL_VERSION && diag.session_id,
          "收到当前版本重试后建链，清除上次握手错误");
    uint32_t session = diag.session_id;
    fifo_push(&P.ch.a2b, hello, n);
    run(P.a, P.b, 10);
    CHECK(atcp_get_diagnostics(P.b, &diag) == ATCP_OK && diag.session_id == session &&
          diag.peer_protocol_version == ATCP_PROTOCOL_VERSION && diag.last_error == ATCP_OK &&
          deliver_ok(P.a, P.b, "current session", 100), "未知版本 HELLO 不覆盖已建立会话的诊断");
    pair_free(&P);
}

static void scenario_profiles(void)
{
    pair_t P;
    atcp_config_t cfg = fast_cfg();
    atcp_config_t other = cfg;
    atcp_diagnostics_t diag = {0}, remote = {0};
    other.sample_rate = 48000;
    pair_make_ex(&P, 200.0, &cfg, &other, cb_read);
    run(P.a, P.b, 100);
    CHECK(atcp_get_diagnostics(P.b, &diag) == ATCP_OK && diag.last_error == ATCP_ERR_PROFILE &&
          diag.peer_protocol_version == ATCP_PROTOCOL_VERSION &&
          atcp_get_state(P.b) != ATCP_STATE_CONNECTED, "采样率不一致可诊断");
    pair_free(&P);

    other = cfg;
    other.max_codewords = 2;
    other.max_qam_order = 512;
    other.pilot_interval = 0;
    other.supported_features = 0;
    pair_make_ex(&P, 200.0, &cfg, &other, cb_read);
    CHECK(wait_connected(P.a, P.b, 50) >= 0 &&
          atcp_get_diagnostics(P.a, &diag) == ATCP_OK && atcp_get_diagnostics(P.b, &remote) == ATCP_OK &&
          diag.max_qam_order == 512 && remote.max_qam_order == 512 &&
          diag.max_codewords == 2 && remote.max_codewords == 2 &&
          diag.session_id && diag.session_id == remote.session_id &&
          !diag.negotiated_features && !remote.negotiated_features, "双方使用相同会话及能力交集");
    CHECK(deliver_ok(P.a, P.b, "down", 100) && deliver_ok(P.b, P.a, "up", 100),
          "关闭可选的捎带 ACK 仍可双向传输");
    pair_free(&P);

    cfg.required_features = ATCP_FEATURE_PIGGYBACK_ACK;
    pair_make_ex(&P, 200.0, &cfg, &other, cb_read);
    run(P.a, P.b, 100);
    CHECK(atcp_get_diagnostics(P.b, &diag) == ATCP_OK && diag.last_error == ATCP_ERR_PROFILE &&
          !diag.session_id && atcp_get_state(P.b) != ATCP_STATE_CONNECTED, "必需能力缺失时拒绝建链");
    pair_free(&P);
}

static void scenario_partial_duplex(void)
{
    pair_t P;
    atcp_config_t cfg = fast_cfg();
    uint8_t a[4096], b[4096];
    size_t na = 0, nb = 0;
    int valid = 1;
    printf("\n=== 双向限速：每 10ms 最多 441 个采样，交错传输数据和 ACK ===\n");
    g_rate_limit = 441;
    cfg.adaptive_modulation = 0;
    cfg.ack_timeout_ms = 1000;
    pair_make_config(&P, 200.0, cfg);
    int t = wait_connected(P.a, P.b, 500);
    CHECK(t >= 0, "分段收发握手成功");
    if (t >= 0) {
        for (size_t i = 0; i < sizeof(a); i++) {
            a[i] = (uint8_t)(i * 19 + i / 17);
            b[i] = (uint8_t)(i * 13 + i / 29);
        }
        CHECK(atcp_send(P.a, a, sizeof(a)) == ATCP_OK &&
              atcp_send(P.b, b, sizeof(b)) == ATCP_OK, "双向数据入队");
        for (int i = 0; i < 1500 && valid; i++) {
            tick_both(P.a, P.b);
            valid = read_and_compare(P.a, b, sizeof(b), &na) &&
                    read_and_compare(P.b, a, sizeof(a), &nb);
            if (na == sizeof(b) && nb == sizeof(a)) break;
        }
        printf("  A.rx=%zu B.rx=%zu retx=%u/%u\n", na, nb,
               atcp_get_stats(P.a).retransmit_count, atcp_get_stats(P.b).retransmit_count);
        CHECK(valid && na == sizeof(b) && nb == sizeof(a), "双向短写时逐字节完整交付");
        CHECK(atcp_get_stats(P.a).reconnect_count == 0 && atcp_get_stats(P.b).reconnect_count == 0,
              "正常背压无需重连");
        CHECK(atcp_get_stats(P.a).qam_order_current == 16 && atcp_get_stats(P.b).qam_order_current == 16,
              "握手后保留固定阶数设置");
    }
    pair_free(&P);
    g_rate_limit = 0;
}

static void scenario_custom_config(void)
{
    pair_t P;
    atcp_config_t cfg = fast_cfg();
    cfg.qam_order = 256;
    cfg.adaptive_modulation = 0;
    cfg.n_train = 3;
    cfg.train_seed = 12345;
    cfg.rs_nsym = 64;
    pair_make_config(&P, 200.0, cfg);
    int t = wait_connected(P.a, P.b, 300);
    CHECK(t >= 0, "自定义训练序列和 256-QAM 可建链");
    if (t >= 0) {
        CHECK(atcp_get_stats(P.a).qam_order_current == 256 &&
              atcp_get_stats(P.b).qam_order_current == 256, "256-QAM 协商无截断");
        CHECK(deliver_ok(P.a, P.b, "custom training", 250), "握手后使用原训练参数收发");
    }
    pair_free(&P);

    cfg.n_fft = 1024;
    cfg.cp_len = 64;
    cfg.sub_high = 257; /* 256 个子载波，含 CP 的总符号长度超过 1024 */
    cfg.n_train = 1;
    cfg.qam_order = 64;
    pair_make_config(&P, 200.0, cfg);
    CHECK(wait_connected(P.a, P.b, 300) >= 0 && deliver_ok(P.a, P.b, "long symbol", 250),
          "1024 点 FFT 加 CP 的单训练符号可收发");
    pair_free(&P);
}

static void scenario_lost_final_confirmation(void)
{
    pair_t P;
    pair_make(&P, 200.0);
    tick_both(P.a, P.b);
    P.ch.block_b2a = 1;
    tick_both(P.a, P.b);
    CHECK(atcp_get_state(P.a) == ATCP_STATE_CONNECTING && atcp_get_state(P.b) == ATCP_STATE_CONNECTED,
          "丢失最终确认时发起方仍等待，不能自行建链");
    P.ch.block_b2a = 0;
    CHECK(wait_connected(P.a, P.b, 50) >= 0, "重发最终确认后建链");
    run(P.a, P.b, 240);
    CHECK(atcp_get_stats(P.a).reconnect_count == 0 && atcp_get_stats(P.b).reconnect_count == 0 &&
          deliver_ok(P.a, P.b, "handshake retry", 100), "重复确认不触发重连");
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
    if (argc > 1 && strcmp(argv[1], "session") == 0) {
        scenario_slow_reader();
        scenario_session_isolation();
        scenario_foreign_version();
        scenario_profiles();
        printf("\n(session) %d passed, %d failed\n", g_pass, g_fail);
        return g_fail > 0;
    }
    if (argc > 1 && strcmp(argv[1], "tp") == 0) { scenario_throughput(); printf("\n(tp) %d passed, %d failed\n", g_pass, g_fail); return g_fail > 0 ? 1 : 0; }
    printf("################ ATCP 链路鲁棒性测试 ################\n");
    scenario_clean();
    scenario_blackout();
    scenario_slow_reader();
    scenario_session_isolation();
    scenario_foreign_version();
    scenario_profiles();
    scenario_partial_duplex();
    scenario_custom_config();
    scenario_lost_final_confirmation();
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
