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
using System.Buffers.Binary;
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
    public void FillBytes(byte[] buf, int len) => FillBytes(buf.AsSpan(0, len));

    internal void FillBytes(Span<byte> buf)
    {
        for (int i = 0; i < buf.Length; i++)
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
    long BytesReceived, double DeliveredBer)
{
    public long RepeatedOrLate { get; init; }
}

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

    private readonly Prbs _generator;
    private readonly byte[] _expected;
    private readonly byte[] _rx;
    private int _filled;
    private uint _txSeq, _nextRx;
    private long _framesSent, _framesReceived, _seqGaps, _late;
    private long _bitsChecked, _bitErrors, _bytesReceived;
    private readonly object _lock = new();

    public PrbsTester(int order = 15, int payloadBytes = 256)
    {
        if (payloadBytes > 8192 - HeaderLen) throw new ArgumentOutOfRangeException(nameof(payloadBytes));
        _generator = new Prbs(order);
        Order = _generator.Order;
        PayloadBytes = Math.Max(16, payloadBytes);
        _expected = new byte[8192 - HeaderLen];
        _rx = new byte[HeaderLen + PayloadBytes];
    }

    private void GeneratePayload(uint seq, Span<byte> dst)
    {
        _generator.Reset(unchecked(seq * 2654435761u) | 1u);
        _generator.FillBytes(dst);
    }

    private void WriteFrame(Span<byte> frame)
    {
        frame[0] = Magic0;
        frame[1] = Magic1;
        BinaryPrimitives.WriteUInt32LittleEndian(frame[2..], _txSeq);
        BinaryPrimitives.WriteUInt16LittleEndian(frame[6..], (ushort)(frame.Length - HeaderLen));
        GeneratePayload(_txSeq, frame[HeaderLen..]);
    }

    /// <summary>独立使用时构造一帧并计为已发送。</summary>
    public byte[] BuildFrame()
    {
        lock (_lock)
        {
            var frame = new byte[HeaderLen + PayloadBytes];
            WriteFrame(frame);
            _txSeq = unchecked(_txSeq + 1);
            _framesSent++;
            return frame;
        }
    }

    // 引擎遇忙时保留待发帧，只有原生发送槽接受后才推进序号。
    internal void PrepareFrame(Span<byte> frame)
    {
        lock (_lock) WriteFrame(frame);
    }

    internal void Submitted()
    {
        lock (_lock)
        {
            _txSeq = unchecked(_txSeq + 1);
            _framesSent++;
        }
    }

    public void Feed(byte[] data, int n) => FeedAndCount(data.AsSpan(0, n));

    internal int FeedAndCount(ReadOnlySpan<byte> data)
    {
        lock (_lock)
        {
            int count = 0;
            _bytesReceived += data.Length;
            while (!data.IsEmpty)
            {
                int need = _filled < HeaderLen ? HeaderLen : _rx.Length;
                int n = Math.Min(data.Length, need - _filled);
                data[..n].CopyTo(_rx.AsSpan(_filled));
                _filled += n;
                data = data[n..];
                if (_filled == HeaderLen && (_rx[0] != Magic0 || _rx[1] != Magic1 ||
                    BinaryPrimitives.ReadUInt16LittleEndian(_rx.AsSpan(6)) != PayloadBytes))
                {
                    // 只在无效头内找下一个可能的起点，保留跨读操作的半个头。
                    int skip = 1;
                    while (skip < HeaderLen && _rx[skip] != Magic0) skip++;
                    _filled -= skip;
                    _rx.AsSpan(skip, _filled).CopyTo(_rx);
                }
                if (_filled != _rx.Length) continue;
                CheckPayload(BinaryPrimitives.ReadUInt32LittleEndian(_rx.AsSpan(2)), _rx.AsSpan(HeaderLen));
                _filled = 0;
                count++;
            }
            return count;
        }
    }

    // 在线调整净荷后，上一档长度的记录可能仍在路上。以实际收到的完整记录为准。
    internal void AcceptRecord(uint seq, ReadOnlySpan<byte> payload)
    {
        lock (_lock)
        {
            _bytesReceived += HeaderLen + payload.Length;
            CheckPayload(seq, payload);
        }
    }

    private void CheckPayload(uint seq, ReadOnlySpan<byte> payload)
    {
        GeneratePayload(seq, _expected.AsSpan(0, payload.Length));
        for (int k = 0; k < payload.Length; k++)
            _bitErrors += BitOperations.PopCount((uint)(payload[k] ^ _expected[k]));
        _bitsChecked += payload.Length * 8;
        _framesReceived++;
        // 在半个序号空间内判断先后，回绕、迟到和重复不会产生巨大的假缺口。
        uint gap = unchecked(seq - _nextRx);
        if (gap <= int.MaxValue)
        {
            _seqGaps += gap;
            _nextRx = unchecked(seq + 1);
        }
        else _late++;
    }

    /// <summary>断线时丢弃旧会话的半帧，保留累计计数与序号。</summary>
    public void DiscardPartial()
    {
        lock (_lock) _filled = 0;
    }

    public PrbsSnapshot Snapshot()
    {
        lock (_lock)
        {
            double ber = _bitsChecked > 0 ? (double)_bitErrors / _bitsChecked : 0.0;
            return new PrbsSnapshot(_framesSent, _framesReceived, _seqGaps,
                _bitsChecked, _bitErrors, _bytesReceived, ber) { RepeatedOrLate = _late };
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _txSeq = _nextRx = 0;
            _filled = 0;
            _framesSent = _framesReceived = _seqGaps = _late = 0;
            _bitsChecked = _bitErrors = _bytesReceived = 0;
        }
    }
}
