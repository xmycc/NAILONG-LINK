using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace NailongLink.Host.Views;

public enum HostOverlayMode
{
    Blackout,
    Screensaver
}

/// <summary>
/// Click-through, focus-safe, DXGI-capture-excluded (#000000) overlay used on host physical monitors
/// for screensaver mode and blackout fallback (when mirroring or SetDisplayConfig is unavailable).
/// </summary>
public partial class HostScreensaverWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint LWA_ALPHA = 0x00000002;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private readonly Rectangle _physicalBounds;
    private readonly HostOverlayMode _mode;
    private readonly DispatcherTimer? _timer;
    private double _driftX = 120;
    private double _driftY = 120;
    private double _velX = 0.9;
    private double _velY = 0.65;

    public HostScreensaverWindow(Rectangle physicalBounds, HostOverlayMode mode)
    {
        InitializeComponent();
        _physicalBounds = physicalBounds;
        _mode = mode;

        // Place initial logical position inside target monitor so WPF starts on the right DPI context
        Left = physicalBounds.Left;
        Top = physicalBounds.Top;
        Width = Math.Max(100, physicalBounds.Width);
        Height = Math.Max(100, physicalBounds.Height);

        SourceInitialized += (_, _) => ApplyWin32OverlayFlagsAndBounds();
        Loaded += (_, _) =>
        {
            // Re-apply after WPF finishes initial layout pass so exact physical bounds are guaranteed
            ApplyWin32OverlayFlagsAndBounds();
            if (_mode == HostOverlayMode.Screensaver)
            {
                CenterSaverInitial();
                _timer?.Start();
            }
        };

        if (_mode == HostOverlayMode.Blackout)
        {
            SaverCanvas.Visibility = Visibility.Collapsed;
            HintText.Visibility = Visibility.Collapsed;
        }
        else
        {
            UpdateClock();
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _timer.Tick += (_, _) => TickScreensaver();
            Closed += (_, _) => _timer.Stop();
        }
    }

    private void ApplyWin32OverlayFlagsAndBounds()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        // On Windows 11 DWM, WS_EX_LAYERED + LWA_ALPHA(255) is required for WS_EX_TRANSPARENT click-through!
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        SetLayeredWindowAttributes(hwnd, 0, 255, LWA_ALPHA);
        SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
        SetWindowPos(
            hwnd,
            new IntPtr(-1) /*HWND_TOPMOST*/,
            _physicalBounds.Left,
            _physicalBounds.Top,
            Math.Max(1, _physicalBounds.Width),
            Math.Max(1, _physicalBounds.Height),
            SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    private void CenterSaverInitial()
    {
        double w = ActualWidth > 0 ? ActualWidth : _physicalBounds.Width;
        double h = ActualHeight > 0 ? ActualHeight : _physicalBounds.Height;
        double pw = SaverPanel.ActualWidth > 0 ? SaverPanel.ActualWidth : 360;
        double ph = SaverPanel.ActualHeight > 0 ? SaverPanel.ActualHeight : 200;
        _driftX = Math.Max(20, (w - pw) / 2.0);
        _driftY = Math.Max(20, (h - ph) / 2.0);
        Canvas.SetLeft(SaverPanel, _driftX);
        Canvas.SetTop(SaverPanel, _driftY);
    }

    private void TickScreensaver()
    {
        UpdateClock();
        double maxW = Math.Max(40, ActualWidth - SaverPanel.ActualWidth - 20);
        double maxH = Math.Max(40, ActualHeight - SaverPanel.ActualHeight - 60);

        _driftX += _velX;
        _driftY += _velY;
        if (_driftX <= 20 || _driftX >= maxW) _velX = -_velX;
        if (_driftY <= 20 || _driftY >= maxH) _velY = -_velY;
        _driftX = Math.Clamp(_driftX, 20, maxW);
        _driftY = Math.Clamp(_driftY, 20, maxH);

        Canvas.SetLeft(SaverPanel, _driftX);
        Canvas.SetTop(SaverPanel, _driftY);
    }

    private void UpdateClock()
    {
        var now = DateTime.Now;
        ClockText.Text = now.ToString("HH:mm:ss");
        DateText.Text = now.ToString("yyyy-MM-dd dddd");
    }

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
}
