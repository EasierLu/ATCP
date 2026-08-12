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

/* 逐字段比较协商结果（避免 memcmp 受结构体填充字节影响） */
static int params_equal(const atcp_handshake_params_t *a, const atcp_handshake_params_t *b)
{
    return a->sample_rate == b->sample_rate && a->qam_order == b->qam_order
        && a->n_fft == b->n_fft && a->cp_len == b->cp_len
        && a->sub_low == b->sub_low && a->sub_high == b->sub_high
        && a->rs_nsym == b->rs_nsym;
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

    /* Test 1: 完整状态机推进至 CONNECTED（消息序列与 atcp.c 一致） */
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
        TEST_ASSERT(params_equal(&A.negotiated, &B.negotiated), "both sides agree");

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

        /* 第 4 次：downgrade 返回 TRUE（QPSK→rs 增冗），但 retry_count 先自增为 4，
         * 4 > max_retries(3) → 直接 FAILED。实现语义：降级成功计入重试预算，
         * 共 3 次降级 + 第 4 次失败（比“降级后继续测试”少一轮，off-by-one）。 */
        atcp_status_t rc = atcp_handshake_report_quality(&A, 0.1f, 0.1f);
        TEST_ASSERT(rc == ATCP_ERR_HANDSHAKE_FAIL, "4th bad report -> HANDSHAKE_FAIL");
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

    /* Test 8: downgrade 单元边界（含 QPSK 下 RS 增冗链） */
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
        /* QPSK 且 rs 未满：+16 增冗 */
        A.negotiated.qam_order = 4;
        A.negotiated.rs_nsym = 96;
        TEST_ASSERT(atcp_handshake_downgrade(&A) == ATCP_TRUE, "QPSK rs bump ok");
        TEST_ASSERT(A.negotiated.rs_nsym == 112, "rs_nsym 96 -> 112");
    }

    TEST_SUMMARY();
}
