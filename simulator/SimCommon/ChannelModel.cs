/*
 * ChannelModel.cs - 物理层信道损伤模型
 *
 * 对一路实数音频流施加可配置的信道损伤，用于替代真实音频线缆/无线信道。
 * 每个传输方向应各自持有一个实例（独立维护滤波器/衰落/抖动状态）。
 *
 * 处理链（连续型损伤工作在过采样率，AWGN 作用于原始采样率）：
 *   上采样 → AGC(移植自 agc.c) → 幅度失真(tanh 软饱和) → 多径 FIR(时延扩展/频率选择性)
 *   → 慢衰落包络(Rayleigh/Rician) → 时钟抖动+相位噪声(分数延迟重采样) → 降采样 → AWGN(按 SNR)
 *
 * 说明：信号为实值 OFDM 通带波形，"相位噪声" 在此与时钟抖动统一建模为分数延迟扰动
 *       （对 OFDM 表现为 ICI），是工程上合理的近似，已在代码中标注。
 */

using System;

namespace SimCommon;

/// <summary>对单路实数信号施加物理层损伤的有状态模型。非线程安全（每方向单线程使用）。</summary>
public sealed class ChannelModel
{
    private readonly ChannelConfig _cfg;
    private readonly Gaussian _fade, _timing, _noise;
    private double[] _work = [];
    private double[] _history = [];

    // ---- AGC 状态（对应 agc.c 的峰值攻击/释放） ----
    private double _agcPeak;
    private double _agcGain = 1.0;
    private const double AgcAttack = 0.01;
    private const double AgcRelease = 0.001;

    // ---- 上采样连续性 ----
    private double _prevInput;

    // ---- 多径 FIR 历史（工作率，保存上一块尾部） ----
    private double[] _firTail = Array.Empty<double>();

    // ---- 慢衰落状态（复高斯 AR(1) 过程） ----
    private double _fadeRe = 1.0, _fadeIm;
    private bool _fadeInit;

    // ---- 抖动/相位噪声（分数延迟随机游走 + 白相位分量） ----
    private double _jitterFrac;              // 当前分数延迟(工作样本)
    private readonly double[] _jitterTail = new double[JitterPad];
    private const int JitterPad = 4;

    // ---- 信号功率 EMA（用于 AWGN） ----
    private double _sigPowerEma;

    // ---- 遥测 ----
    /// <summary>最近一块的信号功率 (dB)。</summary>
    public double LastSignalPowerDb { get; private set; }
    /// <summary>最近一块的噪声功率 (dB)。</summary>
    public double LastNoisePowerDb { get; private set; } = double.NegativeInfinity;
    /// <summary>最近一块实际施加的 SNR (dB)。</summary>
    public double LastAppliedSnrDb { get; private set; } = double.PositiveInfinity;
    /// <summary>当前 AGC 增益。</summary>
    public double AgcGain => _agcGain;

    public ChannelModel(ChannelConfig cfg, int seed)
    {
        _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
        _noise = new(seed);
        _timing = new(seed ^ 0x2160);
        _fade = new(seed ^ 0x70ab);
    }

    // 分开随机流，改变回调块长时，各类损伤仍作用在相同的采样点。
    private sealed class Gaussian(int seed)
    {
        private readonly Random _rng = new(seed);
        private double _spare;
        private bool _hasSpare;

        public double Next()
        {
            if (_hasSpare) { _hasSpare = false; return _spare; }
            double u1;
            do { u1 = _rng.NextDouble(); } while (u1 <= 1e-12);
            double angle = 2.0 * Math.PI * _rng.NextDouble();
            double mag = Math.Sqrt(-2.0 * Math.Log(u1));
            _spare = mag * Math.Sin(angle);
            _hasSpare = true;
            return mag * Math.Cos(angle);
        }
    }

    private static double[] Reserve(ref double[] buffer, int n)
    {
        if (buffer.Length < n) buffer = new double[n];
        return buffer;
    }

    private static double Clamp(double v, double lo, double hi) => v < lo ? lo : (v > hi ? hi : v);

    /// <summary>
    /// 处理一个数据块（原始采样率，长度 n）。返回等长输出数组。
    /// </summary>
    public float[] Process(float[] input, int n)
    {
        if (n < 0 || n > input.Length) throw new ArgumentOutOfRangeException(nameof(n));
        var result = new float[n];
        ProcessInto(input, n, result);
        return result;
    }

