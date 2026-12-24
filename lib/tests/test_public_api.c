/* 这个测试也可原样复制到安装包消费工程。只引用公开头文件，直接链接产品库。 */
#include <atcp/atcp.h>
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define REQUIRE(expr) do { if (!(expr)) { \
    fprintf(stderr, "line %d: %s\n", __LINE__, #expr); exit(1); \
} } while (0)

enum { FRAME = (2 + 1 + 6) * (512 + 32), HELLO = (2 + 1 + 2) * 544, LEAD = FRAME + 37 };
typedef struct {
    uint32_t now;
    int channels, pos, limit, read_error, write_error;
    float samples[FRAME + LEAD];
    void *allocation;
    size_t expected_bytes;
    int allocations, releases, fail_allocate, messages;
    atcp_status_t last_status;
} capture_t;

static int write_audio(const float *samples, int n, int channels, void *user)
{
    capture_t *c = (capture_t *)user;
    REQUIRE(n > 0 && n <= 544 && channels == c->channels);
    if (c->write_error) return c->write_error < 0 ? -1 : n + 1;
    if (n > c->limit) n = c->limit;
    REQUIRE(c->pos + n <= FRAME + LEAD);
    for (int i = 0; i < n; i++) {
        float value = samples[i * channels];
        if (channels == 2) REQUIRE(value == -samples[2 * i + 1]);
        c->samples[c->pos++] = value;
    }
    return n;
}

static int read_audio(float *samples, int n, int channels, void *user)
{
    capture_t *c = (capture_t *)user;
    REQUIRE(n > 0 && channels == 1);
    if (c->read_error == 2) {
        samples[0] = NAN;
        return 1;
    }
    if (c->read_error) return c->read_error < 0 ? -1 : n + 1;
    return 0;
}

static uint32_t get_time(void *user)
{
    return ((capture_t *)user)->now;
}

static void *allocate_memory(size_t bytes, void *user)
{
    capture_t *c = (capture_t *)user;
    REQUIRE(!c->allocation && c->expected_bytes == bytes);
    c->allocations++;
    if (c->fail_allocate) return NULL;
    c->allocation = malloc(bytes);
    REQUIRE(c->allocation);
    memset(c->allocation, 0xFF, bytes);
    return c->allocation;
}

static void deallocate_memory(void *memory, void *user)
{
    capture_t *c = (capture_t *)user;
    REQUIRE(c->allocation && c->allocation == memory);
    free(memory);
    c->allocation = NULL;
    c->releases++;
}

static void log_event(atcp_status_t status, const char *message, void *user)
{
    capture_t *c = (capture_t *)user;
    REQUIRE(message && *message);
    c->messages++;
    c->last_status = status;
}

static atcp_platform_t platform(capture_t *c)
{
    atcp_platform_t p = { write_audio, read_audio, get_time, c,
                          allocate_memory, deallocate_memory, log_event };
    return p;
}

static void test_platform(void)
{
    static capture_t c;
    atcp_platform_t p = platform(&c);
    atcp_config_t cfg = atcp_config_default();
    REQUIRE(atcp_config_validate(NULL) == ATCP_OK && atcp_config_validate(&cfg) == ATCP_OK);
    c.expected_bytes = atcp_memory_required(NULL);
    REQUIRE(c.expected_bytes > 0 && c.expected_bytes == atcp_memory_required(&cfg));
    cfg.sample_rate = 1;
    cfg.lead_in = 1000000;
    REQUIRE(atcp_config_validate(&cfg) == ATCP_ERR_INVALID_PARAM && !atcp_memory_required(&cfg));
    REQUIRE(!atcp_create(&cfg, &p) && c.last_status == ATCP_ERR_INVALID_PARAM && !c.allocations);
    p.deallocate = NULL;
    REQUIRE(!atcp_create(NULL, &p) && !c.allocations);
    p.allocate = NULL;
    p.deallocate = deallocate_memory;
    REQUIRE(!atcp_create(NULL, &p) && c.messages == 3);
    p.deallocate = NULL;
    atcp_instance_t *inst = atcp_create(NULL, &p);
#ifdef ATCP_NO_HEAP
    REQUIRE(!inst && c.last_status == ATCP_ERR_INVALID_PARAM);
#else
    REQUIRE(inst && !c.allocations && c.messages == 3);
    atcp_destroy(inst);
#endif
    p = platform(&c);
    c.fail_allocate = 1;
    REQUIRE(!atcp_create(NULL, &p) && c.last_status == ATCP_ERR_NO_MEMORY);
    REQUIRE(c.allocations == 1 && !c.releases && !c.allocation);

    /* 最大 FFT 和长 CP，复用同一块内存跨越多次 reset 和握手超时。 */
    cfg = atcp_config_default();
    cfg.n_fft = cfg.cp_len = 1024;
    cfg.sub_high = 257;
    cfg.reconnect_max_attempts = 0;
    c.fail_allocate = 0;
    c.expected_bytes = atcp_memory_required(&cfg);
    c.channels = cfg.tx_channels;
    inst = atcp_create(&cfg, &p);
    REQUIRE(inst && c.allocations == 2 && !c.releases);
    int logs = c.messages;
    for (int i = 0; i < 3; i++) {
        REQUIRE(atcp_reset(inst) == ATCP_OK && atcp_accept(inst) == ATCP_OK);
        c.now += 6000;
        REQUIRE(atcp_tick(inst) == ATCP_ERR_TIMEOUT);
        REQUIRE(c.messages == ++logs && c.last_status == ATCP_ERR_TIMEOUT);
        atcp_diagnostics_t diag;
        REQUIRE(atcp_get_diagnostics(inst, &diag) == ATCP_OK && diag.instance_bytes == c.expected_bytes);
    }
    atcp_destroy(inst);
    REQUIRE(!c.allocation && c.releases == 1 && c.allocations == 2);
}

static uint64_t capture(capture_t *c, int channels, int lead, float amplitude)
{
    atcp_platform_t p = platform(c);
    atcp_config_t cfg = atcp_config_default();
    atcp_diagnostics_t d;
    c->channels = cfg.tx_channels = channels;
    cfg.lead_in = lead;
    cfg.amplitude = amplitude;
    c->expected_bytes = atcp_memory_required(&cfg);
    atcp_instance_t *inst = atcp_create(&cfg, &p);
    REQUIRE(inst && atcp_get_audio_buf_size(inst) == 3 * 544);
    REQUIRE(atcp_get_state(inst) == ATCP_STATE_IDLE && atcp_tick(inst) == ATCP_OK);
    REQUIRE(atcp_connect(inst) == ATCP_OK && atcp_accept(inst) == ATCP_ERR_BUSY);
    REQUIRE(atcp_tick(inst) == ATCP_OK && !c->pos);
    c->limit = 37;
    for (int i = 0; i < 400 && c->pos < HELLO + lead; i++) {
        c->now++;
        REQUIRE(atcp_tick(inst) == ATCP_OK);
    }
    REQUIRE(c->pos == HELLO + lead);
    for (int i = 0; i < lead; i++) REQUIRE(c->samples[i] == 0);
    REQUIRE(atcp_get_diagnostics(inst, &d) == ATCP_OK);
    REQUIRE(d.control_samples == (uint64_t)c->pos && d.control_bursts == 1 && !d.tx_credit);
    REQUIRE(d.protocol_version == 0 && d.instance_bytes == c->expected_bytes);
    uint64_t bytes = d.instance_bytes;
    REQUIRE(atcp_disconnect(inst) == ATCP_OK && atcp_get_state(inst) == ATCP_STATE_DISCONNECTED);
    REQUIRE(atcp_reset(inst) == ATCP_OK && atcp_get_state(inst) == ATCP_STATE_IDLE);
    REQUIRE(atcp_get_diagnostics(inst, &d) == ATCP_OK && !d.control_samples && !d.control_bursts);
    REQUIRE(atcp_accept(inst) == ATCP_OK && atcp_tick(inst) == ATCP_OK && c->pos == HELLO + lead);
    atcp_destroy(inst);
    REQUIRE(c->allocations == 1 && c->releases == 1 && !c->allocation);
    return bytes;
}

static void test_errors(void)
{
    static capture_t c;
    atcp_platform_t p = platform(&c);
    c.expected_bytes = atcp_memory_required(NULL);
    atcp_config_t cfg = atcp_config_default();
    atcp_diagnostics_t d;
    REQUIRE(!atcp_create(&cfg, NULL));
    cfg.tx_channels = 3;
    REQUIRE(!atcp_create(&cfg, &p));
    cfg = atcp_config_default();
    cfg.max_codewords = 4;
    REQUIRE(!atcp_create(&cfg, &p));
    cfg = atcp_config_default();
    cfg.max_qam_order = 256;
    cfg.qam_order = 512;
    REQUIRE(!atcp_create(&cfg, &p));
    cfg = atcp_config_default();
    cfg.required_features = 0x8000;
    REQUIRE(!atcp_create(&cfg, &p));
    cfg.required_features = 0;
    cfg.supported_features = 0x8000;
    REQUIRE(!atcp_create(&cfg, &p));
    cfg = atcp_config_default();
    cfg.rs_nsym = 209;
    REQUIRE(!atcp_create(&cfg, &p));
    cfg = atcp_config_default();
    cfg.amplitude = NAN;
    REQUIRE(!atcp_create(&cfg, &p));
    c.channels = 2;
    atcp_instance_t *inst = atcp_create(NULL, &p);
    REQUIRE(inst && atcp_connect(inst) == ATCP_OK);
    uint8_t b = 0;
    size_t got = 1;
    REQUIRE(atcp_send(inst, &b, 1) == ATCP_ERR_NOT_CONNECTED);
    REQUIRE(atcp_recv(inst, &b, 1, &got) == ATCP_ERR_NOT_CONNECTED && !got);
    int logs = c.messages;
    for (int i = -1; i <= 2; i++) {
        if (!i) continue;
        c.read_error = i;
        REQUIRE(atcp_tick(inst) == ATCP_ERR_IO);
        c.read_error = 0;
        c.write_error = i;
        REQUIRE(atcp_tick(inst) == ATCP_ERR_IO);
        c.write_error = 0;
        REQUIRE(atcp_get_diagnostics(inst, &d) == ATCP_OK && d.last_error == ATCP_ERR_IO);
    }
    REQUIRE(c.messages == logs + 1 && c.last_status == ATCP_ERR_IO);
    c.limit = FRAME;
    REQUIRE(atcp_tick(inst) == ATCP_OK && c.pos == HELLO);
    REQUIRE(atcp_reset(inst) == ATCP_OK && atcp_get_stats(inst).frames_sent == 0);
    REQUIRE(atcp_get_diagnostics(inst, &d) == ATCP_OK && d.last_error == ATCP_OK);
    REQUIRE(atcp_get_diagnostics(inst, NULL) == ATCP_ERR_INVALID_PARAM);
    REQUIRE(atcp_get_link_quality(NULL) == 0 && atcp_tick(NULL) == ATCP_ERR_INVALID_PARAM);
    atcp_destroy(inst);
    atcp_destroy(NULL);
}

int main(void)
{
    REQUIRE(atcp_check_abi(ATCP_ABI_VERSION, sizeof(atcp_config_t), sizeof(atcp_platform_t),
                           sizeof(atcp_stats_t), sizeof(atcp_diagnostics_t)) == ATCP_OK);
    REQUIRE(atcp_check_abi(ATCP_ABI_VERSION, sizeof(atcp_config_t), sizeof(atcp_platform_t),
                           sizeof(atcp_stats_t) - 1, sizeof(atcp_diagnostics_t)) == ATCP_ERR_INVALID_PARAM);
    REQUIRE(atcp_check_abi(ATCP_ABI_VERSION + 1, sizeof(atcp_config_t), sizeof(atcp_platform_t),
                           sizeof(atcp_stats_t), sizeof(atcp_diagnostics_t)) == ATCP_ERR_INVALID_PARAM);
    static capture_t mono, stereo;
    uint64_t one = capture(&mono, 1, LEAD, 0.10f);
    uint64_t two = capture(&stereo, 2, 0, 0.85f);
    REQUIRE(two - one == 544 * sizeof(float));
    float peak = 0;
    /* 只比较训练和信令。握手消息带有不同的会话标识。 */
    for (int i = 0; i < 3 * 544; i++) {
        float x = stereo.samples[i];
        if (fabsf(x) > peak) peak = fabsf(x);
        REQUIRE(fabsf(mono.samples[LEAD + i] * 8.5f - x) < 1e-5f);
    }
    REQUIRE(peak > 0.001f);
    test_platform();
    test_errors();
    printf("public API passed, instance bytes mono=%llu stereo=%llu\n",
           (unsigned long long)one, (unsigned long long)two);
    return 0;
}
