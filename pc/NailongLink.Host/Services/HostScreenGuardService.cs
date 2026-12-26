using System.Runtime.InteropServices;
using System.Windows.Forms;
using NailongLink.Host.Views;

namespace NailongLink.Host.Services;

/// <summary>
/// Controls host physical screen state while a tablet is connected:
/// - "none": normal
/// - "turn_off": prefers Windows CCD SetDisplayConfig to genuinely disable physical monitor paths
///   while keeping the Parsec virtual display active (never wakes on tablet SendInput!); falls back
///   to WDA_EXCLUDEFROMCAPTURE pure-black overlay + SC_MONITORPOWER when mirroring.
/// - "screensaver": OLED-safe drifting NAILONG LINK clock overlay excluded from DXGI capture.
/// </summary>
public sealed class HostScreenGuardService : IDisposable
{
    private readonly object _lock = new();
    private readonly List<HostScreensaverWindow> _overlays = [];
    private DISPLAYCONFIG_PATH_INFO[]? _savedPaths;
    private DISPLAYCONFIG_MODE_INFO[]? _savedModes;
    private bool _topologyModified;
    private bool _monitorPowerOffSent;
    private bool _executionStateHeld;

    public string CurrentMode { get; private set; } = "none";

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

    public (bool Ok, string Message) ApplyMode(string mode, string activeStreamDeviceName, bool isVirtualDisplay)
    {
        mode = NormalizeMode(mode);
        if (mode == "none")
        {
            Restore();
            return (true, "已恢复本机屏幕正常显示");
        }

        lock (_lock)
        {
            // Clear previous overlays cleanly before switching mode
            CloseOverlaysLocked();
            if (mode == "screensaver" && _topologyModified)
            {
                RestoreTopologyLocked();
            }

            HoldSystemAwakeLocked();
            CurrentMode = mode;

            if (mode == "turn_off")
            {
                if (isVirtualDisplay && !string.IsNullOrEmpty(activeStreamDeviceName) && Screen.AllScreens.Length > 1)
                {
                    if (TryDisablePhysicalPathsExcept(activeStreamDeviceName))
                    {
                        return (true, "已熄灭本机物理屏幕（仅保留虚拟副屏输出）");
                    }
                }

                // Fallback: WDA_EXCLUDEFROMCAPTURE blackout overlay + SC_MONITORPOWER off hint
                ShowOverlaysLocked(HostOverlayMode.Blackout, activeStreamDeviceName, isVirtualDisplay);
                PostMessage(new IntPtr(0xFFFF) /*HWND_BROADCAST*/, 0x0112 /*WM_SYSCOMMAND*/, new IntPtr(0xF170 /*SC_MONITORPOWER*/), new IntPtr(2));
                _monitorPowerOffSent = true;
                return (true, "已切换本机纯黑熄屏保护（镜像/硬件限制自动兜底）");
            }

            // Screensaver mode
            ShowOverlaysLocked(HostOverlayMode.Screensaver, activeStreamDeviceName, isVirtualDisplay);
            return (true, "已进入 NAILONG LINK 本机屏保");
        }
    }

    public void Restore()
    {
        lock (_lock)
        {
            CloseOverlaysLocked();
            if (_topologyModified)
            {
                RestoreTopologyLocked();
            }
            if (_monitorPowerOffSent)
            {
                PostMessage(new IntPtr(0xFFFF), 0x0112, new IntPtr(0xF170), new IntPtr(-1));
                _monitorPowerOffSent = false;
            }
            ReleaseSystemAwakeLocked();
            CurrentMode = "none";
        }
    }

    public void Dispose() => Restore();

    private void ShowOverlaysLocked(HostOverlayMode overlayMode, string activeStreamDeviceName, bool isVirtualDisplay)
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

        app.Dispatcher.Invoke(() =>
        {
            foreach (var rect in boundsList)
            {
                var win = new HostScreensaverWindow(rect, overlayMode);
                _overlays.Add(win);
                win.Show();
            }
        });
    }

    private void CloseOverlaysLocked()
    {
        if (_overlays.Count == 0) return;
        var toClose = _overlays.ToList();
        _overlays.Clear();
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

    private bool TryDisablePhysicalPathsExcept(string keepDeviceName)
    {
        try
        {
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount) != 0)
                return false;
            var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
            if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
                return false;

            // Find source device name (e.g. \\.\DISPLAY1) for each active path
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

            if (keepIndices.Count == 0 || disableIndices.Count == 0)
                return false;

            // Save original topology before mutating!
            _savedPaths = paths.Take((int)pathCount).ToArray();
            _savedModes = modes.Take((int)modeCount).ToArray();

            var modifiedPaths = paths.Take((int)pathCount).ToArray();
            foreach (int idx in disableIndices)
            {
                modifiedPaths[idx].flags &= ~DISPLAYCONFIG_PATH_ACTIVE;
            }

            int r = SetDisplayConfig(
                (uint)modifiedPaths.Length, modifiedPaths,
                (uint)_savedModes.Length, _savedModes,
                SDC_APPLY | SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_ALLOW_CHANGES);

            if (r == 0)
            {
                _topologyModified = true;
                return true;
            }

            _savedPaths = null;
            _savedModes = null;
            return false;
        }
        catch
        {
            _savedPaths = null;
            _savedModes = null;
            return false;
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

    #region Native CCD & Power APIs
    private const uint QDC_ONLY_ACTIVE_PATHS = 0x00000002;
    private const uint DISPLAYCONFIG_PATH_ACTIVE = 0x00000001;
    private const uint SDC_APPLY = 0x00000080;
    private const uint SDC_ALLOW_CHANGES = 0x00000400;
    private const uint SDC_USE_SUPPLIED_DISPLAY_CONFIG = 0x00000020;
    private const uint SDC_TOPOLOGY_INTERNAL = 0x00000001;
    private const uint ES_CONTINUOUS = 0x80000000;
    private const uint ES_SYSTEM_REQUIRED = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_RATIONAL { public uint Numerator; public uint Denominator; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_SOURCE_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_TARGET_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint outputTechnology;
        public uint rotation;
        public uint scaling;
        public DISPLAYCONFIG_RATIONAL refreshRate;
        public uint scanLineOrdering;
        public bool targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_INFO
    {
        public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
        public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_MODE_INFO
    {
        public uint infoType;
        public uint id;
        public LUID adapterId;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 48)]
        public byte[] modeData;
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
    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);
    #endregion
}
