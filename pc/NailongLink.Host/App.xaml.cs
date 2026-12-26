using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows;
using NailongLink.Host.Services;
using Forms = System.Windows.Forms;

namespace NailongLink.Host;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private HostController? _controller;
    private MainWindow? _mainWindow;
    private Forms.NotifyIcon? _trayIcon;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, "NailongLink.Host.SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show("NAILONG LINK 已在后台运行，请在系统托盘中打开。", "NAILONG LINK", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        _controller = new HostController();
        _mainWindow = new MainWindow(_controller);

        SetupTrayIcon();

        AppDomain.CurrentDomain.ProcessExit += (_, _) => Cleanup();

        bool startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startMinimized)
        {
            _mainWindow.Show();
        }
        else
        {
            _mainWindow.Show();
            _mainWindow.Hide();
        }

        _controller.StartServer();
    }

    private void SetupTrayIcon()
    {
        Icon? ico = null;
        try
        {
            var streamInfo = GetResourceStream(new Uri("pack://application:,,,/Assets/nailong.ico"));
            if (streamInfo != null)
            {
                using var ms = new MemoryStream();
                streamInfo.Stream.CopyTo(ms);
                ms.Position = 0;
                ico = new Icon(ms);
            }
        }
        catch { }

        _trayIcon = new Forms.NotifyIcon
        {
            Text = "NAILONG LINK — 无线副屏主机",
            Icon = ico ?? SystemIcons.Application,
            Visible = true
        };

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开控制面板", null, (_, _) => Dispatcher.Invoke(ShowMainWindow));
        menu.Items.Add("刷新二维码与配对码", null, (_, _) => Dispatcher.Invoke(() =>
        {
            _controller?.Security.RegeneratePin();
            _mainWindow?.RefreshPairingQr();
            ShowMainWindow();
        }));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("恢复本机屏幕与键鼠锁定", null, (_, _) => _controller?.RestoreHostControlAndScreen());
        menu.Items.Add("断开当前平板", null, (_, _) => _controller?.DisconnectClient());
        menu.Items.Add("重启服务", null, (_, _) =>
        {
            _controller?.StopServer();
            _controller?.StartServer();
        });
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("彻底退出 NAILONG LINK", null, (_, _) => Dispatcher.Invoke(ExitApp));

        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(ShowMainWindow);
    }

    public void ShowMainWindow()
    {
        if (_mainWindow == null) return;
        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    public void ExitApp()
    {
        if (_mainWindow != null) _mainWindow.AllowRealClose = true;
        Cleanup();
        Shutdown();
    }

    private void Cleanup()
    {
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        _controller?.Dispose();
        _controller = null;
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
    }
}
