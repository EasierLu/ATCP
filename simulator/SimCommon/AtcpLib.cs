/*
 * AtcpLib.cs - 可指定 DLL 路径的 ATCP 绑定
 *
 * 通过 NativeLibrary 动态加载指定的 atcp 动态库，并解析导出函数。
 *
 * 每个端点加载独立的原生库副本，隔离 FFT 缓存和工作区。所有调用保持串行。
 */

using System.Runtime.InteropServices;

namespace SimCommon;

/// <summary>加载并绑定一个 ATCP 动态库实例（可指定不同 DLL 路径以隔离全局状态）。</summary>
public sealed class AtcpLib : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int FnCheckAbi(uint version, nuint config, nuint platform, nuint stats, nuint diagnostics);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate AtcpStatus FnValidate(ref AtcpConfig cfg);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nuint FnMemoryRequired(ref AtcpConfig cfg);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr FnCreateCfg(ref AtcpConfig cfg, ref AtcpPlatform p);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FnDestroy(IntPtr i);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int FnInt(IntPtr i);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int FnSend(IntPtr i, byte[] d, nuint len);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int FnRecv(IntPtr i, byte[] b, nuint len, out nuint received);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate AtcpState FnState(IntPtr i);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate AtcpStats FnStats(IntPtr i);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int FnDiagnostics(IntPtr i, out AtcpDiagnostics d);

    private IntPtr _handle;
    private readonly FnValidate _validate;
    private readonly FnMemoryRequired _memoryRequired;
    private readonly FnDiagnostics _diagnostics;
    private readonly FnCreateCfg _createCfg;
    private readonly FnDestroy _destroy;
    private readonly FnInt _connect, _accept, _disconnect, _tick, _audioBufSize, _linkQuality, _reset;
    private readonly FnSend _send;
    private readonly FnRecv _recv;
    private readonly FnState _getState;
    private readonly FnStats _getStats;

    public string DllPath { get; }

    /// <summary>加载指定的 ATCP 动态库（可为 "atcp" 名称或完整路径）。</summary>
    public AtcpLib(string dllNameOrPath)
    {
        DllPath = dllNameOrPath;
        _handle = NativeLibrary.Load(dllNameOrPath);

        T Get<T>(string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_handle, name));

        try
        {
            var check = Get<FnCheckAbi>("atcp_check_abi");
            if (check(AtcpNative.AbiVersion, (nuint)Marshal.SizeOf<AtcpConfig>(), (nuint)Marshal.SizeOf<AtcpPlatform>(),
                      (nuint)Marshal.SizeOf<AtcpStats>(), (nuint)Marshal.SizeOf<AtcpDiagnostics>()) != 0)
                throw new BadImageFormatException("ATCP 原生布局与仿真器不一致，请同时重建 DLL 和仿真器。");
            _validate = Get<FnValidate>("atcp_config_validate");
            _memoryRequired = Get<FnMemoryRequired>("atcp_memory_required");
            _createCfg = Get<FnCreateCfg>("atcp_create");
            _destroy = Get<FnDestroy>("atcp_destroy");
            _connect = Get<FnInt>("atcp_connect");
            _accept = Get<FnInt>("atcp_accept");
            _disconnect = Get<FnInt>("atcp_disconnect");
            _tick = Get<FnInt>("atcp_tick");
            _audioBufSize = Get<FnInt>("atcp_get_audio_buf_size");
            _linkQuality = Get<FnInt>("atcp_get_link_quality");
            _reset = Get<FnInt>("atcp_reset");
            _send = Get<FnSend>("atcp_send");
            _recv = Get<FnRecv>("atcp_recv");
            _getState = Get<FnState>("atcp_get_state");
            _getStats = Get<FnStats>("atcp_get_stats");
            _diagnostics = Get<FnDiagnostics>("atcp_get_diagnostics");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public AtcpStatus Validate(ref AtcpConfig cfg) => _validate(ref cfg);
    public nuint MemoryRequired(ref AtcpConfig cfg) => _memoryRequired(ref cfg);
    public IntPtr CreateWithConfig(ref AtcpConfig cfg, ref AtcpPlatform p) => _createCfg(ref cfg, ref p);
    public void Destroy(IntPtr i) => _destroy(i);
    public int Connect(IntPtr i) => _connect(i);
    public int Accept(IntPtr i) => _accept(i);
    public int Disconnect(IntPtr i) => _disconnect(i);
    public int Tick(IntPtr i) => _tick(i);
    public int GetAudioBufSize(IntPtr i) => _audioBufSize(i);
    public int GetLinkQuality(IntPtr i) => _linkQuality(i);
    public int Reset(IntPtr i) => _reset(i);
    public int Send(IntPtr i, byte[] d, nuint len)
    {
        ArgumentNullException.ThrowIfNull(d);
        if (len > (nuint)d.Length) throw new ArgumentOutOfRangeException(nameof(len));
        return _send(i, d, len);
    }
    public int Recv(IntPtr i, byte[] b, nuint len, out nuint received)
    {
        ArgumentNullException.ThrowIfNull(b);
        if (len > (nuint)b.Length) throw new ArgumentOutOfRangeException(nameof(len));
        return _recv(i, b, len, out received);
    }
    public AtcpState GetState(IntPtr i) => _getState(i);
    public AtcpStats GetStats(IntPtr i) => _getStats(i);

    public AtcpDiagnostics GetDiagnostics(IntPtr i)
        => _diagnostics(i, out var result) == 0 ? result :
           throw new InvalidOperationException("读取 ATCP 诊断失败。");

    public void Dispose()
    {
        IntPtr handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (handle != IntPtr.Zero) NativeLibrary.Free(handle);
    }

    /// <summary>
    /// 确保存在一个独立的 DLL 副本（如 atcp2.dll），用于在同一进程内隔离第二个实例的全局状态。
    /// 返回副本的完整路径。
    /// </summary>
    public static string EnsureIsolatedCopy(string sourceDllName = "atcp.dll", string copyName = "atcp2.dll")
    {
        string baseDir = AppContext.BaseDirectory;
        string src = Path.Combine(baseDir, sourceDllName);
        string dst = Path.Combine(baseDir, copyName);
        if (!File.Exists(src)) throw new FileNotFoundException("找不到原生库", src);
        if (string.Equals(Path.GetFullPath(src), Path.GetFullPath(dst), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("隔离副本必须使用独立路径", nameof(copyName));
        // 回切 Debug 或较早构建时不能依赖时间戳。
        if (!File.Exists(dst) || !File.ReadAllBytes(src).AsSpan().SequenceEqual(File.ReadAllBytes(dst)))
            File.Copy(src, dst, overwrite: true);
        return dst;
    }
}
