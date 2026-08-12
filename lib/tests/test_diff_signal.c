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
