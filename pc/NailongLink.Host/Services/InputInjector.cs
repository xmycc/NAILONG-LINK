using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace NailongLink.Host.Services;

/// <summary>
/// Maps normalized tablet coordinates [0..65535] into the exact target monitor rectangle
/// within Windows Virtual Desktop coordinates and injects mouse/keyboard events via SendInput.
/// </summary>
public sealed class InputInjector
{
    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x1000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    /// <summary>
    /// Magic dwExtraInfo tag ("NLINK_IN") stamped on every injected tablet mouse/key event
    /// so LocalInputBlockerService allows tablet input through while blocking physical PC input.
    /// </summary>
    public static readonly nint TabletInputMagic = unchecked((nint)0x4E4C494E4B5F494EL);

    public bool AllowKeyboardInput { get; set; } = true;

    public int TargetLeft { get; set; }
    public int TargetTop { get; set; }
    public int TargetWidth { get; set; } = 2560;
    public int TargetHeight { get; set; } = 1600;

    public static (int AbsX, int AbsY) MapToVirtualDesktop(
        ushort xNorm, ushort yNorm,
        int monLeft, int monTop, int monWidth, int monHeight,
        int vDeskLeft, int vDeskTop, int vDeskWidth, int vDeskHeight)
    {
        double px = monLeft + (xNorm / 65535.0) * Math.Max(1, monWidth - 1);
        double py = monTop + (yNorm / 65535.0) * Math.Max(1, monHeight - 1);
        int absX = (int)Math.Round(((px - vDeskLeft) * 65535.0) / Math.Max(1, vDeskWidth - 1));
        int absY = (int)Math.Round(((py - vDeskTop) * 65535.0) / Math.Max(1, vDeskHeight - 1));
        return (Math.Clamp(absX, 0, 65535), Math.Clamp(absY, 0, 65535));
    }

    public void UpdateTargetMonitor(int left, int top, int width, int height)
    {
        TargetLeft = left;
        TargetTop = top;
        TargetWidth = Math.Max(1, width);
        TargetHeight = Math.Max(1, height);
    }

