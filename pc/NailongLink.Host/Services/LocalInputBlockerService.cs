using System.Runtime.InteropServices;

namespace NailongLink.Host.Services;

/// <summary>
/// Blocks physical PC keyboard & mouse via low-level Win32 hooks (WH_KEYBOARD_LL / WH_MOUSE_LL)
/// while always allowing tablet-injected events tagged with InputInjector.TabletInputMagic.
/// Emergency unlock hotkey: Ctrl + Alt + Shift + U (immediately unlocks local input & notifies host).
/// </summary>
public sealed class LocalInputBlockerService : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const uint WM_QUIT = 0x0012;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYUP = 0x0105;

    private const uint VK_CONTROL = 0x11;
    private const uint VK_LCONTROL = 0xA2;
    private const uint VK_RCONTROL = 0xA3;
    private const uint VK_MENU = 0x12;
    private const uint VK_LMENU = 0xA4;
    private const uint VK_RMENU = 0xA5;
    private const uint VK_SHIFT = 0x10;
    private const uint VK_LSHIFT = 0xA0;
    private const uint VK_RSHIFT = 0xA1;
    public const uint EmergencyUnlockVk = 0x55; // 'U'

    private readonly object _lock = new();
    private Thread? _hookThread;
    private uint _hookThreadId;
    private IntPtr _kbHook = IntPtr.Zero;
    private IntPtr _mouseHook = IntPtr.Zero;
    private HookProc? _kbProc;
    private HookProc? _mouseProc;
    private ManualResetEventSlim? _readyEvent;

    private volatile bool _isLocked;
    private int _kbError;
    private int _mouseError;
    private bool _ctrlDown;
    private bool _altDown;
    private bool _shiftDown;

    public bool IsLocked => _isLocked;
    public event Action? EmergencyUnlockTriggered;

    /// <summary>Pure testable decision rule for mouse events.</summary>
    public static bool ShouldBlockMouse(bool isLocked, nint extraInfo) =>
        isLocked && extraInfo != InputInjector.TabletInputMagic;

    /// <summary>Pure testable decision rule for keyboard events.</summary>
    public static (bool Block, bool EmergencyUnlock) EvaluateKey(
        bool isLocked,
        nint extraInfo,
        uint vkCode,
        bool isKeyDown,
        bool ctrlDown,
        bool altDown,
        bool shiftDown)
    {
        if (!isLocked || extraInfo == InputInjector.TabletInputMagic)
            return (false, false);

        if (isKeyDown && vkCode == EmergencyUnlockVk && ctrlDown && altDown && shiftDown)
            return (true, true);

        return (true, false);
    }

    public (bool Ok, string Message) EnableLock()
    {
        lock (_lock)
        {
            if (_isLocked) return (true, "本机物理键鼠已处于锁定状态");
            _ctrlDown = false;
            _altDown = false;
            _shiftDown = false;
            _kbError = 0;
            _mouseError = 0;
            _isLocked = true;

            _readyEvent = new ManualResetEventSlim(false);
            _hookThread = new Thread(HookThreadMain)
            {
                IsBackground = true,
                Name = "NailongInputBlocker"
            };
            _hookThread.Start();
            bool signaled = _readyEvent.Wait(2000);

            if (!signaled || _kbHook == IntPtr.Zero || _mouseHook == IntPtr.Zero)
            {
                int kbErr = _kbError;
                int mErr = _mouseError;
                _isLocked = false;
                uint tid = _hookThreadId;
                var t = _hookThread;
                _hookThread = null;
                _hookThreadId = 0;
                if (tid != 0) PostThreadMessage(tid, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
                try { t?.Join(500); } catch { }
                _readyEvent?.Dispose();
                _readyEvent = null;
                return (false, $"安装低级键鼠钩子失败 (KB={kbErr}, Mouse={mErr}, Signaled={signaled})");
            }

            return (true, "已锁定本机物理键鼠（仅允许平板控制，紧急解锁：Ctrl+Alt+Shift+U）");
        }
    }

    public void DisableLock()
    {
        Thread? threadToJoin = null;
        uint tid = 0;
        lock (_lock)
        {
            _isLocked = false;
            _ctrlDown = false;
            _altDown = false;
            _shiftDown = false;
            tid = _hookThreadId;
            threadToJoin = _hookThread;
            _hookThread = null;
            _hookThreadId = 0;
        }

        if (tid != 0)
        {
            PostThreadMessage(tid, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }
        try { threadToJoin?.Join(1000); } catch { }
        _readyEvent?.Dispose();
        _readyEvent = null;
    }

    public void Dispose() => DisableLock();

    private void HookThreadMain()
    {
        _hookThreadId = GetCurrentThreadId();
        // Force creation of this thread's message queue BEFORE signaling _readyEvent so PostThreadMessage(WM_QUIT) never races!
        PeekMessage(out _, IntPtr.Zero, 0, 0, 0);

        _kbProc = KeyboardHookCallback;
        _mouseProc = MouseHookCallback;

        // Global WH_KEYBOARD_LL / WH_MOUSE_LL hooks work best with hMod = IntPtr.Zero; fallback to GetModuleHandle(null)
        _kbHook = SetWindowsHookEx(WH_KEYBOARD_LL, _kbProc, IntPtr.Zero, 0);
        if (_kbHook == IntPtr.Zero)
        {
            _kbHook = SetWindowsHookEx(WH_KEYBOARD_LL, _kbProc, GetModuleHandle(null), 0);
            if (_kbHook == IntPtr.Zero) _kbError = Marshal.GetLastWin32Error();
        }

        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, IntPtr.Zero, 0);
        if (_mouseHook == IntPtr.Zero)
        {
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, GetModuleHandle(null), 0);
            if (_mouseHook == IntPtr.Zero) _mouseError = Marshal.GetLastWin32Error();
        }

        _readyEvent?.Set();

        if (_kbHook != IntPtr.Zero && _mouseHook != IntPtr.Zero)
        {
            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }

        if (_kbHook != IntPtr.Zero) { UnhookWindowsHookEx(_kbHook); _kbHook = IntPtr.Zero; }
        if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            int msg = wParam.ToInt32();
            bool isDown = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;
            bool isUp = msg == WM_KEYUP || msg == WM_SYSKEYUP;

            // Only track physical modifier states (ignore tablet-injected events)
            if (data.dwExtraInfo != InputInjector.TabletInputMagic)
            {
                if (data.vkCode is VK_CONTROL or VK_LCONTROL or VK_RCONTROL)
                {
                    if (isDown) _ctrlDown = true;
                    else if (isUp) _ctrlDown = false;
                }
                else if (data.vkCode is VK_MENU or VK_LMENU or VK_RMENU)
                {
                    if (isDown) _altDown = true;
                    else if (isUp) _altDown = false;
                }
                else if (data.vkCode is VK_SHIFT or VK_LSHIFT or VK_RSHIFT)
                {
                    if (isDown) _shiftDown = true;
                    else if (isUp) _shiftDown = false;
                }
            }

            var (block, emergency) = EvaluateKey(_isLocked, data.dwExtraInfo, data.vkCode, isDown, _ctrlDown, _altDown, _shiftDown);
            if (emergency)
            {
                _isLocked = false;
                // Trigger unlock asynchronously so we never block inside the low-level hook!
                Task.Run(() =>
                {
                    DisableLock();
                    EmergencyUnlockTriggered?.Invoke();
                });
                return new IntPtr(1);
            }
            if (block) return new IntPtr(1);
        }
        return CallNextHookEx(_kbHook, nCode, wParam, lParam);
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            if (ShouldBlockMouse(_isLocked, data.dwExtraInfo))
                return new IntPtr(1);
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    #region Native Hook Imports
    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x, y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? lpModuleName);
    #endregion
}
