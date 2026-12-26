using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NailongLink.Host.Models;
using NailongLink.Host.Services;
using QRCoder;

namespace NailongLink.Host;

public partial class MainWindow : Window
{
    private readonly HostController _ctrl;
    private bool _lastEasyTierRunning;
    private bool _isLoadingUi;
    public bool AllowRealClose { get; set; }

    public MainWindow(HostController ctrl)
    {
        _ctrl = ctrl;
        InitializeComponent();

        _ctrl.StatsUpdated += s => Dispatcher.BeginInvoke(() => UpdateStatsUi(s));
        _ctrl.LogAdded += line => Dispatcher.BeginInvoke(() => AppendLog(line));
        _ctrl.StateChanged += () => Dispatcher.BeginInvoke(RefreshAllState);

        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _ctrl.ClipboardSync.AttachToWindow(this);
        LoadSettingsIntoUi();
        RefreshPairingQr();
        RefreshNetworkPage();
        RefreshVddPage();
        RefreshTrustedList();
        RefreshAllState();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!AllowRealClose && _ctrl.Settings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
        }
    }

    private void LoadSettingsIntoUi()
    {
        _isLoadingUi = true;
        try
        {
            ChkAutoStart.IsChecked = AutoStartService.IsEnabled();
            ChkMinimizeTray.IsChecked = _ctrl.Settings.MinimizeToTrayOnClose;
            ChkAudio.IsChecked = _ctrl.Settings.AudioEnabled;
            ChkClipboard.IsChecked = _ctrl.Settings.ClipboardSyncEnabled;
            ChkUseVdd.IsChecked = _ctrl.Settings.UseVirtualDisplay;
            ChkTabletOnlyInput.IsChecked = _ctrl.Settings.TabletOnlyInputOnConnect;
            ChkAllowVirtualKeyboard.IsChecked = _ctrl.Settings.AllowTabletVirtualKeyboard;

            var mode = HostScreenGuardService.NormalizeMode(_ctrl.Settings.HostScreenActionOnConnect);
            CmbHostScreenAction.SelectedIndex = mode switch
            {
                "turn_off" => 1,
                "screensaver" => 2,
                _ => 0
            };

            EtExeBox.Text = EasyTierHelper.ResolveBundledExePath(_ctrl.Settings.EasyTierExePath);
            EtNameBox.Text = _ctrl.Settings.EasyTierNetworkName;
            EtSecretBox.Text = _ctrl.Settings.EasyTierNetworkSecret;
            EtPeerBox.Text = _ctrl.Settings.EasyTierPeer;
            ChkEasyTierNoTun.IsChecked = _ctrl.Settings.EasyTierNoTun;
            ChkEasyTierAutoStart.IsChecked = _ctrl.Settings.EasyTierAutoStart;
            ClashYamlBox.Text = NetworkClassifier.GenerateClashTunBypassYaml(_ctrl.Settings.ControlPort, _ctrl.Settings.MediaPort);
        }
        finally
        {
            _isLoadingUi = false;
        }
    }

    public void RefreshPairingQr()
    {
        var payload = _ctrl.BuildPairingPayload();
        var json = JsonSerializer.Serialize(payload);
        PinText.Text = payload.Pin;

        var lines = payload.Endpoints.Select(e => $"{e.Badge}: {e.Host}");
        EndpointsSummary.Text = payload.Endpoints.Count > 0
            ? string.Join("\n", lines)
            : "未检测到可用网卡 IP";

        using var qrGen = new QRCodeGenerator();
        using var qrData = qrGen.CreateQrCode(json, QRCodeGenerator.ECCLevel.M);
        using var qrPng = new PngByteQRCode(qrData);
        var pngBytes = qrPng.GetGraphic(8);
        using var ms = new MemoryStream(pngBytes);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        QrImage.Source = bmp;
    }

    private void RefreshAllState()
    {
        BtnToggleServer.Content = _ctrl.IsRunning ? "停止服务" : "启动服务";
        BtnDisconnect.IsEnabled = _ctrl.IsClientConnected;
        if (_ctrl.IsClientConnected)
        {
            StatusDot.Fill = (System.Windows.Media.Brush)FindResource("AccentGreen");
            SidebarStatusText.Text = "平板已连接";
        }
        else if (_ctrl.IsRunning)
        {
            StatusDot.Fill = (System.Windows.Media.Brush)FindResource("AccentGold");
            SidebarStatusText.Text = "等待扫码/接入";
        }
        else
        {
            StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(102, 112, 133));
            SidebarStatusText.Text = "服务已停止";
        }
        bool etRunning = _ctrl.EasyTier.IsEasyTierRunning;
        var modeSuffix = etRunning ? (_ctrl.EasyTier.IsNoTunActive ? " (免管理员无TUN)" : " (TUN)") : "";
        RemoteStatusText.Text = $"EasyTier: {(etRunning ? $"运行中{modeSuffix}" : "未运行")}  |  Tailscale: {(_ctrl.EasyTier.IsTailscaleDetected ? "已检测到" : "未检测到")}";
        if (etRunning != _lastEasyTierRunning)
        {
            _lastEasyTierRunning = etRunning;
            if (IsLoaded) RefreshPairingQr();
        }
        RefreshTrustedList();
    }

    private void UpdateStatsUi(LiveStreamStats s)
    {
        StatFps.Text = $"{s.EncodeFps:F1} / {s.ClientRxFps:F1} FPS";
        StatBitrate.Text = $"{s.CurrentBitrateKbps / 1000.0:F1} Mbps";
        StatLatency.Text = $"{s.RttMs:F1} / {s.AvgEncodeMs:F1} ms";
        StatDisplay.Text = $"{s.ActiveDisplayName} ({s.ActiveWidth}×{s.ActiveHeight})";
        StatEncoder.Text = s.IsIdlePowerSave ? $"{s.EncoderName} · 静止节能中" : s.EncoderName;
        StatCrispLoss.Text = $"{s.CrispFrames} 帧 / {s.LossPermille / 10.0:F1}%";
        var screenTag = s.ActiveHostScreenMode switch
        {
            "turn_off" => " · 本机已熄屏",
            "screensaver" => " · 本机屏保中",
            _ => ""
        };
        var lockTag = s.IsLocalInputLocked ? " · 仅平板键鼠" : "";
        StatClientInfo.Text = s.IsClientConnected
            ? $"已连接：{s.ConnectedDeviceName} ({s.ConnectedEndpoint}) · 预设：{StreamPreset.FromId(s.ActivePreset).DisplayName}{screenTag}{lockTag}"
            : "当前无平板连接 — 等待 HUAWEI MatePad Pro 接入";
        BtnToggleLocalLock.Content = s.IsLocalInputLocked ? "仅平板键鼠: 开 (点击解锁)" : "仅平板键鼠: 关";
    }

    private void AppendLog(string line)
    {
        LogBox.AppendText(line + Environment.NewLine);
        if (LogBox.Text.Length > 20000)
            LogBox.Text = LogBox.Text[^15000..];
        LogBox.ScrollToEnd();
    }

    private void RefreshNetworkPage()
    {
        var all = NetworkClassifier.DiscoverEndpoints(includeIgnoredVpn: true);
        if (_ctrl.EasyTier.IsEasyTierRunning &&
            !all.Any(e => string.Equals(e.Host, EasyTierHelper.HostVirtualIpv4, StringComparison.OrdinalIgnoreCase)))
        {
            all.Add(new NetworkEndpointInfo
            {
                Type = "overlay",
                Host = EasyTierHelper.HostVirtualIpv4,
                InterfaceName = _ctrl.EasyTier.IsNoTunActive ? "EasyTier (免管理员无TUN)" : "EasyTier TUN",
                Description = "EasyTier P2P 远程组网"
            });
            all = all
                .OrderBy(e => e.Type switch { "lan" => 0, "overlay" => 1, "ipv6" => 2, _ => 3 })
                .ThenBy(e => e.Host)
                .ToList();
        }
        NetList.ItemsSource = all;
        ClashYamlBox.Text = NetworkClassifier.GenerateClashTunBypassYaml(_ctrl.Settings.ControlPort, _ctrl.Settings.MediaPort);
    }

    private void RefreshVddPage()
    {
        bool installed = _ctrl.Vdd.IsDriverInstalled;
        VddStatusText.Text = installed
            ? "已检测到 Parsec Virtual Display Adapter，可自动创建/销毁副屏。"
            : "未检测到 Parsec VDD 驱动（点击右侧一键安装，或暂用下方已有显示器）。";
        VddStatusText.Foreground = (System.Windows.Media.Brush)FindResource(installed ? "AccentGreen" : "AccentGold");

        var mons = NativeCaptureEngine.EnumerateMonitors();
        MonitorCombo.ItemsSource = mons.Select(m => $"{m.DeviceName} ({m.Width}×{m.Height}@{m.RefreshHz}Hz){(m.IsPrimary != 0 ? " [主屏]" : "")}").ToList();
        if (mons.Count > 0 && MonitorCombo.SelectedIndex < 0)
        {
            int idx = mons.FindIndex(m => string.Equals(m.DeviceName, _ctrl.Settings.ManualDisplayDevice, StringComparison.OrdinalIgnoreCase));
            MonitorCombo.SelectedIndex = idx >= 0 ? idx : 0;
        }
    }

    private void RefreshTrustedList()
    {
        var list = _ctrl.Security.GetTrustedDevices();
        TrustedList.ItemsSource = list;
        TrustedEmptyText.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageDashboard == null) return;
        PageDashboard.Visibility = NavDashboard.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageNetwork.Visibility = NavNetwork.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageRemote.Visibility = NavRemote.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageVdd.Visibility = NavVdd.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        if (NavNetwork.IsChecked == true) RefreshNetworkPage();
        if (NavVdd.IsChecked == true) RefreshVddPage();
        if (NavSettings.IsChecked == true) RefreshTrustedList();
    }

    private void BtnToggleServer_Click(object sender, RoutedEventArgs e)
    {
        if (_ctrl.IsRunning) _ctrl.StopServer();
        else _ctrl.StartServer();
    }

    private void BtnDisconnect_Click(object sender, RoutedEventArgs e) => _ctrl.DisconnectClient();

    private void BtnRefreshQr_Click(object sender, RoutedEventArgs e)
    {
        _ctrl.Security.RegeneratePin();
        RefreshPairingQr();
    }

    private void PresetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string preset)
            _ctrl.ApplyPreset(preset);
    }

    private void ResBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string res)
        {
            var parts = res.Split('x');
            if (parts.Length == 2 && int.TryParse(parts[0], out int w) && int.TryParse(parts[1], out int h))
                _ctrl.ChangeResolution(w, h, 60);
        }
    }

    private void BtnRefreshNet_Click(object sender, RoutedEventArgs e)
    {
        RefreshNetworkPage();
        RefreshPairingQr();
    }

    private void BtnSetupFirewall_Click(object sender, RoutedEventArgs e)
    {
        RunHelperScript("setup-firewall.ps1", "已请求管理员权限放行防火墙端口 (TCP 24800 / UDP 24801)。");
    }

    private void BtnCopyClashRule_Click(object sender, RoutedEventArgs e)
    {
        System.Windows.Clipboard.SetText(ClashYamlBox.Text);
        System.Windows.MessageBox.Show("已复制 Clash / Mihomo TUN 分流规则到剪贴板。", "NAILONG LINK");
    }

    private void BtnBrowseEasyTier_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "EasyTier (easytier-core.exe)|easytier-core.exe|可执行文件|*.exe" };
        if (dlg.ShowDialog() == true)
        {
            EtExeBox.Text = dlg.FileName;
            _ctrl.Settings.EasyTierExePath = dlg.FileName;
            _ctrl.SaveSettings();
        }
    }

    private void EasyTierOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isLoadingUi) return;
        _ctrl.Settings.EasyTierNoTun = ChkEasyTierNoTun.IsChecked == true;
        _ctrl.Settings.EasyTierAutoStart = ChkEasyTierAutoStart.IsChecked == true;
        _ctrl.SaveSettings();
    }

    private void BtnStartEasyTier_Click(object sender, RoutedEventArgs e)
    {
        _ctrl.Settings.EasyTierExePath = EtExeBox.Text.Trim();
        _ctrl.Settings.EasyTierNetworkName = EtNameBox.Text.Trim();
        _ctrl.Settings.EasyTierNetworkSecret = EtSecretBox.Text.Trim();
        _ctrl.Settings.EasyTierPeer = EtPeerBox.Text.Trim();
        _ctrl.Settings.EasyTierNoTun = ChkEasyTierNoTun.IsChecked == true;
        _ctrl.Settings.EasyTierAutoStart = ChkEasyTierAutoStart.IsChecked == true;
        _ctrl.SaveSettings();
        var (ok, msg) = _ctrl.EasyTier.StartEasyTier(
            _ctrl.Settings.EasyTierExePath,
            _ctrl.Settings.EasyTierNetworkName,
            _ctrl.Settings.EasyTierNetworkSecret,
            _ctrl.Settings.EasyTierPeer,
            _ctrl.Settings.EasyTierNoTun);
        System.Windows.MessageBox.Show(msg, "NAILONG LINK", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        RefreshAllState();
        if (ok)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(2200);
                Dispatcher.Invoke(() =>
                {
                    RefreshNetworkPage();
                    RefreshPairingQr();
                    RefreshAllState();
                });
            });
        }
    }

    private void BtnStopEasyTier_Click(object sender, RoutedEventArgs e)
    {
        _ctrl.EasyTier.StopEasyTier();
        RefreshAllState();
    }

    private void BtnCopyEtClient_Click(object sender, RoutedEventArgs e)
    {
        var txt = $"network-name: {EtNameBox.Text.Trim()}\nnetwork-secret: {EtSecretBox.Text.Trim()}\npeer: {EtPeerBox.Text.Trim()}\n电脑虚拟IP: 10.144.144.1";
        System.Windows.Clipboard.SetText(txt);
        System.Windows.MessageBox.Show("已复制平板端 EasyTier 组网参数。", "NAILONG LINK");
    }

    private void BtnInstallVdd_Click(object sender, RoutedEventArgs e)
    {
        RunHelperScript("install-vdd.ps1", "已启动 Parsec VDD 安装与 16:10 分辨率注册脚本。");
    }

    private void BtnRefreshVdd_Click(object sender, RoutedEventArgs e) => RefreshVddPage();

    private void BtnTestAddVdd_Click(object sender, RoutedEventArgs e)
    {
        var res = _ctrl.Vdd.AddDisplay(2560, 1600, 60);
        System.Windows.MessageBox.Show(res.Message, "NAILONG LINK");
        RefreshVddPage();
    }

    private void BtnTestRemoveVdd_Click(object sender, RoutedEventArgs e)
    {
        _ctrl.Vdd.RemoveDisplay();
        System.Windows.MessageBox.Show("已卸载测试虚拟副屏。", "NAILONG LINK");
        RefreshVddPage();
    }

    private void VddOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isLoadingUi) return;
        _ctrl.Settings.UseVirtualDisplay = ChkUseVdd.IsChecked == true;
        _ctrl.SaveSettings();
    }

    private void MonitorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || MonitorCombo.SelectedItem is not string label) return;
        var devName = label.Split(' ')[0];
        _ctrl.Settings.ManualDisplayDevice = devName;
        _ctrl.SaveSettings();
    }

    private void BtnRevokeDevice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string id)
        {
            _ctrl.Security.RevokeDevice(id);
            RefreshTrustedList();
        }
    }

    private void Setting_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isLoadingUi) return;
        bool autoStart = ChkAutoStart.IsChecked == true;
        AutoStartService.SetEnabled(autoStart);
        _ctrl.Settings.AutoStartWithWindows = autoStart;
        _ctrl.Settings.MinimizeToTrayOnClose = ChkMinimizeTray.IsChecked == true;
        _ctrl.Settings.ClipboardSyncEnabled = ChkClipboard.IsChecked == true;
        _ctrl.SetAudioEnabled(ChkAudio.IsChecked == true);
        _ctrl.SaveSettings();
    }

    private void HostScreenBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string mode)
        {
            if (!_ctrl.IsClientConnected && mode != "none")
            {
                System.Windows.MessageBox.Show("请先连接平板后再切换本机熄屏或屏保（也可在「信任设备与设置」页配置连接时自动触发）。", "NAILONG LINK");
                return;
            }
            _ctrl.SetHostScreenMode(mode);
        }
    }

    private void BtnToggleLocalLock_Click(object sender, RoutedEventArgs e)
    {
        bool next = !_ctrl.InputBlocker.IsLocked;
        if (next && !_ctrl.IsClientConnected)
        {
            System.Windows.MessageBox.Show("请先连接平板后再启用仅平板键鼠模式，以免误锁本机（可在「信任设备与设置」页设为连接时自动启用）。", "NAILONG LINK");
            return;
        }
        _ctrl.SetLocalInputLocked(next);
    }

    private void CmbHostScreenAction_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _isLoadingUi || CmbHostScreenAction.SelectedItem is not ComboBoxItem item || item.Tag is not string mode) return;
        _ctrl.SetHostScreenMode(mode, persistDefault: true);
    }

    private void ControlPolicy_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isLoadingUi) return;
        _ctrl.SetLocalInputLocked(ChkTabletOnlyInput.IsChecked == true, persistDefault: true);
        _ctrl.SetAllowVirtualKeyboard(ChkAllowVirtualKeyboard.IsChecked == true);
    }

    private void BtnRestoreNow_Click(object sender, RoutedEventArgs e)
    {
        _ctrl.RestoreHostControlAndScreen();
    }

    private async void BtnTestControlPolicy_Click(object sender, RoutedEventArgs e)
    {
        var mode = (CmbHostScreenAction.SelectedItem as ComboBoxItem)?.Tag as string ?? "none";
        bool lockInput = ChkTabletOnlyInput.IsChecked == true;
        if (mode == "none" && !lockInput)
        {
            System.Windows.MessageBox.Show("请先选择“熄灭本机屏幕 / 进入本机屏保”或勾选“仅通过平板控制键鼠”，再点击测试。", "NAILONG LINK");
            return;
        }

        BtnTestControlPolicy.IsEnabled = false;
        BtnTestControlPolicy.Content = "测试中（5 秒后自动恢复，或按 Ctrl+Alt+Shift+U）...";
        try
        {
            if (mode != "none")
            {
                var (_, sMsg) = _ctrl.ScreenGuard.ApplyMode(mode, _ctrl.Settings.ManualDisplayDevice, isVirtualDisplay: false);
                AppendLog($"[自测] {sMsg}");
            }
            if (lockInput)
            {
                var (_, lMsg) = _ctrl.InputBlocker.EnableLock();
                AppendLog($"[自测] {lMsg}");
            }
            await Task.Delay(5000);
        }
        finally
        {
            _ctrl.RestoreHostControlAndScreen();
            BtnTestControlPolicy.Content = "测试当前熄屏/屏保与锁键鼠 (5秒自动恢复)";
            BtnTestControlPolicy.IsEnabled = true;
        }
    }

    private void RunHelperScript(string scriptName, string fallbackMsg)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "scripts", scriptName);
        if (!File.Exists(path))
            path = Path.Combine(AppContext.BaseDirectory, "..", "..", "scripts", scriptName);
        if (!File.Exists(path))
        {
            System.Windows.MessageBox.Show($"未找到脚本: {scriptName}", "NAILONG LINK", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{path}\"",
                UseShellExecute = true,
                Verb = "runas"
            });
            AppendLog(fallbackMsg);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"启动脚本失败: {ex.Message}", "NAILONG LINK", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