    public void HandleBinaryEvent(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty) return;
        byte kind = payload[0];
        switch (kind)
        {
            case 1 when payload.Length >= 5: // MOUSE_MOVE
            {
                ushort xn = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(1, 2));
                ushort yn = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(3, 2));
                SendMouseMove(xn, yn);
                break;
            }
            case 2 when payload.Length >= 7: // MOUSE_BUTTON
            {
                byte btn = payload[1];
                bool down = payload[2] != 0;
                ushort xn = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(3, 2));
                ushort yn = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(5, 2));
                SendMouseButton(btn, down, xn, yn);
                break;
            }
            case 3 when payload.Length >= 9: // MOUSE_WHEEL
            {
                short dx = BinaryPrimitives.ReadInt16BigEndian(payload.Slice(1, 2));
                short dy = BinaryPrimitives.ReadInt16BigEndian(payload.Slice(3, 2));
                ushort xn = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(5, 2));
                ushort yn = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(7, 2));
                SendMouseMove(xn, yn);
                if (dy != 0) SendWheel(dy, false);
                if (dx != 0) SendWheel(dx, true);
                break;
            }
            case 4 when payload.Length >= 5: // KEY_COMBO
            {
                if (!AllowKeyboardInput) break;
                byte mods = payload[1];
                ushort vk = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(2, 2));
                byte action = payload[4]; // 0=up, 1=down, 2=tap
                SendKeyCombo(mods, vk, action);
                break;
            }
            case 5 when payload.Length >= 3: // TEXT_UNICODE
            {
                if (!AllowKeyboardInput) break;
                ushort len = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(1, 2));
                if (payload.Length >= 3 + len)
                {
                    string text = Encoding.UTF8.GetString(payload.Slice(3, len));
                    SendUnicodeText(text);
                }
                break;
            }
        }
    }

    private (int AbsX, int AbsY) GetAbs(ushort xNorm, ushort yNorm)
    {
        return MapToVirtualDesktop(
            xNorm, yNorm,
            TargetLeft, TargetTop, TargetWidth, TargetHeight,
            GetSystemMetrics(SM_XVIRTUALSCREEN),
            GetSystemMetrics(SM_YVIRTUALSCREEN),
            GetSystemMetrics(SM_CXVIRTUALSCREEN),
            GetSystemMetrics(SM_CYVIRTUALSCREEN));
    }

    private void SendMouseMove(ushort xn, ushort yn)
    {
        var (ax, ay) = GetAbs(xn, yn);
        var inp = new INPUT
        {
            type = INPUT_MOUSE,
            u = new InputUnion { mi = new MOUSEINPUT { dx = ax, dy = ay, dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, dwExtraInfo = TabletInputMagic } }
        };
        SendInput(1, [inp], Marshal.SizeOf<INPUT>());
    }

    private void SendMouseButton(byte btn, bool down, ushort xn, ushort yn)
    {
        var (ax, ay) = GetAbs(xn, yn);
        uint flag = (btn, down) switch
        {
            (1, true) => MOUSEEVENTF_LEFTDOWN,
            (1, false) => MOUSEEVENTF_LEFTUP,
            (2, true) => MOUSEEVENTF_RIGHTDOWN,
            (2, false) => MOUSEEVENTF_RIGHTUP,
            (3, true) => MOUSEEVENTF_MIDDLEDOWN,
            (3, false) => MOUSEEVENTF_MIDDLEUP,
            _ => 0
        };
        if (flag == 0) return;
        var inp = new INPUT
        {
            type = INPUT_MOUSE,
            u = new InputUnion { mi = new MOUSEINPUT { dx = ax, dy = ay, dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK | flag, dwExtraInfo = TabletInputMagic } }
        };
        SendInput(1, [inp], Marshal.SizeOf<INPUT>());
    }

    private static void SendWheel(short delta, bool horizontal)
    {
        var inp = new INPUT
        {
            type = INPUT_MOUSE,
            u = new InputUnion { mi = new MOUSEINPUT { mouseData = unchecked((uint)delta), dwFlags = horizontal ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL, dwExtraInfo = TabletInputMagic } }
        };
        SendInput(1, [inp], Marshal.SizeOf<INPUT>());
    }

    private static void SendKeyCombo(byte mods, ushort vk, byte action)
    {
        var list = new List<INPUT>(10);
        if (action is 1 or 2)
        {
            if ((mods & 1) != 0) list.Add(MakeKey(0x11 /*VK_CONTROL*/, false));
            if ((mods & 2) != 0) list.Add(MakeKey(0x10 /*VK_SHIFT*/, false));
            if ((mods & 4) != 0) list.Add(MakeKey(0x12 /*VK_MENU*/, false));
            if ((mods & 8) != 0) list.Add(MakeKey(0x5B /*VK_LWIN*/, false));
            if (vk != 0) list.Add(MakeKey(vk, false));
        }
        if (action is 0 or 2)
        {
            if (vk != 0) list.Add(MakeKey(vk, true));
            if ((mods & 8) != 0) list.Add(MakeKey(0x5B, true));
            if ((mods & 4) != 0) list.Add(MakeKey(0x12, true));
            if ((mods & 2) != 0) list.Add(MakeKey(0x10, true));
            if ((mods & 1) != 0) list.Add(MakeKey(0x11, true));
        }
        if (list.Count > 0)
            SendInput((uint)list.Count, [.. list], Marshal.SizeOf<INPUT>());
    }

    private static void SendUnicodeText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var list = new List<INPUT>(text.Length * 2);
        foreach (char ch in text)
        {
            list.Add(new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE, dwExtraInfo = TabletInputMagic } } });
            list.Add(new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP, dwExtraInfo = TabletInputMagic } } });
        }
        SendInput((uint)list.Count, [.. list], Marshal.SizeOf<INPUT>());
    }

    private static INPUT MakeKey(ushort vk, bool up) => new()
    {
        type = INPUT_KEYBOARD,
        u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = up ? KEYEVENTF_KEYUP : 0, dwExtraInfo = TabletInputMagic } }
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint type; public InputUnion u; }
    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public nint dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public nint dwExtraInfo; }

    [DllImport("user32.dll")] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
}
