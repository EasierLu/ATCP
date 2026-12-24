/*
 * Fft.cs - 轻量级 FFT（供 GUI 频谱显示使用）
 *
 * 迭代 radix-2 FFT，仅支持 2 的幂长度。用于将一段实数波形转为幅度谱。
 */

using System;

namespace SimCommon;

public static class Fft
{
    /// <summary>原地复数 FFT（radix-2）。re/im 长度必须为 2 的幂。</summary>
    public static void Forward(double[] re, double[] im)
    {
        int n = re.Length;
        if (n == 0 || (n & (n - 1)) != 0)
            throw new ArgumentException("FFT 长度必须是 2 的幂");

        // 位反转置换
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2.0 * Math.PI / len;
            double wRe = Math.Cos(ang), wIm = Math.Sin(ang);
            for (int i = 0; i < n; i += len)
            {
                double curRe = 1.0, curIm = 0.0;
                for (int k = 0; k < len / 2; k++)
                {
                    int a = i + k, b = i + k + len / 2;
                    double vRe = re[b] * curRe - im[b] * curIm;
                    double vIm = re[b] * curIm + im[b] * curRe;
                    re[b] = re[a] - vRe; im[b] = im[a] - vIm;
                    re[a] += vRe; im[a] += vIm;
                    double nRe = curRe * wRe - curIm * wIm;
                    curIm = curRe * wIm + curIm * wRe;
                    curRe = nRe;
                }
            }
        }
    }

    /// <summary>
    /// 计算一段实数信号的单边幅度谱 (dB)。输入取前 size 个样本（size 为 2 的幂），
    /// 加汉宁窗后 FFT。返回 size/2 个 dB 值。
    /// </summary>
    public static double[] MagnitudeDb(float[] samples, int offset, int size)
    {
        var analyzer = new Spectrum(size);
        if (offset >= 0 && offset <= samples.Length - size)
            return analyzer.Analyze(samples.AsSpan(offset, size));
        var padded = new float[size];
        for (int i = 0; i < size; i++)
        {
            int idx = offset + i;
            if (idx >= 0 && idx < samples.Length) padded[i] = samples[idx];
        }
        return analyzer.Analyze(padded);
    }

    /// <summary>固定点数的重复频谱计算。每个方向各用一个实例，输出数组下次调用时覆盖。</summary>
    public sealed class Spectrum
    {
        private readonly double[] _re, _im, _window, _db;

        public Spectrum(int size)
        {
            if (size < 2 || (size & (size - 1)) != 0) throw new ArgumentOutOfRangeException(nameof(size));
            _re = new double[size];
            _im = new double[size];
            _window = new double[size];
            _db = new double[size / 2];
            for (int i = 0; i < size; i++)
                _window[i] = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / (size - 1));
        }

        public double[] Analyze(ReadOnlySpan<float> samples)
        {
            if (samples.Length != _re.Length) throw new ArgumentException("FFT 输入长度不匹配", nameof(samples));
            for (int i = 0; i < samples.Length; i++) _re[i] = samples[i] * _window[i];
            Array.Clear(_im);
            Forward(_re, _im);
            for (int k = 0; k < _db.Length; k++)
            {
                double mag = Math.Sqrt(_re[k] * _re[k] + _im[k] * _im[k]) / _db.Length;
                _db[k] = 20.0 * Math.Log10(mag + 1e-12);
            }
            return _db;
        }
    }

    /// <summary>返回不大于 n 的最大 2 的幂。</summary>
    public static int FloorPow2(int n)
    {
        if (n < 1) return 0;
        int p = 1;
        while ((p << 1) <= n) p <<= 1;
        return p;
    }
}
