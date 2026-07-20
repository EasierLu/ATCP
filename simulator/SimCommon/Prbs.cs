/*
 * Prbs.cs - 伪随机比特序列 (PRBS) 生成与校验
 *
 * 用于端到端性能测试：发送端发送已知 PRBS 载荷，接收端逐比特比对，
 * 统计交付比特错误、帧交付率、序号缺口（丢帧）与有效吞吐。
 *
 * 说明：ATCP 具备 CRC/RS/ARQ，交付数据通常无误码（交付BER≈0），
 *       因此 PRBS 主要度量 goodput / 丢帧 / 完整性；BER 字段用于校验交付正确性。
 */

using System;
using System.Collections.Generic;
using System.Numerics;

namespace SimCommon;

/// <summary>线性反馈移位寄存器 PRBS 生成器（支持 PRBS-9 / PRBS-15）。</summary>
public sealed class Prbs
{
    private uint _state;
    private readonly uint _mask;
    private readonly int _tapA;   // 反馈抽头位（1-based）
    private readonly int _tapB;

    public int Order { get; }

    public Prbs(int order, uint seed = 0x1)
    {
        Order = order;
        _mask = (order >= 32) ? 0xFFFFFFFFu : ((1u << order) - 1u);
        switch (order)
        {
            case 9:  _tapA = 9;  _tapB = 5;  break;   // x^9 + x^5 + 1
            case 15: _tapA = 15; _tapB = 14; break;   // x^15 + x^14 + 1
            case 7:  _tapA = 7;  _tapB = 6;  break;   // x^7 + x^6 + 1
            default: _tapA = 15; _tapB = 14; Order = 15; _mask = (1u << 15) - 1u; break;
        }
        Reset(seed);
    }

    public void Reset(uint seed)
    {
        _state = seed & _mask;
        if (_state == 0) _state = 1;
    }

    /// <summary>产生下一个比特。</summary>
    public int NextBit()
    {
        int a = (int)((_state >> (_tapA - 1)) & 1u);
        int b = (int)((_state >> (_tapB - 1)) & 1u);
        int fb = a ^ b;
        _state = ((_state << 1) | (uint)fb) & _mask;
        return fb;
    }

    /// <summary>填充一段字节（每字节 8 比特，MSB 优先）。</summary>
    public void FillBytes(byte[] buf, int len)
    {
        for (int i = 0; i < len; i++)
        {
            int v = 0;
            for (int b = 0; b < 8; b++) v = (v << 1) | NextBit();
            buf[i] = (byte)v;
        }
    }
}

/// <summary>PRBS 测试快照。</summary>
public readonly record struct PrbsSnapshot(
    long FramesSent, long FramesReceived, long SeqGaps,
    long BitsChecked, long BitErrors,
    long BytesReceived, double DeliveredBer);

/// <summary>
/// PRBS 端到端测试器：封装发送端载荷生成与接收端解析/校验。
/// 帧格式：magic(2='P','R') | seq(4 LE) | len(2 LE) | payload(len, 由 seq 决定的确定性 PRBS)。
/// </summary>
public sealed class PrbsTester
{
    private const byte Magic0 = (byte)'P';
    private const byte Magic1 = (byte)'R';
    private const int HeaderLen = 8;

    public int Order { get; }
    public int PayloadBytes { get; }

    // 发送端
    private uint _txSeq;

    // 接收端
    private readonly List<byte> _rx = new(4096);
    private long _framesSent, _framesReceived, _seqGaps;
    private long _bitsChecked, _bitErrors, _bytesReceived;
    private long _lastSeq = -1;
    private readonly object _lock = new();

    public PrbsTester(int order = 15, int payloadBytes = 256)
    {
        Order = order;
        PayloadBytes = Math.Max(16, payloadBytes);
    }

    /// <summary>由序号派生确定性载荷（收发两端一致）。</summary>
    private void GeneratePayload(uint seq, byte[] dst)
    {
        uint seed = (seq * 2654435761u) | 1u;
        var g = new Prbs(Order, seed);
        g.FillBytes(dst, PayloadBytes);
    }

    /// <summary>构造下一帧待发送数据。</summary>
    public byte[] BuildFrame()
    {
        uint seq;
        lock (_lock) { seq = _txSeq++; _framesSent++; }

        var frame = new byte[HeaderLen + PayloadBytes];
        frame[0] = Magic0;
        frame[1] = Magic1;
        frame[2] = (byte)(seq & 0xFF);
        frame[3] = (byte)((seq >> 8) & 0xFF);
        frame[4] = (byte)((seq >> 16) & 0xFF);
        frame[5] = (byte)((seq >> 24) & 0xFF);
        frame[6] = (byte)(PayloadBytes & 0xFF);
        frame[7] = (byte)((PayloadBytes >> 8) & 0xFF);
        var payload = new byte[PayloadBytes];
        GeneratePayload(seq, payload);
        Array.Copy(payload, 0, frame, HeaderLen, PayloadBytes);
        return frame;
    }

    /// <summary>喂入接收到的字节，解析并校验完整帧。</summary>
    public void Feed(byte[] data, int n)
    {
        lock (_lock)
        {
            for (int i = 0; i < n; i++) _rx.Add(data[i]);
            _bytesReceived += n;
            ParseFrames();
        }
    }

    private void ParseFrames()
    {
        int pos = 0;
        var expected = new byte[PayloadBytes];

        while (true)
        {
            // 寻找 magic
            while (pos + 1 < _rx.Count && !(_rx[pos] == Magic0 && _rx[pos + 1] == Magic1))
                pos++;

            if (pos + HeaderLen > _rx.Count) break;   // 头不完整

            uint seq = (uint)(_rx[pos + 2] | (_rx[pos + 3] << 8) | (_rx[pos + 4] << 16) | (_rx[pos + 5] << 24));
            int len = _rx[pos + 6] | (_rx[pos + 7] << 8);
            if (len != PayloadBytes) { pos++; continue; }  // 载荷长度不符，跳过（重新找 magic）

            if (pos + HeaderLen + len > _rx.Count) break;  // 载荷不完整，等待更多

            // 校验
            GeneratePayload(seq, expected);
            long errBits = 0;
            for (int k = 0; k < len; k++)
            {
                int diff = _rx[pos + HeaderLen + k] ^ expected[k];
                errBits += BitOperations.PopCount((uint)(byte)diff);
            }
            _bitsChecked += (long)len * 8;
            _bitErrors += errBits;
            _framesReceived++;

            if (_lastSeq >= 0 && seq > (uint)_lastSeq + 1)
                _seqGaps += seq - (uint)_lastSeq - 1;
            _lastSeq = seq;

            pos += HeaderLen + len;
        }

        // 移除已处理字节
        if (pos > 0) _rx.RemoveRange(0, pos);
    }

    public PrbsSnapshot Snapshot()
    {
        lock (_lock)
        {
            double ber = _bitsChecked > 0 ? (double)_bitErrors / _bitsChecked : 0.0;
            return new PrbsSnapshot(_framesSent, _framesReceived, _seqGaps,
                _bitsChecked, _bitErrors, _bytesReceived, ber);
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _txSeq = 0; _rx.Clear();
            _framesSent = _framesReceived = _seqGaps = 0;
            _bitsChecked = _bitErrors = _bytesReceived = 0;
            _lastSeq = -1;
        }
    }
}
