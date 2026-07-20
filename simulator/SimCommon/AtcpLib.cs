/*
 * AtcpLib.cs - 可指定 DLL 路径的 ATCP 绑定
 *
 * 通过 NativeLibrary 动态加载指定的 atcp 动态库，并解析导出函数。
 *
 * 关键用途：ATCP 库为“单实例/单线程”设计（其全局 FFT plan g_fft_plan 等为进程级
 *   可变状态）。若在同一进程内运行两个 ATCP 实例（上位机 + 下位机），会因共享全局
 *   状态而崩溃（0xC0000005）。解决办法：让两个实例加载各自独立的 DLL 副本
 *   （atcp.dll / atcp2.dll）——不同文件路径 => Windows 视为不同模块 => 各自拥有
 *   独立的全局数据段，等效于“进程隔离”，但仍在同一进程内，便于统一编排与遥测。
 */

using System.Runtime.InteropServices;

namespace SimCommon;

/// <summary>加载并绑定一个 ATCP 动态库实例（可指定不同 DLL 路径以隔离全局状态）。</summary>
public sealed class AtcpLib : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr FnCreateDef(IntPtr cfg, ref AtcpPlatform p);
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

    private readonly IntPtr _handle;
    private readonly FnCreateDef _createDef;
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

        _createDef = Get<FnCreateDef>("atcp_create");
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
    }

    public IntPtr CreateDefault(ref AtcpPlatform p) => _createDef(IntPtr.Zero, ref p);
    public IntPtr CreateWithConfig(ref AtcpConfig cfg, ref AtcpPlatform p) => _createCfg(ref cfg, ref p);
    public void Destroy(IntPtr i) => _destroy(i);
    public int Connect(IntPtr i) => _connect(i);
    public int Accept(IntPtr i) => _accept(i);
    public int Disconnect(IntPtr i) => _disconnect(i);
    public int Tick(IntPtr i) => _tick(i);
    public int GetAudioBufSize(IntPtr i) => _audioBufSize(i);
    public int GetLinkQuality(IntPtr i) => _linkQuality(i);
    public int Reset(IntPtr i) => _reset(i);
    public int Send(IntPtr i, byte[] d, nuint len) => _send(i, d, len);
    public int Recv(IntPtr i, byte[] b, nuint len, out nuint received) => _recv(i, b, len, out received);
    public AtcpState GetState(IntPtr i) => _getState(i);
    public AtcpStats GetStats(IntPtr i) => _getStats(i);

    public void Dispose()
    {
        if (_handle != IntPtr.Zero) NativeLibrary.Free(_handle);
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
        if (File.Exists(src))
        {
            // 若目标不存在或较旧则复制
            if (!File.Exists(dst) || File.GetLastWriteTimeUtc(dst) < File.GetLastWriteTimeUtc(src))
                File.Copy(src, dst, overwrite: true);
        }
        return dst;
    }
}
