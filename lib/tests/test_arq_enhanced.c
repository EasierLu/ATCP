/*
 * test_arq_enhanced.c - ARQ增强功能测试
 * 验证: AIMD窗口增长/减半、自适应超时计算、重传次数限制
 */
#include <stdio.h>
#include <string.h>
#include "atcp/types.h"
#include "link/arq.h"

static int g_pass = 0, g_fail = 0;
#define TEST_ASSERT(cond, msg) do { \
    if (cond) { g_pass++; } \
    else { g_fail++; printf("FAIL: %s (line %d): %s\n", __FILE__, __LINE__, msg); } \
} while(0)

int main(void)
{
    printf("--- Test 1: AIMD additive increase ---\n");
    {
        atcp_arq_sender_t sender;
        atcp_arq_sender_init(&sender, 8, 500, 3);

        /* 先缩窗，再验证ACK后窗口增长 */
        uint8_t data[16];
        memset(data, 0xAA, 16);
        for (int i = 0; i < 4; i++) {
            atcp_arq_sender_submit(&sender, data, 16, (uint16_t)i);
            atcp_arq_sender_mark_sent(&sender, (uint16_t)i, 0);
        }
        /* 触发一次超时缩窗 */
        atcp_arq_block_t retx[ATCP_ARQ_MAX_WINDOW];
        atcp_arq_sender_check_timeout(&sender, 600, retx, 1); /* 只重传1块避免多次减半 */
        int shrunk_size = sender.window_size;
        TEST_ASSERT(shrunk_size < 8, "window should shrink after timeout");

        /* 收到ACK -> 窗口应增加 */
        atcp_arq_sender_process_ack(&sender, 0x0F, 0, 700);
        TEST_ASSERT(sender.window_size > shrunk_size, "AIMD: window should increase after ACK");
    }

    printf("--- Test 2: AIMD multiplicative decrease ---\n");
    {
        atcp_arq_sender_t sender;
        atcp_arq_sender_init(&sender, 8, 500, 3);

        uint8_t data[16];
        memset(data, 0xBB, 16);
        for (int i = 0; i < 4; i++) {
            atcp_arq_sender_submit(&sender, data, 16, (uint16_t)i);
            atcp_arq_sender_mark_sent(&sender, (uint16_t)i, 0);
        }

        /* 触发超时（只检查1块以避免多次减半） */
        atcp_arq_block_t retx[ATCP_ARQ_MAX_WINDOW];
        atcp_arq_sender_check_timeout(&sender, 600, retx, 1);
        TEST_ASSERT(sender.window_size < 8, "AIMD: window should decrease after timeout");
        TEST_ASSERT(sender.ssthresh == 4, "ssthresh should be halved to 4");
    }

    printf("--- Test 3: Adaptive timeout (RTT estimation) ---\n");
    {
        atcp_arq_sender_t sender;
        atcp_arq_sender_init(&sender, 8, 500, 3);

        /* 初始RTT未初始化 */
        float rtt = atcp_arq_sender_get_rtt(&sender);
        TEST_ASSERT(rtt == 0.0f, "RTT should be 0 before initialization");

        /* 初始超时为基础值 */
        TEST_ASSERT(sender.ack_timeout_ms == 500, "initial timeout should be base value");
    }

    printf("--- Test 4: Retransmission count limit ---\n");
    {
        atcp_arq_sender_t sender;
        atcp_arq_sender_init(&sender, 4, 100, 10);

        uint8_t data[16];
        memset(data, 0xCC, 16);
        atcp_arq_sender_submit(&sender, data, 16, 0);
        atcp_arq_sender_mark_sent(&sender, 0, 0);

        /* 多次超时重传 */
        atcp_arq_block_t retx[ATCP_ARQ_MAX_WINDOW];
        int total_retx = 0;
        for (int t = 1; t <= ATCP_ARQ_MAX_RETX_PER_BLOCK + 2; t++) {
            int n = atcp_arq_sender_check_timeout(&sender, (uint32_t)(t * 200), retx, ATCP_ARQ_MAX_WINDOW);
            total_retx += n;
        }

        /* 重传次数应被限制在 ATCP_ARQ_MAX_RETX_PER_BLOCK */
        TEST_ASSERT(total_retx == ATCP_ARQ_MAX_RETX_PER_BLOCK,
                    "retransmissions should be capped at max");
        TEST_ASSERT(sender.window[0].valid, "exhausted block must not be silently marked ACKed");
    }

    printf("--- Test 5: Minimum window size ---\n");
    {
        atcp_arq_sender_t sender;
        atcp_arq_sender_init(&sender, 4, 500, 3);

        uint8_t data[16];
        memset(data, 0xDD, 16);
        for (int i = 0; i < 4; i++) {
            atcp_arq_sender_submit(&sender, data, 16, (uint16_t)i);
            atcp_arq_sender_mark_sent(&sender, (uint16_t)i, 0);
        }

        /* 多次超时，窗口不应低于最小值 */
        atcp_arq_block_t retx[ATCP_ARQ_MAX_WINDOW];
        for (int t = 1; t <= 10; t++) {
            atcp_arq_sender_check_timeout(&sender, (uint32_t)(t * 600), retx, ATCP_ARQ_MAX_WINDOW);
        }
        TEST_ASSERT(sender.window_size >= ATCP_ARQ_MIN_WINDOW,
                    "window should not go below minimum");
    }

    printf("--- Test 6: Delayed ACK (receiver) ---\n");
    {
        atcp_arq_receiver_t receiver;
        atcp_arq_receiver_init(&receiver);

        uint8_t d0[8] = {1,2,3,4,5,6,7,8};
        uint8_t d1[8] = {9,10,11,12,13,14,15,16};

        /* 收到第一帧 */
        atcp_arq_receiver_process(&receiver, d0, 8, 0, 0);
        /* 阈值为2，不应立即ACK */
        TEST_ASSERT(!atcp_arq_receiver_should_ack(&receiver, 2),
                    "should not ACK after 1 frame (threshold=2)");

        /* 收到第二帧 */
        atcp_arq_receiver_process(&receiver, d1, 8, 1, 0);
        /* 达到阈值，应ACK */
        TEST_ASSERT(atcp_arq_receiver_should_ack(&receiver, 2),
                    "should ACK after 2 frames (threshold=2)");
    }

    printf("--- Test 7: LAST_BLOCK triggers immediate ACK ---\n");
    {
        atcp_arq_receiver_t receiver;
        atcp_arq_receiver_init(&receiver);

        uint8_t d0[8] = {1,2,3,4,5,6,7,8};
        /* 收到带LAST_BLOCK标志的帧 */
        atcp_arq_receiver_process(&receiver, d0, 8, 0, 0x02);
        /* 即使阈值为3，LAST_BLOCK也应触发ACK */
        TEST_ASSERT(atcp_arq_receiver_should_ack(&receiver, 3),
                    "LAST_BLOCK should trigger immediate ACK");
    }

    printf("--- Test 8: Window recovery with multiple ACKs ---\n");
    {
        atcp_arq_sender_t sender;
        atcp_arq_sender_init(&sender, 8, 500, 3);

        uint8_t data[16];
        memset(data, 0xEE, 16);
        for (int i = 0; i < 8; i++) {
            atcp_arq_sender_submit(&sender, data, 16, (uint16_t)i);
            atcp_arq_sender_mark_sent(&sender, (uint16_t)i, 0);
        }

        /* 触发缩窗 */
        atcp_arq_block_t retx[ATCP_ARQ_MAX_WINDOW];
        atcp_arq_sender_check_timeout(&sender, 600, retx, ATCP_ARQ_MAX_WINDOW);
        int shrunk = sender.window_size;
        TEST_ASSERT(shrunk < 8, "window should shrink");

        /* 多次ACK逐步恢复 */
        for (int i = 0; i < 10; i++) {
            atcp_arq_sender_process_ack(&sender, 0x01, (uint16_t)i, (uint32_t)(700 + i));
        }
        TEST_ASSERT(sender.window_size > shrunk, "window should grow with multiple ACKs");
    }

    printf("--- Test 9: sequence and time wrap ---\n");
    {
        atcp_arq_sender_t sender;
        atcp_arq_receiver_t receiver;
        uint8_t data[] = {1, 2, 3, 4}, got[4];
        int len = 0;
        atcp_arq_sender_init(&sender, 4, 100, 3);
        atcp_arq_receiver_init(&receiver);
        sender.peer_base = sender.base_seq = sender.next_seq = receiver.expected_seq = UINT16_MAX - 1;
        for (int i = 0; i < 4; i++) {
            uint16_t seq = (uint16_t)(UINT16_MAX - 1 + i);
            atcp_arq_sender_submit(&sender, &data[i], 1, seq);
            atcp_arq_sender_mark_sent(&sender, seq, UINT32_MAX);
            atcp_arq_receiver_process(&receiver, &data[i], 1, seq, 0);
        }
        atcp_arq_sender_process_ack(&sender, 0x0D, UINT16_MAX - 1, 9);
        TEST_ASSERT(sender.base_seq == UINT16_MAX, "bitmap slides up to gap across wrap");
        TEST_ASSERT(atcp_arq_sender_get_rtt(&sender) == 10.0f, "UINT32_MAX is a valid send time");
        atcp_arq_block_t retx;
        TEST_ASSERT(atcp_arq_sender_check_timeout(&sender, 100, &retx, 1) == 1 &&
                    retx.seq == UINT16_MAX, "time wrap does not suppress retransmission");
        atcp_arq_sender_process_ack(&sender, 0x01, UINT16_MAX, 110);
        TEST_ASSERT(sender.base_seq == 2, "previously ACKed slots released across wrap");
        TEST_ASSERT(atcp_arq_receiver_get_ordered(&receiver, got, &len) == ATCP_OK &&
                    len == 4 && memcmp(got, data, 4) == 0, "receiver delivers across wrap");
    }

    printf("--- Test 10: ignore ACKs for unsent data and duplicates ---\n");
    {
        atcp_arq_sender_t sender;
        atcp_arq_block_t block;
        uint8_t data = 42;
        atcp_arq_sender_init(&sender, 8, 100, 3);
        atcp_arq_sender_submit(&sender, &data, 1, 0);
        atcp_arq_sender_submit(&sender, &data, 1, 1);
        atcp_arq_sender_mark_sent(&sender, 0, 10);
        atcp_arq_sender_check_timeout(&sender, 120, &block, 1);
        int size = sender.window_size;
        atcp_arq_sender_process_ack(&sender, 0xFE, 0, 155);
        TEST_ASSERT(sender.window_size == size && sender.ack_miss_count == 1,
                    "no window growth or miss reset without new ACK");
        atcp_arq_sender_process_ack(&sender, 0xFF, 0, 160);
        TEST_ASSERT(atcp_arq_sender_get_next(&sender, &block) == ATCP_OK && block.seq == 1,
                    "bitmap cannot discard queued but unsent data");
    }

    printf("--- Test 11: advertised receive window across sequence wrap ---\n");
    {
        atcp_arq_sender_t sender;
        uint8_t data = 42;
        atcp_arq_sender_init(&sender, 8, 100, 3);
        sender.peer_base = sender.base_seq = sender.next_seq = 65532;
        for (int i = 0; i < 8; i++) {
            uint16_t seq = sender.next_seq;
            TEST_ASSERT(atcp_arq_sender_submit(&sender, &data, 1, seq) == ATCP_OK, "submit across wrap");
            atcp_arq_sender_mark_sent(&sender, seq, 1);
        }
        atcp_arq_sender_process_ack(&sender, 0xff, 65532, 3);
        TEST_ASSERT(sender.base_seq == 4 && atcp_arq_sender_available(&sender) == 0 &&
                    atcp_arq_sender_submit(&sender, &data, 1, 4) == ATCP_ERR_BUFFER_FULL,
                    "all data buffered by peer, no new receiver space");
        atcp_arq_sender_process_ack(&sender, 0, 65531, 4);
        atcp_arq_sender_process_ack(&sender, 0, 5, 5);
        TEST_ASSERT(sender.peer_base == 65532, "ignore overdue and impossible advertisements");
        atcp_arq_sender_process_ack(&sender, 7, 1, 6);
        TEST_ASSERT(atcp_arq_sender_available(&sender) == 5, "peer consumed five words");
        atcp_arq_sender_process_ack(&sender, 0xff, 65532, 7);
        TEST_ASSERT(atcp_arq_sender_available(&sender) == 5, "old bitmap cannot close an open window");
        atcp_arq_sender_process_ack(&sender, 0, 4, 8);
        TEST_ASSERT(atcp_arq_sender_available(&sender) == 8, "pure window update reopens full credit");
    }

    printf("\n=== %d passed, %d failed ===\n", g_pass, g_fail);
    return (g_fail > 0) ? 1 : 0;
}
