using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace NailongLink.Host.Services;

/// <summary>
/// Manages Parsec Virtual Display Adapter (ParsecVDA) via exact IOCTLs verified from parsec-vdd.h.
/// Automatically keeps virtual display alive with a 100ms heartbeat and tears it down on disconnect or crash.
/// </summary>
public sealed class ParsecVddManager : IDisposable
{
    private static readonly Guid VddAdapterGuid = new("00b41627-04c4-429e-a26e-0265cf50c8fa");

    private const uint VDD_IOCTL_ADD = 0x0022e004;
    private const uint VDD_IOCTL_REMOVE = 0x0022a008;
    private const uint VDD_IOCTL_UPDATE = 0x0022a00c;
    private const uint VDD_IOCTL_VERSION = 0x0022e010;
    private const uint VDD_IOCTL_SET_RENDER_ADAPTER = 0x0022a014;

    private const uint DIGCF_PRESENT = 0x02;
    private const uint DIGCF_DEVICEINTERFACE = 0x10;
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 1;
    private const uint FILE_SHARE_WRITE = 2;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
    private const uint FILE_FLAG_NO_BUFFERING = 0x20000000;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    private const uint FILE_FLAG_WRITE_THROUGH = 0x80000000;

    private IntPtr _handle = IntPtr.Zero;
    private int _activeDisplayIndex = -1;
    private System.Threading.Timer? _heartbeatTimer;
    private readonly object _lock = new();

    public bool IsDriverInstalled => CheckDriverInstalled();
    public int DriverMinorVersion { get; private set; } = -1;
    public int ActiveDisplayIndex => _activeDisplayIndex;
    public string ActiveDisplayDeviceName { get; private set; } = "";

    public static bool CheckDriverInstalled()
    {
        try
        {
            var h = OpenDeviceHandle();
            if (h != IntPtr.Zero && h != new IntPtr(-1))
            {
                CloseHandle(h);
                return true;
            }
        }
        catch { }
        return false;
    }

