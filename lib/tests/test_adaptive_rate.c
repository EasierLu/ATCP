/*
 * test_adaptive_rate.c - 自适应调制测试
 * 验证: SNR阈值切换逻辑、升降阶正确性、信道估计SNR
 */
#include <stdio.h>
#include <string.h>
#include <math.h>
#include "atcp/types.h"
#include "atcp/config.h"
#include "modulation/channel_est.h"
#include "modulation/qam.h"
#include "link/frame.h"

static int g_pass = 0, g_fail = 0;
#define TEST_ASSERT(cond, msg) do { \
    if (cond) { g_pass++; } \
    else { g_fail++; printf("FAIL: %s (line %d): %s\n", __FILE__, __LINE__, msg); } \
} while(0)

int main(void)
{
    printf("--- Test 1: production rate selection ---\n");
    {
        atcp_config_t cfg = atcp_config_default();
        TEST_ASSERT(atcp_rate_select(&cfg, 13, 1024, 3) == 4, "robust low SNR");
        TEST_ASSERT(atcp_rate_select(&cfg, 17, 1024, 3) == 16, "moderate SNR");
        TEST_ASSERT(atcp_rate_select(&cfg, 24, 1024, 3) == 64, "64 QAM");
        TEST_ASSERT(atcp_rate_select(&cfg, 40, 1024, 3) == 256, "skip equal-cost 512 and 1024");
        TEST_ASSERT(atcp_rate_select(&cfg, 60, 1024, 1) == 64, "one word at 199 carriers");
        TEST_ASSERT(atcp_rate_select(&cfg, 60, 4096, 3) == 2048, "experimental equal-cost 4096");
        TEST_ASSERT(atcp_rate_for_payload(&cfg, 256, 1, 196) == 64, "one word uses two symbols");
        TEST_ASSERT(atcp_rate_for_payload(&cfg, 256, 1, 32) == 16, "shortened data");
        cfg.sub_high = 205;
        TEST_ASSERT(atcp_rate_select(&cfg, 40, 1024, 3) == 1024, "204 carriers enable 1024");
        TEST_ASSERT(atcp_rate_select(&cfg, 40, 256, 3) == 256, "peer cap");
        cfg.snr_margin_db = 10;
        TEST_ASSERT(atcp_rate_select(&cfg, 20, 1024, 3) == 4, "configured margin");
    }

    printf("--- Test 2: Channel SNR estimation (perfect channel) ---\n");
    {
        int n_subs = 10;
        atcp_complex_t tx[10], rx[10], H[10];

        /* 完美信道: H=1, rx=tx */
        for (int i = 0; i < n_subs; i++) {
            tx[i].re = (i % 2 == 0) ? 1.0f : -1.0f;
            tx[i].im = 0.0f;
            H[i].re = 1.0f;
            H[i].im = 0.0f;
            rx[i].re = tx[i].re;
            rx[i].im = tx[i].im;
        }

        float snr = atcp_channel_estimate_snr(rx, tx, H, n_subs);
        TEST_ASSERT(snr >= 50.0f, "perfect channel should have very high SNR");
    }

    printf("--- Test 3: Channel SNR estimation (noisy channel) ---\n");
    {
        int n_subs = 10;
        atcp_complex_t tx[10], rx[10], H[10];

        for (int i = 0; i < n_subs; i++) {
            tx[i].re = (i % 2 == 0) ? 1.0f : -1.0f;
            tx[i].im = 0.0f;
            H[i].re = 1.0f;
            H[i].im = 0.0f;
            /* 添加10%噪声 */
            rx[i].re = tx[i].re + 0.1f * ((i % 3) - 1);
            rx[i].im = 0.05f * ((i % 2) - 0.5f);
        }

        float snr = atcp_channel_estimate_snr(rx, tx, H, n_subs);
        TEST_ASSERT(snr > 10.0f && snr < 40.0f, "noisy channel should have moderate SNR");
    }

    printf("--- Test 4: Channel smoothing ---\n");
    {
        int n_subs = 8;
        atcp_complex_t H[8];
        /* 创建一个有尖峰的信道 */
        for (int i = 0; i < n_subs; i++) {
            H[i].re = 1.0f;
            H[i].im = 0.0f;
        }
        H[3].re = 5.0f; /* 尖峰 */

        atcp_complex_t scratch[8];
        TEST_ASSERT(atcp_channel_smooth(H, n_subs, 3, H) == ATCP_ERR_INVALID_PARAM, "reject alias");
        TEST_ASSERT(atcp_channel_smooth(H, n_subs, 3, scratch) == ATCP_OK, "smoothing scratch");
        /* 平滑后尖峰应该被削减 */
        TEST_ASSERT(H[3].re < 5.0f, "smoothing should reduce spike");
        TEST_ASSERT(H[3].re > 1.0f, "smoothing should keep elevated value");
    }

    printf("--- Test 5: QAM table initialization ---\n");
    {

        /* 验证QPSK调制/解调一致性 */
        uint8_t bits_in[4] = {0, 0, 1, 1};
        atcp_complex_t symbols[2];
        int n_sym = 0;
        atcp_qam_modulate(bits_in, 4, 4, symbols, &n_sym);
        TEST_ASSERT(n_sym == 2, "QPSK: 4 bits -> 2 symbols");

        uint8_t bits_out[4];
        int n_bits = 0;
        atcp_qam_demodulate(symbols, 2, 4, bits_out, &n_bits);
        TEST_ASSERT(n_bits == 4, "QPSK demod should output 4 bits");
        TEST_ASSERT(memcmp(bits_in, bits_out, 4) == 0, "QPSK roundtrip should match");
    }

    printf("--- Test 6: Config adaptive modulation defaults ---\n");
    {
        atcp_config_t cfg = atcp_config_default();
        TEST_ASSERT(cfg.adaptive_modulation == 1, "adaptive should be enabled by default");
        TEST_ASSERT(cfg.snr_margin_db == 3.0f, "default margin should be 3dB");
    }

    printf("\n=== %d passed, %d failed ===\n", g_pass, g_fail);
    return (g_fail > 0) ? 1 : 0;
}
