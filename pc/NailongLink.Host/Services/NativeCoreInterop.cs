using System.Runtime.InteropServices;

namespace NailongLink.Host.Services;

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
public struct NlMonitorInfo
{
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
    public string DeviceName;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
    public string FriendlyName;
    public int Left;
    public int Top;
    public int Width;
    public int Height;
    public int RefreshHz;
    public int IsPrimary;
    public uint AdapterVendorId;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
public struct NlConfig
{
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
    public string DeviceName;
    public int OutputWidth;
    public int OutputHeight;
    public int Fps;
    public int BitrateKbps;
    public int Codec; // 0=HEVC, 1=H264
    public int CrispStaticEnabled;
    public int CrispDelayMs;
    public int PowerSaveEnabled;
    public int PowerSaveDelayMs;
    public int DrawCursor;
}

[StructLayout(LayoutKind.Sequential)]
public struct NlRuntimeConfig
{
    public int BitrateKbps;
    public int CrispStaticEnabled;
    public int CrispDelayMs;
    public int PowerSaveEnabled;
    public int PowerSaveDelayMs;
    public int DrawCursor;
    public int KeyframeIntervalMs;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
public struct NlCoreStats
{
    public double CaptureFps;
    public double EncodeFps;
    public double AvgCaptureMs;
    public double AvgEncodeMs;
    public ulong EncodedFrames;
    public ulong CrispFrames;
    public ulong SkippedStaticTicks;
    public uint CurrentBitrateKbps;
    public int CaptureWidth;
    public int CaptureHeight;
    public int OutputWidth;
    public int OutputHeight;
    public int IsIdlePowerSave;
    public int UsingCrossAdapterBridge;
    public int ActiveCodec;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
    public string EncoderName;
}

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
public delegate void NlEncodedFrameCallback(
    IntPtr userData,
    IntPtr data,
    uint size,
    uint frameSeq,
    ulong captureTimestampUs,
    int isKeyframe,
    int codec);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
public delegate void NlCrispFrameCallback(
    IntPtr userData,
    IntPtr pngData,
    uint pngSize,
    uint frameSeq,
    ushort width,
    ushort height);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
public delegate void NlLogCallback(
    IntPtr userData,
    int level,
    [MarshalAs(UnmanagedType.LPUTF8Str)] string message);

[StructLayout(LayoutKind.Sequential)]
public struct NlCallbacks
{
    public IntPtr UserData;
    public IntPtr OnEncodedFrame;
    public IntPtr OnCrispFrame;
    public IntPtr OnLog;
}

public static class NativeCoreMethods
{
    private const string DllName = "NailongCore.dll";

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int nl_enumerate_monitors([Out] NlMonitorInfo[] outMonitors, int maxCount);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr nl_create(ref NlConfig cfg, NlCallbacks callbacks);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int nl_start(IntPtr handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void nl_stop(IntPtr handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void nl_destroy(IntPtr handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int nl_reconfigure(IntPtr handle, ref NlRuntimeConfig cfg);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void nl_force_idr(IntPtr handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int nl_get_stats(IntPtr handle, out NlCoreStats outStats);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern ulong nl_now_us();
}

public sealed class NativeCaptureEngine : IDisposable
{
    private IntPtr _handle;
    private readonly NlEncodedFrameCallback _onVideo;
    private readonly NlCrispFrameCallback _onCrisp;
    private readonly NlLogCallback _onLog;

    public event Action<byte[], uint, ulong, bool, int>? EncodedFrame;
    public event Action<byte[], uint, ushort, ushort>? CrispFrame;
    public event Action<int, string>? LogMessage;

    public NativeCaptureEngine()
    {
        _onVideo = OnVideoThunk;
        _onCrisp = OnCrispThunk;
        _onLog = OnLogThunk;
    }

    public static List<NlMonitorInfo> EnumerateMonitors()
    {
        try
        {
            var arr = new NlMonitorInfo[16];
            int count = NativeCoreMethods.nl_enumerate_monitors(arr, arr.Length);
            return arr.Take(Math.Max(0, count)).ToList();
        }
        catch
        {
            return [];
        }
    }

    public bool Start(NlConfig cfg)
    {
        Stop();
        var cbs = new NlCallbacks
        {
            UserData = IntPtr.Zero,
            OnEncodedFrame = Marshal.GetFunctionPointerForDelegate(_onVideo),
            OnCrispFrame = Marshal.GetFunctionPointerForDelegate(_onCrisp),
            OnLog = Marshal.GetFunctionPointerForDelegate(_onLog)
        };
        _handle = NativeCoreMethods.nl_create(ref cfg, cbs);
        if (_handle == IntPtr.Zero) return false;
        return NativeCoreMethods.nl_start(_handle) != 0;
    }

    public void Reconfigure(NlRuntimeConfig rc)
    {
        if (_handle != IntPtr.Zero)
            NativeCoreMethods.nl_reconfigure(_handle, ref rc);
    }

    public void ForceIdr()
    {
        if (_handle != IntPtr.Zero)
            NativeCoreMethods.nl_force_idr(_handle);
    }

    public NlCoreStats GetStats()
    {
        if (_handle != IntPtr.Zero && NativeCoreMethods.nl_get_stats(_handle, out var s) != 0)
            return s;
        return default;
    }

    public static ulong NowUs()
    {
        try { return NativeCoreMethods.nl_now_us(); }
        catch { return (ulong)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000L); }
    }

    public void Stop()
    {
        if (_handle != IntPtr.Zero)
        {
            var h = _handle;
            _handle = IntPtr.Zero;
            NativeCoreMethods.nl_stop(h);
            NativeCoreMethods.nl_destroy(h);
        }
    }

    public void Dispose() => Stop();

    private void OnVideoThunk(IntPtr ud, IntPtr data, uint size, uint frameSeq, ulong captureTimestampUs, int isKeyframe, int codec)
    {
        if (size == 0 || data == IntPtr.Zero) return;
        var buf = new byte[size];
        Marshal.Copy(data, buf, 0, (int)size);
        EncodedFrame?.Invoke(buf, frameSeq, captureTimestampUs, isKeyframe != 0, codec);
    }

    private void OnCrispThunk(IntPtr ud, IntPtr pngData, uint pngSize, uint frameSeq, ushort width, ushort height)
    {
        if (pngSize == 0 || pngData == IntPtr.Zero) return;
        var buf = new byte[pngSize];
        Marshal.Copy(pngData, buf, 0, (int)pngSize);
        CrispFrame?.Invoke(buf, frameSeq, width, height);
    }

    private void OnLogThunk(IntPtr ud, int level, string message)
    {
        LogMessage?.Invoke(level, message);
    }
}
