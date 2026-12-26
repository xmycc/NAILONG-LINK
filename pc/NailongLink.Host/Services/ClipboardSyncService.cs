using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Interop;

namespace NailongLink.Host.Services;

/// <summary>
/// Watches Windows clipboard via AddClipboardFormatListener with SHA-256 echo suppression.
/// </summary>
public sealed class ClipboardSyncService : IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;
    private HwndSource? _hwndSource;
    private string _lastHash = "";
    private bool _enabled = true;

    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public event Action<string>? LocalClipboardChanged;

    public void AttachToWindow(Window window)
    {
        Detach();
        var helper = new WindowInteropHelper(window);
        var hwnd = helper.EnsureHandle();
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);
        AddClipboardFormatListener(hwnd);
    }

    public void ApplyRemoteText(string text)
    {
        if (!_enabled || string.IsNullOrEmpty(text)) return;
        _lastHash = ComputeHash(text);
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            try { System.Windows.Clipboard.SetText(text); } catch { }
        });
    }

    public void Detach()
    {
        if (_hwndSource != null)
        {
            try { RemoveClipboardFormatListener(_hwndSource.Handle); } catch { }
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE && _enabled)
        {
            try
            {
                if (System.Windows.Clipboard.ContainsText())
                {
                    var text = System.Windows.Clipboard.GetText();
                    if (!string.IsNullOrEmpty(text) && text.Length <= 65536)
                    {
                        var h = ComputeHash(text);
                        if (h != _lastHash)
                        {
                            _lastHash = h;
                            LocalClipboardChanged?.Invoke(text);
                        }
                    }
                }
            }
            catch { }
        }
        return IntPtr.Zero;
    }

    private static string ComputeHash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));

    public void Dispose() => Detach();

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}