    public static bool RegisterCustomResolutions()
    {
        try
        {
            using var baseKey = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Parsec\vdd", true);
            if (baseKey == null) return false;
            (int w, int h, int hz)[] modes =
            [
                (2560, 1600, 60),
                (1920, 1200, 60),
                (1600, 1000, 60),
                (1280, 800, 60)
            ];
            for (int i = 0; i < modes.Length; i++)
            {
                using var slot = baseKey.CreateSubKey(i.ToString(), true);
                slot?.SetValue("width", modes[i].w, RegistryValueKind.DWord);
                slot?.SetValue("height", modes[i].h, RegistryValueKind.DWord);
                slot?.SetValue("hz", modes[i].hz, RegistryValueKind.DWord);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public (bool Ok, string DeviceName, string Message) AddDisplay(int width, int height, int hz)
    {
        lock (_lock)
        {
            if (_activeDisplayIndex >= 0 && !string.IsNullOrEmpty(ActiveDisplayDeviceName))
            {
                ApplyDisplayMode(ActiveDisplayDeviceName, width, height, hz, true);
                return (true, ActiveDisplayDeviceName, "已复用并调整现有虚拟副屏。");
            }

            _handle = OpenDeviceHandle();
            if (_handle == IntPtr.Zero || _handle == new IntPtr(-1))
            {
                _handle = IntPtr.Zero;
                return (false, "", "未检测到 Parsec VDD 驱动，请先在“虚拟显示器”页点击一键安装。");
            }

            DriverMinorVersion = IoControl(_handle, VDD_IOCTL_VERSION, null);

            // Try binding Parsec VDD v0.45+ directly to NVIDIA GPU LUID for zero-copy capture!
            if (DriverMinorVersion >= 45)
            {
                TryBindToNvidiaAdapter(_handle);
            }

            var beforeDevices = GetActiveDisplayNames();
            int idx = IoControl(_handle, VDD_IOCTL_ADD, null);
            IoControl(_handle, VDD_IOCTL_UPDATE, null);
            if (idx < 0)
            {
                CloseHandle(_handle);
                _handle = IntPtr.Zero;
                return (false, "", "VDD_IOCTL_ADD 返回失败。");
            }

            _activeDisplayIndex = idx;
            _heartbeatTimer = new System.Threading.Timer(_ =>
            {
                lock (_lock)
                {
                    if (_handle != IntPtr.Zero && _activeDisplayIndex >= 0)
                    {
                        IoControl(_handle, VDD_IOCTL_UPDATE, null);
                    }
                }
            }, null, 50, 75); // <100ms per parsec-vdd.h spec

            // Wait up to 4 seconds for Windows PnP to expose the new \\.\DISPLAYx
            string? newName = null;
            for (int attempt = 0; attempt < 40; attempt++)
            {
                Thread.Sleep(100);
                var after = GetActiveDisplayNames();
                newName = after.Except(beforeDevices, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                if (!string.IsNullOrEmpty(newName)) break;
            }

            if (string.IsNullOrEmpty(newName))
            {
                newName = FindParsecDisplayName() ?? "";
            }

            ActiveDisplayDeviceName = newName;
            if (!string.IsNullOrEmpty(newName))
            {
                ApplyDisplayMode(newName, width, height, hz, true);
                return (true, newName, $"已动态创建虚拟副屏 {newName} ({width}×{height}@{hz}Hz)");
            }

            return (true, "", $"已触发添加虚拟副屏 (idx={idx})，正在等待 Windows 识别。");
        }
    }

    public bool ChangeResolution(int width, int height, int hz)
    {
        lock (_lock)
        {
            if (string.IsNullOrEmpty(ActiveDisplayDeviceName)) return false;
            return ApplyDisplayMode(ActiveDisplayDeviceName, width, height, hz, false);
        }
    }

    public void RemoveDisplay()
    {
        lock (_lock)
        {
            _heartbeatTimer?.Dispose();
            _heartbeatTimer = null;

            if (_handle != IntPtr.Zero && _activeDisplayIndex >= 0)
            {
                // 16-bit big-endian index per parsec-vdd.h line 349
                ushort idxBe = (ushort)(((_activeDisplayIndex & 0xFF) << 8) | ((_activeDisplayIndex >> 8) & 0xFF));
                IoControl(_handle, VDD_IOCTL_REMOVE, BitConverter.GetBytes(idxBe));
                IoControl(_handle, VDD_IOCTL_UPDATE, null);
            }

            _activeDisplayIndex = -1;
            ActiveDisplayDeviceName = "";

            if (_handle != IntPtr.Zero)
            {
                CloseHandle(_handle);
                _handle = IntPtr.Zero;
            }
        }
    }

    public void Dispose() => RemoveDisplay();

    private static void TryBindToNvidiaAdapter(IntPtr handle)
    {
        try
        {
            if (CreateDXGIFactory1(typeof(IDXGIFactory1).GUID, out var factory) == 0 && factory != null)
            {
                for (uint i = 0; factory.EnumAdapters1(i, out var adapter) == 0 && adapter != null; i++)
                {
                    adapter.GetDesc1(out var desc);
                    if (desc.VendorId == 0x10DE && (desc.Flags & 2) == 0)
                    {
                        var payload = new byte[9]; // byte 0 = 0, bytes 1..8 = LUID
                        BitConverter.GetBytes(desc.AdapterLuidLow).CopyTo(payload, 1);
                        BitConverter.GetBytes(desc.AdapterLuidHigh).CopyTo(payload, 5);
                        IoControl(handle, VDD_IOCTL_SET_RENDER_ADAPTER, payload);
                        break;
                    }
                }
            }
        }
        catch { }
    }

    private static List<string> GetActiveDisplayNames()
    {
        var list = new List<string>();
        var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
        for (uint i = 0; EnumDisplayDevices(null, i, ref dd, 0); i++)
        {
            if ((dd.StateFlags & 0x1) != 0) // DISPLAY_DEVICE_ATTACHED_TO_DESKTOP
            {
                list.Add(dd.DeviceName);
            }
            dd.cb = Marshal.SizeOf<DISPLAY_DEVICE>();
        }
        return list;
    }

    private static string? FindParsecDisplayName()
    {
        var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
        for (uint i = 0; EnumDisplayDevices(null, i, ref dd, 0); i++)
        {
            if ((dd.DeviceString?.Contains("Parsec", StringComparison.OrdinalIgnoreCase) ?? false) &&
                (dd.StateFlags & 0x1) != 0)
            {
                return dd.DeviceName;
            }
            dd.cb = Marshal.SizeOf<DISPLAY_DEVICE>();
        }
        return null;
    }

    private static bool ApplyDisplayMode(string deviceName, int width, int height, int hz, bool positionRightOfPrimary)
    {
        var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
        if (!EnumDisplaySettings(deviceName, -1 /*ENUM_CURRENT_SETTINGS*/, ref dm))
            return false;

        dm.dmPelsWidth = (uint)width;
        dm.dmPelsHeight = (uint)height;
        dm.dmDisplayFrequency = (uint)hz;
        dm.dmFields = 0x00080000 /*DM_PELSWIDTH*/ | 0x00100000 /*DM_PELSHEIGHT*/ | 0x00400000 /*DM_DISPLAYFREQUENCY*/;

        if (positionRightOfPrimary)
        {
            var prim = Screen.PrimaryScreen?.Bounds ?? new System.Drawing.Rectangle(0, 0, 1920, 1080);
            dm.dmPositionX = prim.Right;
            dm.dmPositionY = prim.Top;
            dm.dmFields |= 0x00000020 /*DM_POSITION*/;
        }

        int r = ChangeDisplaySettingsEx(deviceName, ref dm, IntPtr.Zero, 0x01 /*CDS_UPDATEREGISTRY*/, IntPtr.Zero);
        if (r == 0) return true;
        // Retry without forcing Hz if exact mode mismatch
        dm.dmFields &= ~0x00400000u;
        return ChangeDisplaySettingsEx(deviceName, ref dm, IntPtr.Zero, 0x01, IntPtr.Zero) == 0;
    }

    private static IntPtr OpenDeviceHandle()
    {
        var guid = VddAdapterGuid;
        IntPtr devInfo = SetupDiGetClassDevs(ref guid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1))
            return IntPtr.Zero;

        try
        {
            var ifData = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            for (uint i = 0; SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref guid, i, ref ifData); i++)
            {
                SetupDiGetDeviceInterfaceDetail(devInfo, ref ifData, IntPtr.Zero, 0, out int reqSize, IntPtr.Zero);
                if (reqSize <= 0) continue;
                IntPtr detailPtr = Marshal.AllocHGlobal(reqSize);
                try
                {
                    Marshal.WriteInt32(detailPtr, IntPtr.Size == 8 ? 8 : 6);
                    if (SetupDiGetDeviceInterfaceDetail(devInfo, ref ifData, detailPtr, reqSize, out _, IntPtr.Zero))
                    {
                        string path = Marshal.PtrToStringUni(detailPtr + 4) ?? "";
                        if (!string.IsNullOrEmpty(path))
                        {
                            var h = CreateFile(path, GENERIC_READ | GENERIC_WRITE,
                                FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING,
                                FILE_ATTRIBUTE_NORMAL | FILE_FLAG_NO_BUFFERING | FILE_FLAG_OVERLAPPED | FILE_FLAG_WRITE_THROUGH,
                                IntPtr.Zero);
                            if (h != IntPtr.Zero && h != new IntPtr(-1)) return h;
                        }
                    }
                }
                finally { Marshal.FreeHGlobal(detailPtr); }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfo);
        }
        return IntPtr.Zero;
    }

    private static int IoControl(IntPtr handle, uint code, byte[]? data)
    {
        var inBuf = new byte[32];
        if (data != null) Array.Copy(data, inBuf, Math.Min(data.Length, inBuf.Length));
        var outBuf = new byte[4];
        var evt = CreateEvent(IntPtr.Zero, true, false, null);
        if (evt == IntPtr.Zero) return -1;
        try
        {
            var ov = new OVERLAPPED { hEvent = evt };
            DeviceIoControl(handle, code, inBuf, (uint)inBuf.Length, outBuf, (uint)outBuf.Length, out _, ref ov);
            if (!GetOverlappedResultEx(handle, ref ov, out _, 5000, false))
                return -1;
            return BitConverter.ToInt32(outBuf, 0);
        }
        finally
        {
            CloseHandle(evt);
        }
    }

    #region Native Imports
    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OVERLAPPED
    {
        public IntPtr Internal;
        public IntPtr InternalHigh;
        public uint Offset;
        public uint OffsetHigh;
        public IntPtr hEvent;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public uint dmFields;
        public int dmPositionX, dmPositionY;
        public uint dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr devInfo, IntPtr devInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA data);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr devInfo, ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, int detailSize, out int requiredSize, IntPtr devInfoData);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr devInfo);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateEvent(IntPtr sec, bool manualReset, bool initialState, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr device, uint code, byte[] inBuf, uint inSize, byte[] outBuf, uint outSize, out uint bytesReturned, ref OVERLAPPED overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResultEx(IntPtr file, ref OVERLAPPED ov, out uint transferred, uint timeoutMs, bool alertable);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string lpszDeviceName, ref DEVMODE lpDevMode, IntPtr hwnd, uint dwFlags, IntPtr lParam);

    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
        void EnumAdapters(); void MakeWindowAssociation(); void GetWindowAssociation(); void CreateSwapChain(); void CreateSoftwareAdapter();
        [PreserveSig] int EnumAdapters1(uint adapter, out IDXGIAdapter1? ppAdapter);
        [PreserveSig] bool IsCurrent();
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
        void EnumOutputs(); void GetDesc(); void CheckInterfaceSupport();
        [PreserveSig] int GetDesc1(out DXGI_ADAPTER_DESC1 pDesc);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint AdapterLuidLow;
        public int AdapterLuidHigh;
        public uint Flags;
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(in Guid riid, out IDXGIFactory1? factory);
    #endregion
}
