/*
 * FileTransfer.cs - 文件发送模拟：应用层文件传输协议（承载于 ATCP 可靠有序字节流之上）
 *
 * 线路格式（大端）：
 *   magic[4]="AFT1" | fileLen(4) | nameLen(2) | sha256[32] | name(nameLen) | payload(fileLen)
 *
 * 发送端(FileTxState) 将 [头部 + 文件字节] 拼为一条字节流, 分块经 atcp_send 送出；
 * 接收端(FileRxState) 累积交付字节, 解析头部后收满 fileLen 字节, 计算 SHA-256 与头部比对,
 * 得出“完整性是否一致”。收发两端各自独立, 支持双向互传。
 */

using System;
using System.Security.Cryptography;
using System.Text;

namespace SimCommon;

/// <summary>文件传输遥测快照（单个角色视角：本端发送进度 + 本端接收进度/结果）。</summary>
public readonly record struct FileTransferSnapshot(
    bool TxActive, string TxName, long TxTotal, long TxSent,
    bool RxActive, string RxName, long RxTotal, long RxReceived,
    bool RxComplete, bool RxVerified, string RxSavedPath);

/// <summary>发送端文件流：将头部+文件拼为字节流并按块产出。</summary>
public sealed class FileTxState
{
    private byte[] _stream = Array.Empty<byte>();
    private int _pos;

    public string Name { get; private set; } = "";
    public long FileLength { get; private set; }
    public bool Active => _pos < _stream.Length;
    /// <summary>已送出的文件“净荷”字节数（不含头部），用于进度显示。</summary>
    public long PayloadSent => Math.Max(0, Math.Min(FileLength, _pos - HeaderLen));
    public int HeaderLen { get; private set; }

    public void Begin(string name, byte[] fileBytes)
    {
        var nameB = Encoding.UTF8.GetBytes(name);
        byte[] sha = SHA256.HashData(fileBytes);
        HeaderLen = 42 + nameB.Length;             // magic4+len4+namelen2 + sha32 + name
        _stream = new byte[HeaderLen + fileBytes.Length];
        _stream[0] = (byte)'A'; _stream[1] = (byte)'F'; _stream[2] = (byte)'T'; _stream[3] = (byte)'1';
        WriteU32(_stream, 4, (uint)fileBytes.Length);
        WriteU16(_stream, 8, (ushort)nameB.Length);
        Array.Copy(sha, 0, _stream, 10, 32);
        Array.Copy(nameB, 0, _stream, 42, nameB.Length);
        Array.Copy(fileBytes, 0, _stream, HeaderLen, fileBytes.Length);
        _pos = 0;
        Name = name;
        FileLength = fileBytes.Length;
    }

    /// <summary>取下一块（推进内部位置）；返回 null 表示已全部取完。</summary>
    public byte[]? NextChunk(int maxChunk)
    {
        if (_pos >= _stream.Length) return null;
        int n = Math.Min(maxChunk, _stream.Length - _pos);
        var c = new byte[n];
        Array.Copy(_stream, _pos, c, 0, n);
        _pos += n;
        return c;
    }

    private static void WriteU32(byte[] b, int o, uint v)
    { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }
    private static void WriteU16(byte[] b, int o, ushort v)
    { b[o] = (byte)(v >> 8); b[o + 1] = (byte)v; }
}

/// <summary>接收端文件重组：累积字节流、解析头部、收满后 SHA-256 校验。</summary>
public sealed class FileRxState
{
    private byte[] _buf = new byte[8192];
    private int _len;
    private bool _headerParsed;
    private long _fileLen;
    private int _nameLen;
    private int _headerTotal;
    private byte[] _sha = Array.Empty<byte>();

    public bool Active { get; private set; }
    public bool Complete { get; private set; }
    public bool Verified { get; private set; }
    public string Name { get; private set; } = "";
    public long FileLength => _fileLen;
    public long Received { get; private set; }
    /// <summary>收满后的净荷（校验完成后有效）。</summary>
    public byte[]? Payload { get; private set; }

    public void Reset()
    {
        _len = 0; _headerParsed = false; _fileLen = 0; _nameLen = 0; _headerTotal = 0;
        _sha = Array.Empty<byte>(); Active = false; Complete = false; Verified = false;
        Name = ""; Received = 0; Payload = null;
    }

    /// <summary>喂入本次交付的字节，尝试推进解析/重组。</summary>
    public void Feed(byte[] data, int n)
    {
        if (Complete || n <= 0) return;
        EnsureCapacity(_len + n);
        Array.Copy(data, 0, _buf, _len, n);
        _len += n;
        Active = true;
        TryAdvance();
    }

    private void TryAdvance()
    {
        if (!_headerParsed)
        {
            if (_len < 10) return;
            if (_buf[0] != 'A' || _buf[1] != 'F' || _buf[2] != 'T' || _buf[3] != '1')
                return; // 头部未对齐/无效，等待更多字节（简化处理：不做重同步）
            _fileLen = ReadU32(_buf, 4);
            _nameLen = ReadU16(_buf, 8);
            _headerTotal = 42 + _nameLen;
            if (_len < _headerTotal) return;
            _sha = new byte[32];
            Array.Copy(_buf, 10, _sha, 0, 32);
            Name = Encoding.UTF8.GetString(_buf, 42, _nameLen);
            _headerParsed = true;
        }

        Received = Math.Min(_fileLen, Math.Max(0, _len - _headerTotal));
        if (_len - _headerTotal >= _fileLen)
        {
            var payload = new byte[_fileLen];
            Array.Copy(_buf, _headerTotal, payload, 0, (int)_fileLen);
            byte[] sha = SHA256.HashData(payload);
            Verified = BytesEqual(sha, _sha);
            Payload = payload;
            Received = _fileLen;
            Complete = true;
        }
    }

    private void EnsureCapacity(int need)
    {
        if (need <= _buf.Length) return;
        int cap = _buf.Length;
        while (cap < need) cap *= 2;
        Array.Resize(ref _buf, cap);
    }

    private static uint ReadU32(byte[] b, int o)
        => ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
    private static ushort ReadU16(byte[] b, int o) => (ushort)((b[o] << 8) | b[o + 1]);
    private static bool BytesEqual(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }
}
