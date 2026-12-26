using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using NailongLink.Host.Views;

namespace NailongLink.Host.Services;

/// <summary>
/// Controls host physical screen state while a tablet is connected:
/// - "none": normal
/// - "turn_off": prefers Windows CCD SetDisplayConfig (with blittable 72B/64B structs and (0,0) origin shift)
///   to genuinely disable physical monitor paths while keeping the Parsec virtual display active; falls back
///   to a click-through, WDA_EXCLUDEFROMCAPTURE pure-black overlay when mirroring or if CCD rejects.
/// - "screensaver": OLED-safe drifting NAILONG LINK clock overlay excluded from DXGI capture.
/// </summary>
public sealed class HostScreenGuardService : IDisposable
{
    private readonly object _lock = new();
    private readonly List<HostScreensaverWindow> _overlays = [];
    private DISPLAYCONFIG_PATH_INFO[]? _savedPaths;
    private DISPLAYCONFIG_MODE_INFO[]? _savedModes;
    private bool _topologyModified;
    private bool _executionStateHeld;

    public string CurrentMode { get; private set; } = "none";

    // Exposed internal sizes for strict P/Invoke layout unit testing
    public static int DisplayConfigPathInfoSize => Marshal.SizeOf<DISPLAYCONFIG_PATH_INFO>();
    public static int DisplayConfigModeInfoSize => Marshal.SizeOf<DISPLAYCONFIG_MODE_INFO>();

    public static string NormalizeMode(string? mode) => mode?.ToLowerInvariant() switch
    {
        "turn_off" => "turn_off",
        "screensaver" => "screensaver",
        _ => "none"
    };

