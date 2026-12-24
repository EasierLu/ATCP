/*
 * AFT1 大端字节流，magic[4] | fileLen[4] | nameLen[2] | sha256[32] | UTF-8 名称 | 净荷。
 * 发送前分块读取摘要。接收端边写临时文件边计算摘要，验证完成后才公布文件名。
 */

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace SimCommon;

public readonly record struct FileTransferSnapshot(
    bool TxActive, string TxName, long TxTotal, long TxSent,
    bool RxActive, string RxName, long RxTotal, long RxReceived,
    bool RxComplete, bool RxVerified, string RxSavedPath, int RxCompletedCount)
{
    public int Queued { get; init; }
    public bool Hashing { get; init; }
}

public enum FileQueueResult { Queued, Full, InvalidName, TooLarge, Unavailable, NotRunning }

internal static class FileFrame
{
    internal const int FixedBytes = 42;
    internal const int MaxNameBytes = 1024;
    internal const int MemoryLimit = 16 * 1024 * 1024;
    internal static readonly UTF8Encoding Utf8 = new(false, true);

    internal static bool ValidName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameBytes) return false;
        try { return Utf8.GetByteCount(name) <= MaxNameBytes; }
        catch (EncoderFallbackException) { return false; }
    }
}

public sealed class FileTxState : IDisposable
{
    private Stream? _source;
    private byte[] _header = [];
    private int _headerPos;
    private IncrementalHash? _hash;
    private byte[]? _scratch;
    public string Name { get; private set; } = "";
    public long FileLength { get; private set; }
    public bool Active => _source != null;
    public bool Hashing => _hash != null;
    public long HashedBytes => Hashing ? _source!.Position : FileLength;
    public long PayloadSent { get; private set; }
    public int HeaderLen => _header.Length;

    internal void ClearCurrent()
    {
        _source?.Dispose();
        _source = null;
        _hash?.Dispose();
        _hash = null;
        _header = [];
        _headerPos = 0;
        FileLength = PayloadSent = 0;
        Name = "";
    }

    public void Begin(string name, byte[] fileBytes)
    {
        ArgumentNullException.ThrowIfNull(fileBytes);
        Begin(name, new MemoryStream(fileBytes, writable: false));
        while (Hashing) HashStep();
    }

    internal void Begin(string name, Stream source)
    {
        ClearCurrent();
        _source = source;
        try
        {
            if (!FileFrame.ValidName(name)) throw new ArgumentException("文件名无效", nameof(name));
            if (!source.CanSeek || source.Length > uint.MaxValue)
                throw new InvalidDataException("AFT1 需要可定位且长度不超过 4294967295 字节的文件");
            Name = name;
            FileLength = source.Length;
            int n = FileFrame.Utf8.GetByteCount(name);
            _header = new byte[FileFrame.FixedBytes + n];
            "AFT1"u8.CopyTo(_header);
            BinaryPrimitives.WriteUInt32BigEndian(_header.AsSpan(4), (uint)FileLength);
            BinaryPrimitives.WriteUInt16BigEndian(_header.AsSpan(8), (ushort)n);
            FileFrame.Utf8.GetBytes(name, _header.AsSpan(FileFrame.FixedBytes));
            source.Position = 0;
            _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        }
        catch { ClearCurrent(); throw; }
    }

    // 限制每次 tick 的读盘量，避免大文件预计算占住协议线程。
    internal void HashStep()
    {
        if (_hash == null || _source == null) return;
        _scratch ??= new byte[65536];
        int n = (int)Math.Min(FileLength - _source.Position, _scratch.Length);
        _source.ReadExactly(_scratch, 0, n);
        _hash.AppendData(_scratch, 0, n);
        if (_source.Position < FileLength) return;
        _hash.GetHashAndReset(_header.AsSpan(10, 32));
        _hash.Dispose();
        _hash = null;
        _source.Position = 0;
    }

    internal int ReadChunk(Span<byte> output)
    {
        if (_source == null || Hashing) return 0;
        int prefix = Math.Min(output.Length, _header.Length - _headerPos);
        _header.AsSpan(_headerPos, prefix).CopyTo(output);
        _headerPos += prefix;
        int n = (int)Math.Min(output.Length - prefix, FileLength - PayloadSent);
        _source.ReadExactly(output.Slice(prefix, n));
        PayloadSent += n;
        if (_headerPos == _header.Length && PayloadSent == FileLength)
        {
            _source.Dispose();
            _source = null;
        }
        return prefix + n;
    }

    public byte[]? NextChunk(int maxChunk)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxChunk);
        if (!Active) return null;
        var chunk = new byte[(int)Math.Min(maxChunk, HeaderLen - _headerPos + FileLength - PayloadSent)];
        ReadChunk(chunk);
        return chunk;
    }

    public void Dispose() => ClearCurrent();
}

