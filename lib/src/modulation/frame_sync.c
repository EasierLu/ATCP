#include "frame_sync.h"
#include "training.h"
#include "ofdm.h"
#include <string.h>
#include <math.h>
#include <limits.h>

/* ---------- 公开接口 ---------- */

atcp_status_t atcp_frame_sync_init(atcp_frame_sync_t *sync, const atcp_config_t *cfg,
                                    float *storage, size_t count)
{
    if (!sync || !cfg || !storage) return ATCP_ERR_INVALID_PARAM;

    memset(sync, 0, sizeof(*sync));
    int samples = atcp_ofdm_symbol_samples(cfg);
    if (!samples || count < 2 * (size_t)samples || !atcp_ofdm_num_subcarriers(cfg) ||
        !cfg->cp_len || cfg->n_train < 1)
        return ATCP_ERR_INVALID_PARAM;

    /* 保存配置 */
    sync->n_fft      = cfg->n_fft;
    sync->cp_len     = cfg->cp_len;
    sync->n_train    = cfg->n_train;
    sync->sub_low    = cfg->sub_low;
    sync->sub_high   = cfg->sub_high;
    sync->train_seed = cfg->train_seed;
    sync->coarse_threshold = 0.35f;

    sync->delay_buf_size = samples;
    sync->delay_buf = storage;
    sync->train_time = storage + samples;
    int tlen = 0;
    atcp_status_t st = atcp_training_generate_ofdm(cfg, sync->train_time, &tlen);
    if (st != ATCP_OK) return st;
    sync->train_len = tlen;
    for (int i = 0; i < tlen; i++)
        sync->train_energy += (double)sync->train_time[i] * sync->train_time[i];

    atcp_frame_sync_reset(sync);
    return ATCP_OK;
}

void atcp_frame_sync_reset(atcp_frame_sync_t *sync)
{
    if (!sync) return;
    sync->detected = ATCP_FALSE;
    sync->frame_offset = -1;
    sync->local_offset = 0;
    sync->sample_count = 0;
    sync->delay_buf_pos = 0;
    sync->correlation = sync->early_energy = sync->late_energy = 0.0;
    if (sync->delay_buf)
        memset(sync->delay_buf, 0, sizeof(float) * (size_t)sync->delay_buf_size);
}

/* 已知训练波形的归一化相关。允许前端反相，不允许常量和单音仅凭 CP 触发。 */
static double training_match(const atcp_frame_sync_t *sync, int offset)
{
    int size = sync->delay_buf_size;
    int pos = (sync->delay_buf_pos + offset) % size;
    double corr = 0.0, energy = 0.0;
    for (int k = 0; k < size - offset; k++) {
        double x = sync->delay_buf[pos];
        corr += x * sync->train_time[k];
        energy += x * x;
        if (++pos == size) pos = 0;
    }
    return energy > 1e-14 ? corr * corr / (energy * sync->train_energy) : 0.0;
}

atcp_status_t atcp_frame_sync_feed(atcp_frame_sync_t *sync, float sample)
{
    if (!sync || !sync->delay_buf || !isfinite(sample)) return ATCP_ERR_INVALID_PARAM;
    if (sync->detected) return ATCP_OK;
    if (sync->sample_count == INT_MAX) return ATCP_ERR_BUFFER_FULL;

    int pos = sync->delay_buf_pos;
    int size = sync->delay_buf_size;
    double early = sync->delay_buf[pos];
    double late = sync->delay_buf[(pos + sync->n_fft) % size];
    double next = sync->delay_buf[(pos + sync->cp_len) % size];
    /* 每次只移走最早一对样本、加入最新一对。初始环形缓冲区全零。 */
    sync->correlation += next * sample - early * late;
    sync->early_energy += next * next - early * early;
    sync->late_energy += (double)sample * sample - late * late;
    sync->delay_buf[pos] = sample;
    sync->delay_buf_pos = pos + 1 == size ? 0 : pos + 1;
    if (++sync->sample_count < size) return ATCP_OK;

    double p = sync->correlation;
    if (sync->early_energy < 1e-14 || sync->late_energy < 1e-14 || p <= 0.0 ||
        p * p < sync->coarse_threshold * sync->early_energy * sync->late_energy)
        return ATCP_OK;

    double best = training_match(sync, 0);
    if (best < 0.16) return ATCP_OK;
    /* 窄带训练序列的相邻采样也会很相关，精调到当前窗口内的最近主峰。 */
    int offset = 0;
    int span = sync->n_fft / (sync->sub_high - sync->sub_low + 1);
    if (span > sync->cp_len) span = sync->cp_len;
    for (int i = 1; i <= span; i++) {
        double score = training_match(sync, i);
        if (score > best) {
            best = score;
            offset = i;
        }
    }
    sync->detected = ATCP_TRUE;
    sync->frame_offset = sync->sample_count - size + offset;
    return ATCP_OK;
}

atcp_status_t atcp_frame_sync_feed_batch(atcp_frame_sync_t *sync, const float *samples, int n)
{
    if (!sync || !samples || n < 0) return ATCP_ERR_INVALID_PARAM;

    /* 记录本次 batch 开始时的全局采样计数，
     * 用于将 frame_offset（全局坐标）转换为 batch 内局部偏移 */
    int batch_start = sync->sample_count;

    for (int i = 0; i < n; i++) {
        atcp_status_t st = atcp_frame_sync_feed(sync, samples[i]);
        if (st != ATCP_OK) return st;
        if (sync->detected) {
            /* frame_offset 是帧起始位置的全局采样索引，
             * 转换为本次 batch 内的局部偏移 */
            sync->local_offset = sync->frame_offset - batch_start;
            if (sync->local_offset < 0)
                sync->local_offset = 0;
            break;
        }
    }
    return ATCP_OK;
}

int atcp_frame_sync_trim(atcp_frame_sync_t *sync)
{
    if (!sync || sync->detected || sync->sample_count <= sync->delay_buf_size) return 0;
    int discard = sync->sample_count - sync->delay_buf_size;
    /* 滑动窗口只引用最后一个符号，偏移量从保留区的起点重新计数。 */
    sync->sample_count -= discard;
    return discard;
}

atcp_bool_t atcp_frame_sync_detected(const atcp_frame_sync_t *sync)
{
    if (!sync) return ATCP_FALSE;
    return sync->detected;
}

int atcp_frame_sync_get_offset(const atcp_frame_sync_t *sync)
{
    if (!sync) return -1;
    return sync->frame_offset;
}

int atcp_frame_sync_get_local_offset(const atcp_frame_sync_t *sync)
{
    if (!sync) return 0;
    return sync->local_offset;
}