    /// <summary>
    /// Pure helper for determining which physical monitors should receive the blackout/screensaver overlay.
    /// </summary>
    public static List<string> SelectOverlayTargetDeviceNames(
        IReadOnlyList<string> allScreens,
        string activeStreamDevice,
        bool isVirtualDisplay)
    {
        if (allScreens.Count == 0) return [];
        if (isVirtualDisplay && !string.IsNullOrEmpty(activeStreamDevice))
        {
            return allScreens
                .Where(s => !string.Equals(s, activeStreamDevice, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        // Mirror mode: overlay all monitors (WDA_EXCLUDEFROMCAPTURE hides it from DXGI capture!)
        return allScreens.ToList();
    }

    /// <summary>
    /// Pure blittable helper that shifts a DISPLAYCONFIG_SOURCE_MODE (infoType == 1) to origin (0,0)
    /// while preserving width, height, and pixelFormat.
    /// Layout of DISPLAYCONFIG_SOURCE_MODE inside modeData:
    ///   offset 0:  uint width
    ///   offset 4:  uint height
    ///   offset 8:  uint pixelFormat
    ///   offset 12: int position.x
    ///   offset 16: int position.y
    /// </summary>
    public static void ShiftSourceModeToOrigin(ref DISPLAYCONFIG_MODE_INFO mode)
    {
        if (mode.infoType != DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE) return;
        mode.d1 &= 0x00000000FFFFFFFFUL; // Preserve pixelFormat (bytes 8..11), zero position.x (bytes 12..15)
        mode.d2 &= 0xFFFFFFFF00000000UL; // Zero position.y (bytes 16..19), preserve upper bytes
    }

    /// <summary>Helper for unit testing DISPLAYCONFIG_SOURCE_MODE layout round-trips.</summary>
    public static (uint Width, uint Height, uint PixelFormat, int PosX, int PosY) ReadSourceModeFields(DISPLAYCONFIG_MODE_INFO mode)
    {
        uint width = (uint)(mode.d0 & 0xFFFFFFFFUL);
        uint height = (uint)(mode.d0 >> 32);
        uint pixelFormat = (uint)(mode.d1 & 0xFFFFFFFFUL);
        int posX = unchecked((int)(mode.d1 >> 32));
        int posY = unchecked((int)(mode.d2 & 0xFFFFFFFFUL));
        return (width, height, pixelFormat, posX, posY);
    }

    public static DISPLAYCONFIG_MODE_INFO CreateSourceModeForTest(uint width, uint height, uint pixelFormat, int posX, int posY) => new()
    {
        infoType = DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE,
        d0 = width | ((ulong)height << 32),
        d1 = pixelFormat | ((ulong)(uint)posX << 32),
        d2 = (uint)posY
    };

    public (bool Ok, string Message) ApplyMode(string mode, string activeStreamDeviceName, bool isVirtualDisplay)
    {
        mode = NormalizeMode(mode);
        if (mode == "none")
        {
            Restore();
            return (true, "已恢复本机屏幕正常显示");
        }

        // Snapshot and close previous overlays OUTSIDE _lock before dispatching to UI thread (prevents deadlocks!)
        var oldOverlays = TakeOverlays();
        CloseOverlaysOnUi(oldOverlays);

        bool needRestoreTopology;
        lock (_lock)
        {
            needRestoreTopology = (mode == "screensaver" && _topologyModified);
            if (needRestoreTopology) RestoreTopologyLocked();
            HoldSystemAwakeLocked();
            CurrentMode = mode;
        }

        if (mode == "turn_off")
        {
            if (isVirtualDisplay && !string.IsNullOrEmpty(activeStreamDeviceName) && Screen.AllScreens.Length > 1)
            {
                var (ccdOk, ccdErr) = TryDisablePhysicalPathsExcept(activeStreamDeviceName);
                if (ccdOk)
                {
                    return (true, $"已通过 SetDisplayConfig 熄灭本机物理屏幕（仅保留虚拟副屏 {activeStreamDeviceName}）");
                }
                ShowOverlays(HostOverlayMode.Blackout, activeStreamDeviceName, isVirtualDisplay);
                return (true, $"硬件熄屏返回 {ccdErr}，已切换 WDA_EXCLUDEFROMCAPTURE 纯黑熄屏遮罩");
            }

            // Mirror / single-monitor mode: pure-black click-through overlay excluded from DXGI capture
            // (never breaks capture or wakes up on tablet input!)
            ShowOverlays(HostOverlayMode.Blackout, activeStreamDeviceName, isVirtualDisplay);
            return (true, "已切换本机纯黑熄屏遮罩（镜像/单屏模式，DXGI 抓屏不可见且点击穿透）");
        }

        ShowOverlays(HostOverlayMode.Screensaver, activeStreamDeviceName, isVirtualDisplay);
        return (true, "已进入 NAILONG LINK 本机屏保（漂移时钟，DXGI 抓屏不可见）");
    }

    public void Restore()
    {
        var oldOverlays = TakeOverlays();
        CloseOverlaysOnUi(oldOverlays);

        lock (_lock)
        {
            if (_topologyModified)
            {
                RestoreTopologyLocked();
            }
            ReleaseSystemAwakeLocked();
            CurrentMode = "none";
        }
    }

    public void Dispose() => Restore();

    private List<HostScreensaverWindow> TakeOverlays()
    {
        lock (_lock)
        {
            if (_overlays.Count == 0) return [];
            var list = _overlays.ToList();
            _overlays.Clear();
            return list;
        }
    }

    private void ShowOverlays(HostOverlayMode overlayMode, string activeStreamDeviceName, bool isVirtualDisplay)
    {
        var app = System.Windows.Application.Current;
        if (app == null) return;

        var allScreens = Screen.AllScreens;
        var targets = SelectOverlayTargetDeviceNames(
            allScreens.Select(s => s.DeviceName).ToList(),
            activeStreamDeviceName,
            isVirtualDisplay);

        var targetSet = new HashSet<string>(targets, StringComparer.OrdinalIgnoreCase);
        var boundsList = allScreens
            .Where(s => targetSet.Contains(s.DeviceName))
            .Select(s => s.Bounds)
            .ToList();

        if (boundsList.Count == 0) return;

        // Dispatch WITHOUT holding _lock so UI thread never deadlocks with TCP thread
        var created = new List<HostScreensaverWindow>();
        app.Dispatcher.Invoke(() =>
        {
            foreach (var rect in boundsList)
            {
                var win = new HostScreensaverWindow(rect, overlayMode);
                created.Add(win);
                win.Show();
            }
        });

        lock (_lock)
        {
            _overlays.AddRange(created);
        }
    }

    private static void CloseOverlaysOnUi(List<HostScreensaverWindow> toClose)
    {
        if (toClose.Count == 0) return;
        var app = System.Windows.Application.Current;
        if (app == null) return;
        try
        {
            app.Dispatcher.Invoke(() =>
            {
                foreach (var w in toClose)
                {
                    try { w.Close(); } catch { }
                }
            });
        }
        catch { }
    }

    private (bool Ok, string Error) TryDisablePhysicalPathsExcept(string keepDeviceName)
    {
        lock (_lock)
        {
            try
            {
                int szRet = GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount);
                if (szRet != 0) return (false, $"GetDisplayConfigBufferSizes={szRet}");

                var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
                var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
                int qRet = QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
                if (qRet != 0) return (false, $"QueryDisplayConfig={qRet}");

                var keepIndices = new List<int>();
                var disableIndices = new List<int>();
                for (int i = 0; i < pathCount; i++)
                {
                    var srcName = GetSourceGdiDeviceName(paths[i].sourceInfo.adapterId, paths[i].sourceInfo.id);
                    if (string.Equals(srcName, keepDeviceName, StringComparison.OrdinalIgnoreCase))
                        keepIndices.Add(i);
                    else
                        disableIndices.Add(i);
                }

                if (keepIndices.Count == 0) return (false, $"未找到虚拟副屏路径({keepDeviceName})");
                if (disableIndices.Count == 0) return (false, "无可关闭的物理显示路径");

                // Save original topology before mutating!
                var savedPaths = paths.Take((int)pathCount).ToArray();
                var savedModes = modes.Take((int)modeCount).ToArray();

                var modifiedPaths = paths.Take((int)pathCount).ToArray();
                var modifiedModes = modes.Take((int)modeCount).ToArray();

                // Deactivate non-streamed physical paths and invalidate their mode indices
                foreach (int idx in disableIndices)
                {
                    modifiedPaths[idx].flags &= ~DISPLAYCONFIG_PATH_ACTIVE;
                    modifiedPaths[idx].sourceInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
                    modifiedPaths[idx].targetInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
                }

                // CRITICAL: Windows requires at least one active source mode at (0,0)!
                // Shift the kept virtual display's source mode to origin (0,0).
                foreach (int idx in keepIndices)
                {
                    uint smIdx = modifiedPaths[idx].sourceInfo.modeInfoIdx;
                    if (smIdx != DISPLAYCONFIG_PATH_MODE_IDX_INVALID && smIdx < modifiedModes.Length)
                    {
                        ShiftSourceModeToOrigin(ref modifiedModes[smIdx]);
                        break;
                    }
                }

                int r = SetDisplayConfig(
                    (uint)modifiedPaths.Length, modifiedPaths,
                    (uint)modifiedModes.Length, modifiedModes,
                    SDC_APPLY | SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_ALLOW_CHANGES);

                if (r == 0)
                {
                    _savedPaths = savedPaths;
                    _savedModes = savedModes;
                    _topologyModified = true;
                    return (true, "");
                }

                return (false, $"SetDisplayConfig={r}");
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }
    }

    private void RestoreTopologyLocked()
    {
        if (!_topologyModified) return;
        bool restored = false;
        try
        {
            if (_savedPaths != null && _savedModes != null)
            {
                int r = SetDisplayConfig(
                    (uint)_savedPaths.Length, _savedPaths,
                    (uint)_savedModes.Length, _savedModes,
                    SDC_APPLY | SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_ALLOW_CHANGES);
                restored = (r == 0);
            }
        }
        catch { }

        if (!restored)
        {
            // Safety fallback: force internal display back on so user is never stuck blind!
            try { SetDisplayConfig(0, null, 0, null, SDC_APPLY | SDC_TOPOLOGY_INTERNAL); } catch { }
        }

        _savedPaths = null;
        _savedModes = null;
        _topologyModified = false;
    }

    private static string GetSourceGdiDeviceName(LUID adapterId, uint sourceId)
    {
        var req = new DISPLAYCONFIG_SOURCE_DEVICE_NAME
        {
            header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
            {
                type = 1, // DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME
                size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                adapterId = adapterId,
                id = sourceId
            }
        };
        return DisplayConfigGetDeviceInfo(ref req) == 0 ? req.viewGdiDeviceName : "";
    }

    private void HoldSystemAwakeLocked()
    {
        if (_executionStateHeld) return;
        SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED);
        _executionStateHeld = true;
    }

    private void ReleaseSystemAwakeLocked()
    {
        if (!_executionStateHeld) return;
        SetThreadExecutionState(ES_CONTINUOUS);
        _executionStateHeld = false;
    }

    #region Native CCD & Power APIs (strictly blittable exact-size structs)
    private const uint QDC_ONLY_ACTIVE_PATHS = 0x00000002;
    private const uint DISPLAYCONFIG_PATH_ACTIVE = 0x00000001;
    private const uint DISPLAYCONFIG_PATH_MODE_IDX_INVALID = 0xFFFFFFFF;
    private const uint DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE = 1;
    private const uint SDC_APPLY = 0x00000080;
    private const uint SDC_ALLOW_CHANGES = 0x00000400;
    private const uint SDC_USE_SUPPLIED_DISPLAY_CONFIG = 0x00000020;
    private const uint SDC_TOPOLOGY_INTERNAL = 0x00000001;
    private const uint ES_CONTINUOUS = 0x80000000;
    private const uint ES_SYSTEM_REQUIRED = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    public struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    public struct DISPLAYCONFIG_RATIONAL { public uint Numerator; public uint Denominator; }

    [StructLayout(LayoutKind.Sequential)]
    public struct DISPLAYCONFIG_PATH_SOURCE_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DISPLAYCONFIG_PATH_TARGET_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint outputTechnology;
        public uint rotation;
        public uint scaling;
        public DISPLAYCONFIG_RATIONAL refreshRate;
        public uint scanLineOrdering;
        public int targetAvailable; // Win32 BOOL is 4 bytes
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DISPLAYCONFIG_PATH_INFO
    {
        public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo; // 20 bytes
        public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo; // 48 bytes
        public uint flags;                                // 4 bytes => total 72 bytes
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DISPLAYCONFIG_MODE_INFO
    {
        public uint infoType;  // 4 bytes
        public uint id;        // 4 bytes
        public LUID adapterId; // 8 bytes
        public ulong d0;       // 8 bytes (modeData[0..7])
        public ulong d1;       // 8 bytes (modeData[8..15])
        public ulong d2;       // 8 bytes (modeData[16..23])
        public ulong d3;       // 8 bytes (modeData[24..31])
        public ulong d4;       // 8 bytes (modeData[32..39])
        public ulong d5;       // 8 bytes (modeData[40..47]) => total 64 bytes, 100% blittable!
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_DEVICE_INFO_HEADER
    {
        public uint type;
        public uint size;
        public LUID adapterId;
        public uint id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAYCONFIG_SOURCE_DEVICE_NAME
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string viewGdiDeviceName;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);
    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] DISPLAYCONFIG_PATH_INFO[] pathArray, ref uint numModeInfoArrayElements, [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray, IntPtr currentTopologyId);
    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(uint numPathArrayElements, [In] DISPLAYCONFIG_PATH_INFO[]? pathArray, uint numModeInfoArrayElements, [In] DISPLAYCONFIG_MODE_INFO[]? modeInfoArray, uint flags);
    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DEVICE_NAME requestPacket);
    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);
    #endregion
}