public sealed class FileRxState : IDisposable
{
    private readonly byte[] _header = new byte[FileFrame.FixedBytes + FileFrame.MaxNameBytes];
    private int _used;
    private int _required = 10;
    private Stream? _sink;
    private IncrementalHash? _hash;
    private string? _tempPath;
    internal string? SaveDirectory { get; set; }
    internal event Action? FileCompleted;

    public bool Active => _used != 0;
    public bool Complete { get; private set; }
    public bool Verified { get; private set; }
    public string Name { get; private set; } = "";
    public long FileLength { get; private set; }
    public long Received { get; private set; }
    public byte[]? Payload { get; private set; }  // 仅供独立的有界内存模式
    public int CompletedCount { get; private set; }

    public void Reset()
    {
        ClearCurrent();
        CompletedCount = 0;
    }

    private void CloseOutput()
    {
        try { _sink?.Dispose(); }
        finally
        {
            _sink = null;
            _hash?.Dispose();
            _hash = null;
            if (_tempPath != null)
            {
                File.Delete(_tempPath);
                _tempPath = null;
            }
        }
    }

    internal void ClearCurrent()
    {
        _used = 0;
        _required = 10;
        Complete = Verified = false;
        Name = "";
        FileLength = Received = 0;
        Payload = null;
        CloseOutput();
    }

    private void StartOutput()
    {
        Name = FileFrame.Utf8.GetString(_header, FileFrame.FixedBytes, _used - FileFrame.FixedBytes);
        if (!FileFrame.ValidName(Name)) throw new InvalidDataException("AFT1 文件名无效");
        _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (SaveDirectory == null) _sink = new MemoryStream();
        else
        {
            Directory.CreateDirectory(SaveDirectory);
            string temp = Path.Combine(SaveDirectory, $".aft-{Guid.NewGuid():N}.part");
            _sink = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
            _tempPath = temp;
        }
    }

    // 在接收目录内改名，保留同名旧文件。临时文件未提交时由 CloseOutput 清理。
    internal string Commit(string fileName)
    {
        if (!Verified || _tempPath == null || fileName != Path.GetFileName(fileName))
            throw new InvalidOperationException("接收文件尚未校验或目标名称无效");
        string dir = Path.GetDirectoryName(_tempPath)!;
        string stem = Path.GetFileNameWithoutExtension(fileName), ext = Path.GetExtension(fileName);
        for (int i = 1; ; i++)
        {
            // 重复发送的文件便于辨认。限制同一 tick 内顺序查找的次数，避免阻塞另一方向。
            string candidate = i == 1 ? fileName : i <= 100 ? $"{stem} ({i}){ext}" : $"{stem}-{Guid.NewGuid():N}{ext}";
            string path = Path.Combine(dir, candidate);
            if (i <= 100 && (File.Exists(path) || Directory.Exists(path))) continue;
            try { File.Move(_tempPath, path, overwrite: false); }
            catch (IOException) when (i <= 100 && (File.Exists(path) || Directory.Exists(path))) { continue; }
            _tempPath = null;
            return path;
        }
    }

    private void Finish()
    {
        Verified = _hash!.GetHashAndReset().AsSpan().SequenceEqual(_header.AsSpan(10, 32));
        Payload = Verified && _sink is MemoryStream m ? m.ToArray() : null;
        _sink!.Dispose();
        _sink = null;
        _used = 0;
        _required = 10;
        Complete = true;
        CompletedCount++;
        try { FileCompleted?.Invoke(); }
        finally { CloseOutput(); }
    }

    public void Feed(byte[] data, int n)
    {
        ArgumentNullException.ThrowIfNull(data);
        Feed(data.AsSpan(0, n));
    }

    internal void Feed(ReadOnlySpan<byte> input)
    {
        try
        {
            while (!input.IsEmpty)
            {
                if (_sink == null)
                {
                    if (_used == 0) ClearCurrent();
                    int take = Math.Min(_required - _used, input.Length);
                    input[..take].CopyTo(_header.AsSpan(_used));
                    _used += take;
                    input = input[take..];
                    if (_used < _required) return;
                    if (_required == 10)
                    {
                        FileLength = BinaryPrimitives.ReadUInt32BigEndian(_header.AsSpan(4));
                        int nameBytes = BinaryPrimitives.ReadUInt16BigEndian(_header.AsSpan(8));
                        if (!_header.AsSpan(0, 4).SequenceEqual("AFT1"u8) ||
                            nameBytes is < 1 or > FileFrame.MaxNameBytes ||
                            (SaveDirectory == null && FileLength > FileFrame.MemoryLimit))
                            throw new InvalidDataException("AFT1 文件头或长度无效");
                        _required = FileFrame.FixedBytes + nameBytes;
                        continue;
                    }
                    StartOutput();
                }

                int count = (int)Math.Min(input.Length, FileLength - Received);
                _sink!.Write(input[..count]);
                _hash!.AppendData(input[..count]);
                input = input[count..];
                Received += count;
                if (Received == FileLength) Finish();
            }
        }
        catch { ClearCurrent(); throw; }
    }

    public void Dispose() => ClearCurrent();
}