    public void ProcessInto(float[] input, int n, float[] result)
    {
        if (n < 0 || n > input.Length || n > result.Length) throw new ArgumentOutOfRangeException(nameof(n));
        if (n == 0) return;
        if (!_cfg.Enabled)
        {
            if (!ReferenceEquals(result, input)) Array.Copy(input, result, n);
            LastAppliedSnrDb = double.PositiveInfinity;
            LastNoisePowerDb = double.NegativeInfinity;
            return;
        }

        // 读取配置快照（允许良性竞争）
        int L = _cfg.OversampleFactor;
        if (L < 1) L = 1; else if (L > 4) L = 4;
        int workRate = Math.Max(1, _cfg.SampleRate) * L;

        // ---- 1. 上采样（线性插值，保持块间连续） ----
        int wlen = checked(n * L);
        double[] w = Reserve(ref _work, wlen);
        if (L == 1)
        {
            for (int i = 0; i < n; i++) w[i] = input[i];
        }
        else
        {
            double prev = _prevInput;
            for (int i = 0; i < n; i++)
            {
                double cur = input[i];
                for (int j = 0; j < L; j++)
                    w[i * L + j] = prev + (cur - prev) * (j + 1) / L;
                prev = cur;
            }
        }
        _prevInput = input[n - 1];

        // ---- 2. AGC（移植自 agc.c，可选） ----
        if (_cfg.AgcEnabled)
        {
            double target = _cfg.AgcTarget;
            for (int i = 0; i < wlen; i++)
            {
                double level = Math.Abs(w[i]);
                _agcPeak += (level > _agcPeak ? AgcAttack : AgcRelease) * (level - _agcPeak);
                double gain = target / (_agcPeak + 1e-10);
                gain = Clamp(gain, 0.1, 100.0);
                _agcGain += 0.01 * (gain - _agcGain);
                w[i] *= _agcGain;
            }
        }

        // ---- 3. 幅度失真（线性增益 + tanh 软饱和 + 直流偏置） ----
        if (_cfg.DistortionEnabled)
        {
            double g = Math.Pow(10.0, _cfg.GainDb / 20.0);
            double sat = _cfg.SaturationLevel;
            double dc = _cfg.DcOffset;
            for (int i = 0; i < wlen; i++)
            {
                double x = w[i] * g;
                if (sat > 0) x = sat * Math.Tanh(x / sat);
                w[i] = x + dc;
            }
        }

        // ---- 4. 多径 FIR（时延扩展 / 频率选择性衰落） ----
        if (_cfg.MultipathEnabled)
        {
            var taps = _cfg.Taps;
            int maxDelayW = 0;
            for (int k = 0; k < taps.Length; k++)
            {
                if (taps[k].DelaySamples < 0) throw new ArgumentOutOfRangeException(nameof(taps));
                int d = checked(taps[k].DelaySamples * L);
                if (d > maxDelayW) maxDelayW = d;
            }
            // 构造 [上块尾部(maxDelayW) | 本块] 便于跨块卷积
            if (_firTail.Length != maxDelayW)
                _firTail = new double[maxDelayW];

            double[] buf = Reserve(ref _history, checked(maxDelayW + wlen));
            Array.Copy(_firTail, 0, buf, 0, maxDelayW);
            Array.Copy(w, 0, buf, maxDelayW, wlen);

            for (int i = 0; i < wlen; i++)
            {
                double acc = 0.0;
                int baseIdx = maxDelayW + i;
                for (int k = 0; k < taps.Length; k++)
                    acc += taps[k].GainLinear * buf[baseIdx - taps[k].DelaySamples * L];
                w[i] = acc;
            }
            // 保存尾部供下块使用
            Array.Copy(buf, wlen, _firTail, 0, maxDelayW);
        }

        // ---- 5. 慢衰落包络（Rayleigh / Rician，乘性） ----
        if (_cfg.FadingEnabled && _cfg.Fading != FadingType.None)
        {
            if (!_fadeInit)
            {
                _fadeRe = _fade.Next() * Math.Sqrt(0.5);
                _fadeIm = _fade.Next() * Math.Sqrt(0.5);
                _fadeInit = true;
            }
            // AR(1) 相关系数：多普勒越高，衰落变化越快
            double rho = Math.Exp(-2.0 * Math.PI * Math.Max(0.0, _cfg.DopplerHz) / workRate);
            rho = Clamp(rho, 0.0, 0.9999999);
            double innov = Math.Sqrt(1.0 - rho * rho);

            double kLin = (_cfg.Fading == FadingType.Rician) ? Math.Pow(10.0, _cfg.RicianKdB / 10.0) : 0.0;
            double losAmp = (_cfg.Fading == FadingType.Rician) ? Math.Sqrt(kLin / (kLin + 1.0)) : 0.0;
            double difScale = (_cfg.Fading == FadingType.Rician) ? Math.Sqrt(1.0 / (kLin + 1.0)) : 1.0;

            for (int i = 0; i < wlen; i++)
            {
                _fadeRe = rho * _fadeRe + innov * _fade.Next() * Math.Sqrt(0.5);
                _fadeIm = rho * _fadeIm + innov * _fade.Next() * Math.Sqrt(0.5);
                double hr = losAmp + difScale * _fadeRe;
                double hi = difScale * _fadeIm;
                double env = Math.Sqrt(hr * hr + hi * hi);
                w[i] *= env;
            }
        }

        // ---- 6. 时钟抖动 + 相位噪声（分数延迟重采样） ----
        if (_cfg.JitterEnabled || _cfg.PhaseNoiseEnabled)
        {
            // 抖动：分数延迟随机游走，幅度由 ppm 决定；有界
            double jitterStep = _cfg.JitterEnabled ? (_cfg.JitterPpm * 1e-6) * L : 0.0;
            // 相位噪声：白相位分量，等效为小幅分数延迟抖动
            double phaseStd = _cfg.PhaseNoiseEnabled
                ? (_cfg.PhaseNoiseStdDeg * Math.PI / 180.0) / (2.0 * Math.PI) : 0.0; // 折算为样本比例

            double[] ext = Reserve(ref _history, checked(JitterPad + wlen));
            Array.Copy(_jitterTail, 0, ext, 0, JitterPad);
            Array.Copy(w, 0, ext, JitterPad, wlen);

            for (int i = 0; i < wlen; i++)
            {
                if (jitterStep > 0)
                {
                    _jitterFrac += _timing.Next() * jitterStep;
                    _jitterFrac = Clamp(_jitterFrac, -2.0, 2.0);
                }
                double phaseComp = phaseStd > 0 ? _timing.Next() * phaseStd : 0.0;
                // 增加两个工作采样的固定延迟，正负抖动均只引用当前及历史采样。
                double pos = JitterPad + i - Clamp(2.0 + _jitterFrac + phaseComp, 0, JitterPad);
                int idx = (int)Math.Floor(pos);
                double frac = pos - idx;
                if (idx < 0) { idx = 0; frac = 0; }
                if (idx > JitterPad + wlen - 2) { idx = JitterPad + wlen - 2; frac = 1.0; }
                w[i] = ext[idx] * (1.0 - frac) + ext[idx + 1] * frac;
            }
            Array.Copy(ext, wlen, _jitterTail, 0, JitterPad);
        }

        // ---- 7. 降采样（盒式平均抗混叠） ----
        double[] outSig = w;
        if (L > 1)
        {
            for (int i = 0; i < n; i++)
            {
                double s = 0.0;
                for (int j = 0; j < L; j++) s += w[i * L + j];
                outSig[i] = s / L;
            }
        }

        // ---- 8. AWGN（原始采样率，按目标 SNR） ----
        double snr = _cfg.SnrDb;
        if (_cfg.AwgnEnabled && snr < 60.0)
        {
            // 逐采样更新功率，时间常数约 50 ms，不随块长改变。
            double alpha = 1.0 - Math.Exp(-20.0 / Math.Max(1, _cfg.SampleRate));
            double varianceScale = Math.Pow(10.0, -snr / 10.0);
            for (int i = 0; i < n; i++)
            {
                double p = outSig[i] * outSig[i];
                _sigPowerEma = _sigPowerEma <= 0 ? p : _sigPowerEma + alpha * (p - _sigPowerEma);
                outSig[i] += _noise.Next() * Math.Sqrt(_sigPowerEma * varianceScale);
            }
            LastSignalPowerDb = 10.0 * Math.Log10(_sigPowerEma + 1e-20);
            LastNoisePowerDb = 10.0 * Math.Log10(_sigPowerEma * varianceScale + 1e-20);
            LastAppliedSnrDb = snr;
        }
        else
        {
            double p = 0.0;
            for (int i = 0; i < n; i++) p += outSig[i] * outSig[i];
            p /= n;
            LastSignalPowerDb = 10.0 * Math.Log10(p + 1e-20);
            LastNoisePowerDb = double.NegativeInfinity;
            LastAppliedSnrDb = double.PositiveInfinity;
        }

        // 限制非有限数及异常幅度。
        for (int i = 0; i < n; i++)
        {
            double v = outSig[i];
            if (double.IsNaN(v) || double.IsInfinity(v)) v = 0.0;
            else if (v > 4.0) v = 4.0;
            else if (v < -4.0) v = -4.0;
            result[i] = (float)v;
        }
    }
}
