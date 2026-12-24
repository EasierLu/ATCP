/*
 * 仿真器内部的应用层分帧。复用 PRBS 的 8 字节头，保留 8184 B 净荷和原始 PRBS 帧。
 * 每次提交一个完整记录。atcp_recv 是字节流，可能只给半个头，也可能给多个记录。
 * 文件记录只包装一小段原始 AFT1 流，允许在分块之间插入回显和取消，不修改 C 协议。
 */
using System.Buffers.Binary;

namespace SimCommon;

internal enum RecordKind : ushort
{
    Prbs = 0x5052,       // PR
    Text = 0x5458,       // TX：请求回显
    Echo = 0x5445,       // TE：回显，不再回复
    FileData = 0x4644,   // FD
    FileCancel = 0x4643, // FC
}

internal sealed class SimFrame
{
    internal const int MaxBytes = 8192;
    internal const int HeaderBytes = 8;
    internal const int FileChunk = 2048;
    internal const int TextLimit = 1024;

    internal delegate void Handler(RecordKind kind, uint id, ReadOnlySpan<byte> frame);
    private readonly Handler _onRecord;
    private readonly byte[] _buffer = new byte[MaxBytes];
    private int _used;
    private int _needed = HeaderBytes;

    internal SimFrame(Handler onRecord) => _onRecord = onRecord;

    internal static void WriteHeader(Span<byte> data, RecordKind kind, uint id, int length)
    {
        BinaryPrimitives.WriteUInt16BigEndian(data, (ushort)kind);
        BinaryPrimitives.WriteUInt32LittleEndian(data[2..], id);
        BinaryPrimitives.WriteUInt16LittleEndian(data[6..], checked((ushort)length));
    }

    internal void Reset()
    {
        _used = 0;
        _needed = HeaderBytes;
    }

    // 统计本次读取中的 PRBS 正文字节。跨驻留窗口时不能把前一档的半帧算到下一档。
    internal int Feed(ReadOnlySpan<byte> input)
    {
        int payloadBytes = 0;
        while (!input.IsEmpty)
        {
            int n = Math.Min(_needed - _used, input.Length);
            if (_used >= HeaderBytes &&
                BinaryPrimitives.ReadUInt16BigEndian(_buffer) == (ushort)RecordKind.Prbs)
                payloadBytes += n;
            input[..n].CopyTo(_buffer.AsSpan(_used));
            _used += n;
            input = input[n..];
            if (_used < _needed) break;

            var kind = (RecordKind)BinaryPrimitives.ReadUInt16BigEndian(_buffer);
            if (_used == HeaderBytes)
            {
                int length = BinaryPrimitives.ReadUInt16LittleEndian(_buffer.AsSpan(6));
                bool valid = kind switch
                {
                    RecordKind.Prbs => length is >= 16 and <= MaxBytes - HeaderBytes,
                    RecordKind.FileData => length is > 0 and <= FileChunk - HeaderBytes,
                    RecordKind.FileCancel => length == 0,
                    RecordKind.Text or RecordKind.Echo => length is > 0 and <= TextLimit,
                    _ => false
                };
                if (!valid) throw new InvalidDataException($"无效的应用记录 {kind}，长度 {length}");
                _needed += length;
                if (length > 0) continue;
            }
            uint id = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(2));
            _onRecord(kind, id, _buffer.AsSpan(0, _used));
            Reset();
        }
        return payloadBytes;
    }
}
