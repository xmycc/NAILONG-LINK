using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NailongLink.Host.Models;

namespace NailongLink.Host.Services;

/// <summary>
/// Central server orchestrating TLS 1.3 control channel, TOFU auth, AES-256-GCM UDP media,
/// Parsec VDD dynamic display lifecycle, NailongCore capture/NVENC, WASAPI Opus audio,
/// input injection, clipboard sync, and Remote ABR.
/// </summary>
public sealed class HostController : IDisposable
{
    public AppSettings Settings { get; }
    public SecurityManager Security { get; }
    public ParsecVddManager Vdd { get; } = new();
    public EasyTierHelper EasyTier { get; } = new();
    public ClipboardSyncService ClipboardSync { get; } = new();
    public HostScreenGuardService ScreenGuard { get; } = new();
    public LocalInputBlockerService InputBlocker { get; } = new();

    private readonly SettingsService _settingsService = new();
    private readonly NativeCaptureEngine _capture = new();
    private readonly UdpMediaTransport _udp = new();
    private readonly AudioCaptureService _audio = new();
    private readonly InputInjector _input = new();
    private readonly AbrController _abr = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _serverCts;
    private Task? _acceptTask;
    private System.Threading.Timer? _statsTimer;

    private readonly object _sessionLock = new();
    private TcpClient? _activeTcp;
    private SslStream? _activeSsl;
    private readonly SemaphoreSlim _controlWriteLock = new(1, 1);
    private string _activeSessionId = "";
    private string _activeDeviceName = "";
    private string _activeEndpoint = "";
    private bool _isRemoteLink;
    private StreamPreset _activePreset;
    private int _activeWidth = 2560;
    private int _activeHeight = 1600;
    private int _activeFps = 60;
    private bool _activeAudioEnabled = true;
    private string _activeDisplayDevice = "";
    private volatile bool _clientConnected;

    private double _clientRxFps;
    private double _clientDecodeMs;
    private double _clientLossPermille;
    private double _clientRttMs;
    private ulong _lastCrispFrames;

    public bool IsRunning => _listener != null;
    public bool IsClientConnected => _clientConnected;

    public event Action<LiveStreamStats>? StatsUpdated;
    public event Action<string>? LogAdded;
    public event Action? StateChanged;

    public HostController()
    {
        Settings = _settingsService.Load();
        Security = new SecurityManager();
        _activePreset = StreamPreset.FromId(Settings.DefaultPreset);
        _activeWidth = Settings.DefaultWidth;
        _activeHeight = Settings.DefaultHeight;
        _activeFps = Settings.DefaultFps;
        _activeAudioEnabled = Settings.AudioEnabled;
        _input.AllowKeyboardInput = Settings.AllowTabletVirtualKeyboard;
        ClipboardSync.Enabled = Settings.ClipboardSyncEnabled;

        InputBlocker.EmergencyUnlockTriggered += () =>
        {
            ScreenGuard.Restore();
            EmitLog("已通过紧急快捷键 Ctrl+Alt+Shift+U 解除本机键鼠锁定与熄屏/屏保");
            StateChanged?.Invoke();
        };

        _capture.EncodedFrame += OnEncodedVideoFrame;
        _capture.CrispFrame += OnCrispFrame;
        _capture.LogMessage += (lvl, msg) => EmitLog($"[Core/{lvl}] {msg}");
        _audio.AudioPacketReady += (bytes, seq, tsUs) =>
        {
            if (_clientConnected && _activeAudioEnabled)
                _udp.SendAudioFrame(bytes, seq, tsUs);
        };
        _udp.ClientEndpointLearned += ep =>
        {
            EmitLog($"UDP 媒体通道已握手: {ep}");
            _capture.ForceIdr();
        };
        _udp.NackReceived += (_, _) => _capture.ForceIdr();
        ClipboardSync.LocalClipboardChanged += text =>
        {
            if (_clientConnected && Settings.ClipboardSyncEnabled)
            {
                _ = SendControlAsync(ControlMsgType.ClipboardSync, Encoding.UTF8.GetBytes(text));
            }
        };
    }

    public void SaveSettings()
    {
        ClipboardSync.Enabled = Settings.ClipboardSyncEnabled;
        _settingsService.Save(Settings);
    }

    public PairingQrPayload BuildPairingPayload()
    {
        var endpoints = NetworkClassifier.DiscoverEndpoints(includeIgnoredVpn: false);
        if (EasyTier.IsEasyTierRunning &&
            !endpoints.Any(e => string.Equals(e.Host, EasyTierHelper.HostVirtualIpv4, StringComparison.OrdinalIgnoreCase)))
        {
            endpoints.Add(new NetworkEndpointInfo
            {
                Type = "overlay",
                Host = EasyTierHelper.HostVirtualIpv4,
                InterfaceName = EasyTier.IsNoTunActive ? "EasyTier (免管理员无TUN)" : "EasyTier TUN",
                Description = "EasyTier P2P 远程组网"
            });
            endpoints = endpoints
                .OrderBy(e => e.Type switch { "lan" => 0, "overlay" => 1, "ipv6" => 2, _ => 3 })
                .ThenBy(e => e.Host)
                .ToList();
        }
        return new PairingQrPayload
        {
            Version = 1,
            Name = Environment.MachineName,
            CertFingerprint = Security.CertFingerprintHex,
            Pin = Security.GetValidPin(),
            Port = Settings.ControlPort,
            UdpPort = Settings.MediaPort,
            Endpoints = endpoints
        };
    }

    public bool StartServer()
    {
        if (IsRunning) return true;
        try
        {
            _serverCts = new CancellationTokenSource();
            _udp.Start(Settings.MediaPort);

            _listener = new TcpListener(IPAddress.IPv6Any, Settings.ControlPort);
            _listener.Server.DualMode = true;
            _listener.Start();

            _acceptTask = Task.Run(() => AcceptLoop(_serverCts.Token));
            _statsTimer = new System.Threading.Timer(_ => PublishStats(), null, 500, 500);

            EmitLog($"NAILONG LINK 服务已启动 (TCP {Settings.ControlPort} TLS 1.3 / UDP {Settings.MediaPort} AES-256-GCM)");

            if (Settings.EasyTierAutoStart &&
                !EasyTier.IsEasyTierRunning &&
                !string.IsNullOrWhiteSpace(Settings.EasyTierNetworkName) &&
                !string.IsNullOrWhiteSpace(Settings.EasyTierNetworkSecret))
            {
                var (ok, etMsg) = EasyTier.StartEasyTier(
                    Settings.EasyTierExePath,
                    Settings.EasyTierNetworkName,
                    Settings.EasyTierNetworkSecret,
                    Settings.EasyTierPeer,
                    Settings.EasyTierNoTun);
                EmitLog(etMsg);
                if (ok)
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(2500).ConfigureAwait(false);
                        StateChanged?.Invoke();
                    });
                }
            }

            StateChanged?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            EmitLog($"启动服务失败: {ex.Message}");
            StopServer();
            return false;
        }
    }

    public void StopServer()
    {
        DisconnectClient("服务端已停止");
        _statsTimer?.Dispose();
        _statsTimer = null;
        _serverCts?.Cancel();
        try { _listener?.Stop(); } catch { }
        _listener = null;
        try { _acceptTask?.Wait(500); } catch { }
        _serverCts?.Dispose();
        _serverCts = null;
        _udp.Stop();
        EmitLog("服务已停止");
        StateChanged?.Invoke();
    }

    public void DisconnectClient(string reason = "电脑端主动断开")
    {
        if (!_clientConnected && _activeTcp == null) return;
        try
        {
            if (_activeSsl != null)
            {
                _ = SendControlJsonAsync(ControlMsgType.Disconnect, new { reason });
            }
        }
        catch { }
        CleanupActiveSession();
        EmitLog($"已断开平板连接: {reason}");
        StateChanged?.Invoke();
    }

    public void ApplyPreset(string presetId)
    {
        var preset = StreamPreset.FromId(presetId);
        _activePreset = preset;
        Settings.DefaultPreset = preset.Id;
        SaveSettings();

        int bitrate = _isRemoteLink ? preset.RemoteBitrateKbps : preset.LanBitrateKbps;
        _udp.FecEnabled = preset.FecEnabled || _isRemoteLink;
        _udp.MaxPayloadSize = (_isRemoteLink || preset.Id == "remote") ? 1180 : 1350;
        _abr.Reset(bitrate, 4000, _isRemoteLink ? 25000 : 60000);

        _capture.Reconfigure(new NlRuntimeConfig
        {
            BitrateKbps = bitrate,
            CrispStaticEnabled = preset.CrispStaticEnabled ? 1 : 0,
            CrispDelayMs = preset.CrispDelayMs,
            PowerSaveEnabled = preset.PowerSaveEnabled ? 1 : 0,
            PowerSaveDelayMs = preset.PowerSaveDelayMs,
            DrawCursor = 1,
            KeyframeIntervalMs = preset.KeyframeIntervalMs
        });
        _capture.ForceIdr();
        EmitLog($"已切换预设: {preset.DisplayName} ({bitrate / 1000.0:F0} Mbps)");
        StateChanged?.Invoke();
    }

    public void ChangeResolution(int width, int height, int fps = 60)
    {
        _activeWidth = width;
        _activeHeight = height;
        _activeFps = fps;
        Settings.DefaultWidth = width;
        Settings.DefaultHeight = height;
        SaveSettings();

        if (_clientConnected)
        {
            if (Settings.UseVirtualDisplay && !string.IsNullOrEmpty(Vdd.ActiveDisplayDeviceName))
            {
                Vdd.ChangeResolution(width, height, fps);
                Thread.Sleep(150);
            }
            StartCapturePipeline();
        }
        EmitLog($"已切换分辨率: {width}×{height}@{fps}Hz");
        StateChanged?.Invoke();
    }

    public void SetAudioEnabled(bool enabled)
    {
        _activeAudioEnabled = enabled;
        Settings.AudioEnabled = enabled;
        _audio.IsMuted = !enabled;
        SaveSettings();
        EmitLog(enabled ? "音频串流已开启" : "音频串流已静音");
        StateChanged?.Invoke();
    }

    public void ForceRefresh() => _capture.ForceIdr();

    public void SetHostScreenMode(string mode, bool persistDefault = false)
    {
        var normalized = HostScreenGuardService.NormalizeMode(mode);
        if (persistDefault)
        {
            Settings.HostScreenActionOnConnect = normalized;
            SaveSettings();
        }
        if (_clientConnected)
        {
            bool isVdd = Settings.UseVirtualDisplay && !string.IsNullOrEmpty(Vdd.ActiveDisplayDeviceName);
            var (_, msg) = ScreenGuard.ApplyMode(normalized, _activeDisplayDevice, isVdd);
            EmitLog(msg);
        }
        else if (normalized == "none")
        {
            ScreenGuard.Restore();
        }
        StateChanged?.Invoke();
    }

    public void SetLocalInputLocked(bool locked, bool persistDefault = false)
    {
        if (persistDefault)
        {
            Settings.TabletOnlyInputOnConnect = locked;
            SaveSettings();
        }
        if (locked && _clientConnected)
        {
            var (_, msg) = InputBlocker.EnableLock();
            EmitLog(msg);
        }
        else if (!locked)
        {
            InputBlocker.DisableLock();
            EmitLog("已解除本机物理键鼠锁定");
        }
        StateChanged?.Invoke();
    }

    public void SetAllowVirtualKeyboard(bool allow)
    {
        Settings.AllowTabletVirtualKeyboard = allow;
        _input.AllowKeyboardInput = allow;
        SaveSettings();
        EmitLog(allow ? "已允许平板呼出虚拟键盘" : "已禁用平板虚拟键盘输入");
        StateChanged?.Invoke();
    }

    public void RestoreHostControlAndScreen()
    {
        InputBlocker.DisableLock();
        ScreenGuard.Restore();
        EmitLog("已手动恢复本机屏幕与物理键鼠");
        StateChanged?.Invoke();
    }

    private async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                client.NoDelay = true;
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    private async Task HandleClientAsync(TcpClient tcp, CancellationToken serverCt)
    {
        SslStream? ssl = null;
        string remoteIpStr = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
        try
        {
            ssl = new SslStream(tcp.GetStream(), false);
            var sslOptions = new SslServerAuthenticationOptions
            {
                ServerCertificate = Security.ServerCertificate,
                EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
                ClientCertificateRequired = false
            };
            await ssl.AuthenticateAsServerAsync(sslOptions, serverCt).ConfigureAwait(false);

            // Step 1: Send challenge nonce
            var nonce = RandomNumberGenerator.GetBytes(32);
            await ProtocolCodec.WriteJsonAsync(ssl, ControlMsgType.ServerChallenge, new
            {
                protocolVersion = 1,
                serverName = Environment.MachineName,
                nonceB64 = Convert.ToBase64String(nonce),
                certFingerprint = Security.CertFingerprintHex
            }, serverCt).ConfigureAwait(false);

            // Step 2: Read HELLO_AUTH
            var frame = await ProtocolCodec.ReadFrameAsync(ssl, serverCt).ConfigureAwait(false);
            if (frame == null || frame.Value.Type != ControlMsgType.HelloAuth)
                return;

            using var doc = JsonDocument.Parse(frame.Value.Payload);
            var root = doc.RootElement;
            string deviceId = root.GetProperty("deviceId").GetString() ?? "";
            string deviceName = root.TryGetProperty("deviceName", out var dn) ? dn.GetString() ?? "Tablet" : "Tablet";
            string pubKey = root.GetProperty("pubKeySpkiB64").GetString() ?? "";
            string? pin = root.TryGetProperty("pin", out var pinEl) ? pinEl.GetString() : null;
            string sig = root.GetProperty("signatureB64").GetString() ?? "";

            var auth = Security.VerifyAndAuthorize(deviceId, deviceName, pubKey, pin, nonce, sig);
            if (!auth.Ok)
            {
                EmitLog($"拒绝未授权连接 ({deviceName} @ {remoteIpStr}): {auth.Reason}");
                await ProtocolCodec.WriteJsonAsync(ssl, ControlMsgType.AuthResult, new { ok = false, reason = auth.Reason }, serverCt).ConfigureAwait(false);
                return;
            }

            // Replace any previous active session cleanly
            CleanupActiveSession();

            var sessionId = Guid.NewGuid().ToString("N");
            var udpKey = RandomNumberGenerator.GetBytes(32);
            var udpSalt = RandomNumberGenerator.GetBytes(4);

            _isRemoteLink = IsLikelyRemoteIp((tcp.Client.RemoteEndPoint as IPEndPoint)?.Address, EasyTier.IsEasyTierRunning && EasyTier.IsNoTunActive);
            _activeEndpoint = remoteIpStr;
            _activeDeviceName = deviceName;
            _activeSessionId = sessionId;

            lock (_sessionLock)
            {
                _activeTcp = tcp;
                _activeSsl = ssl;
            }

            // Prepare virtual display (or fallback to selected physical display)
            PrepareActiveDisplay();
            _udp.SetSession(sessionId, udpKey, udpSalt);
            _udp.FecEnabled = _activePreset.FecEnabled || _isRemoteLink;
            _udp.MaxPayloadSize = _isRemoteLink ? 1180 : 1350;

            var displays = NativeCaptureEngine.EnumerateMonitors()
                .Select(m => new { id = m.DeviceName, name = $"{m.DeviceName} ({m.Width}×{m.Height})", width = m.Width, height = m.Height, primary = m.IsPrimary != 0 })
                .ToList();

            await ProtocolCodec.WriteJsonAsync(ssl, ControlMsgType.AuthResult, new
            {
                ok = true,
                reason = auth.Reason,
                sessionId,
                udpPort = Settings.MediaPort,
                udpKeyB64 = Convert.ToBase64String(udpKey),
                udpSaltB64 = Convert.ToBase64String(udpSalt),
                serverName = Environment.MachineName,
                activeWidth = _activeWidth,
                activeHeight = _activeHeight,
                activeFps = _activeFps,
                codec = Settings.PreferredCodec,
                preset = _activePreset.Id,
                audioEnabled = _activeAudioEnabled,
                crispStaticEnabled = _activePreset.CrispStaticEnabled,
                powerSaveEnabled = _activePreset.PowerSaveEnabled,
                hostScreenMode = HostScreenGuardService.NormalizeMode(Settings.HostScreenActionOnConnect),
                tabletOnlyInput = Settings.TabletOnlyInputOnConnect,
                allowVirtualKeyboard = Settings.AllowTabletVirtualKeyboard,
                displays
            }, serverCt).ConfigureAwait(false);

            _clientConnected = true;
            _input.AllowKeyboardInput = Settings.AllowTabletVirtualKeyboard;
            StartCapturePipeline();
            _audio.IsMuted = !_activeAudioEnabled;
            _audio.Start();

            // Apply configured host screen behavior (turn_off / screensaver) and tablet-only input lock
            var screenMode = HostScreenGuardService.NormalizeMode(Settings.HostScreenActionOnConnect);
            if (screenMode != "none")
            {
                bool isVdd = Settings.UseVirtualDisplay && !string.IsNullOrEmpty(Vdd.ActiveDisplayDeviceName);
                var (_, sMsg) = ScreenGuard.ApplyMode(screenMode, _activeDisplayDevice, isVdd);
                EmitLog(sMsg);
            }
            if (Settings.TabletOnlyInputOnConnect)
            {
                var (_, lMsg) = InputBlocker.EnableLock();
                EmitLog(lMsg);
            }

            EmitLog($"平板已连接: {deviceName} ({remoteIpStr}, {(_isRemoteLink ? "远程模式" : "局域网模式")})");
            StateChanged?.Invoke();

            // Control receive loop
            while (!serverCt.IsCancellationRequested && _clientConnected)
            {
                var msg = await ProtocolCodec.ReadFrameAsync(ssl, serverCt).ConfigureAwait(false);
                if (msg == null) break;
                HandleControlMessage(msg.Value.Type, msg.Value.Payload);
            }
        }
        catch (Exception ex)
        {
            if (_clientConnected) EmitLog($"控制通道异常 ({remoteIpStr}): {ex.Message}");
        }
        finally
        {
            bool wasActive;
            lock (_sessionLock) { wasActive = ReferenceEquals(_activeTcp, tcp); }
            if (wasActive)
            {
                CleanupActiveSession();
                EmitLog($"平板已断开: {_activeDeviceName}");
                StateChanged?.Invoke();
            }
            try { ssl?.Dispose(); } catch { }
            try { tcp.Dispose(); } catch { }
        }
    }

    private void PrepareActiveDisplay()
    {
        if (Settings.UseVirtualDisplay && Vdd.IsDriverInstalled)
        {
            var res = Vdd.AddDisplay(_activeWidth, _activeHeight, _activeFps);
            EmitLog(res.Message);
            if (res.Ok && !string.IsNullOrEmpty(res.DeviceName))
            {
                _activeDisplayDevice = res.DeviceName;
                UpdateInputBoundsForDevice(_activeDisplayDevice);
                return;
            }
        }

        _activeDisplayDevice = Settings.ManualDisplayDevice;
        UpdateInputBoundsForDevice(_activeDisplayDevice);
    }

    private void UpdateInputBoundsForDevice(string deviceName)
    {
        var mons = NativeCaptureEngine.EnumerateMonitors();
        var match = !string.IsNullOrEmpty(deviceName)
            ? mons.FirstOrDefault(m => string.Equals(m.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase))
            : mons.FirstOrDefault(m => m.IsPrimary != 0);
        if (match.Width <= 0 && mons.Count > 0) match = mons[0];
        if (match.Width > 0)
        {
            _input.UpdateTargetMonitor(match.Left, match.Top, match.Width, match.Height);
            _activeDisplayDevice = match.DeviceName;
        }
    }

    private void StartCapturePipeline()
    {
        int bitrate = _isRemoteLink ? _activePreset.RemoteBitrateKbps : _activePreset.LanBitrateKbps;
        _abr.Reset(bitrate, 4000, _isRemoteLink ? 25000 : 60000);

        var cfg = new NlConfig
        {
            DeviceName = _activeDisplayDevice,
            OutputWidth = _activeWidth,
            OutputHeight = _activeHeight,
            Fps = _activeFps,
            BitrateKbps = bitrate,
            Codec = Settings.PreferredCodec.Equals("h264", StringComparison.OrdinalIgnoreCase) ? 1 : 0,
            CrispStaticEnabled = _activePreset.CrispStaticEnabled ? 1 : 0,
            CrispDelayMs = _activePreset.CrispDelayMs,
            PowerSaveEnabled = _activePreset.PowerSaveEnabled ? 1 : 0,
            PowerSaveDelayMs = _activePreset.PowerSaveDelayMs,
            DrawCursor = 1
        };
        if (!_capture.Start(cfg))
        {
            EmitLog("抓屏编码引擎启动失败，请查看日志。");
        }
    }

    private void HandleControlMessage(ControlMsgType type, byte[] payload)
    {
        switch (type)
        {
            case ControlMsgType.Ping when payload.Length >= 8:
            {
                var pong = new byte[16];
                Buffer.BlockCopy(payload, 0, pong, 0, 8);
                BinaryPrimitives.WriteInt64BigEndian(pong.AsSpan(8, 8), (long)NativeCaptureEngine.NowUs());
                _ = SendControlAsync(ControlMsgType.Pong, pong);
                break;
            }
            case ControlMsgType.InputEvent:
                _input.HandleBinaryEvent(payload);
                break;
            case ControlMsgType.ClipboardSync:
                if (Settings.ClipboardSyncEnabled)
                    ClipboardSync.ApplyRemoteText(Encoding.UTF8.GetString(payload));
                break;
            case ControlMsgType.KeyframeReq:
                _capture.ForceIdr();
                break;
            case ControlMsgType.ConfigChange:
                HandleConfigChange(payload);
                break;
            case ControlMsgType.StatsFeedback:
                HandleStatsFeedback(payload);
                break;
            case ControlMsgType.Disconnect:
                CleanupActiveSession();
                StateChanged?.Invoke();
                break;
        }
    }

    private void HandleConfigChange(byte[] payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var r = doc.RootElement;
            bool resChanged = false;
            int w = _activeWidth, h = _activeHeight, fps = _activeFps;
            if (r.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out int nw) && nw > 0) { w = nw; resChanged = true; }
            if (r.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out int nh) && nh > 0) { h = nh; resChanged = true; }
            if (r.TryGetProperty("fps", out var fEl) && fEl.TryGetInt32(out int nf) && nf > 0) { fps = nf; }
            if (r.TryGetProperty("preset", out var pEl) && pEl.GetString() is string pid) ApplyPreset(pid);
            if (r.TryGetProperty("audioEnabled", out var aEl)) SetAudioEnabled(aEl.GetBoolean());
            if (r.TryGetProperty("hostScreenMode", out var hmEl) && hmEl.GetString() is string hMode) SetHostScreenMode(hMode);
            if (r.TryGetProperty("tabletOnlyInput", out var tlEl)) SetLocalInputLocked(tlEl.GetBoolean());
            if (r.TryGetProperty("displayId", out var dEl) && dEl.GetString() is string did)
            {
                _activeDisplayDevice = did;
                UpdateInputBoundsForDevice(did);
                StartCapturePipeline();
            }
            if (resChanged) ChangeResolution(w, h, fps);
        }
        catch { }
    }

    private void HandleStatsFeedback(byte[] payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var r = doc.RootElement;
            _clientRxFps = r.TryGetProperty("rxFps", out var v1) ? v1.GetDouble() : 0;
            _clientDecodeMs = r.TryGetProperty("decodeMs", out var v2) ? v2.GetDouble() : 0;
            _clientLossPermille = r.TryGetProperty("lossPermille", out var v3) ? v3.GetDouble() : 0;
            _clientRttMs = r.TryGetProperty("rttMs", out var v4) ? v4.GetDouble() : 0;
            double jitter = r.TryGetProperty("jitterMs", out var v5) ? v5.GetDouble() : 0;

            if ((_isRemoteLink || _activePreset.Id == "remote") &&
                _abr.OnFeedback(_clientRttMs, _clientLossPermille, jitter, out int newBitrate))
            {
                _capture.Reconfigure(new NlRuntimeConfig
                {
                    BitrateKbps = newBitrate,
                    CrispStaticEnabled = _activePreset.CrispStaticEnabled ? 1 : 0,
                    CrispDelayMs = _activePreset.CrispDelayMs,
                    PowerSaveEnabled = _activePreset.PowerSaveEnabled ? 1 : 0,
                    PowerSaveDelayMs = _activePreset.PowerSaveDelayMs,
                    DrawCursor = 1,
                    KeyframeIntervalMs = _activePreset.KeyframeIntervalMs
                });
            }
        }
        catch { }
    }

    private void OnEncodedVideoFrame(byte[] data, uint frameSeq, ulong captureTsUs, bool isKeyframe, int codec)
    {
        if (!_clientConnected) return;
        _udp.SendVideoFrame(data, frameSeq, captureTsUs, isKeyframe, codec);
    }

    private void OnCrispFrame(byte[] png, uint frameSeq, ushort width, ushort height)
    {
        if (!_clientConnected) return;
        _lastCrispFrames++;
        var payload = ProtocolCodec.BuildStaticCrispPayload(frameSeq, width, height, png);
        _ = SendControlAsync(ControlMsgType.StaticCrispFrame, payload);
    }

    private async Task SendControlAsync(ControlMsgType type, byte[] payload)
    {
        SslStream? ssl;
        lock (_sessionLock) ssl = _activeSsl;
        if (ssl == null) return;
        if (!await _controlWriteLock.WaitAsync(500).ConfigureAwait(false)) return;
        try
        {
            await ProtocolCodec.WriteFrameAsync(ssl, type, payload, CancellationToken.None).ConfigureAwait(false);
        }
        catch { }
        finally { _controlWriteLock.Release(); }
    }

    private Task SendControlJsonAsync<T>(ControlMsgType type, T obj) =>
        SendControlAsync(type, JsonSerializer.SerializeToUtf8Bytes(obj));

    private void CleanupActiveSession()
    {
        // CRITICAL ORDER: restore local input & host screen BEFORE tearing down virtual display
        InputBlocker.DisableLock();
        ScreenGuard.Restore();

        _clientConnected = false;
        _capture.Stop();
        _audio.Stop();
        _udp.ClearSession();
        Vdd.RemoveDisplay(); // Always tear down virtual display on disconnect so no ghost monitors remain!

        lock (_sessionLock)
        {
            try { _activeSsl?.Dispose(); } catch { }
            try { _activeTcp?.Dispose(); } catch { }
            _activeSsl = null;
            _activeTcp = null;
            _activeSessionId = "";
        }
    }

    private void PublishStats()
    {
        var cs = _capture.GetStats();
        var s = new LiveStreamStats
        {
            IsRunning = IsRunning,
            IsClientConnected = _clientConnected,
            ConnectedDeviceName = _activeDeviceName,
            ConnectedEndpoint = _activeEndpoint,
            ActiveDisplayName = string.IsNullOrEmpty(_activeDisplayDevice) ? "主显示器" : _activeDisplayDevice,
            EncoderName = string.IsNullOrEmpty(cs.EncoderName) ? "待机" : cs.EncoderName,
            ActivePreset = _activePreset.Id,
            ActiveWidth = _activeWidth,
            ActiveHeight = _activeHeight,
            CaptureFps = cs.CaptureFps,
            EncodeFps = cs.EncodeFps,
            ClientRxFps = _clientRxFps,
            AvgEncodeMs = cs.AvgEncodeMs,
            ClientDecodeMs = _clientDecodeMs,
            RttMs = _clientRttMs,
            LossPermille = _clientLossPermille,
            CurrentBitrateKbps = cs.CurrentBitrateKbps,
            CrispFrames = _lastCrispFrames,
            IsIdlePowerSave = cs.IsIdlePowerSave != 0,
            AudioEnabled = _activeAudioEnabled,
            ActiveHostScreenMode = ScreenGuard.CurrentMode,
            IsLocalInputLocked = InputBlocker.IsLocked,
            AllowTabletVirtualKeyboard = Settings.AllowTabletVirtualKeyboard
        };
        StatsUpdated?.Invoke(s);

        if (_clientConnected)
        {
            _ = SendControlJsonAsync(ControlMsgType.ServerStats, new
            {
                txFps = cs.EncodeFps,
                bitrateKbps = cs.CurrentBitrateKbps,
                encodeMs = cs.AvgEncodeMs,
                captureMs = cs.AvgCaptureMs,
                crispCount = _lastCrispFrames,
                encoderName = cs.EncoderName,
                isIdlePowerSave = cs.IsIdlePowerSave != 0,
                activeWidth = _activeWidth,
                activeHeight = _activeHeight,
                preset = _activePreset.Id,
                hostScreenMode = ScreenGuard.CurrentMode,
                tabletOnlyInput = InputBlocker.IsLocked,
                allowVirtualKeyboard = Settings.AllowTabletVirtualKeyboard
            });
        }
    }

    public static bool IsLikelyRemoteIp(IPAddress? ip, bool easyTierNoTunActive = false)
    {
        if (ip == null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return easyTierNoTunActive;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 192 && b[1] == 168) return false;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false;
            if (b[0] == 10 && b[1] != 144) return false; // 10.144.x.x often EasyTier
            return true; // 100.64.x.x (Tailscale), 10.144.x.x (EasyTier), public IP
        }
        return true; // IPv6 WAN
    }

    private void EmitLog(string msg) => LogAdded?.Invoke($"[{DateTime.Now:HH:mm:ss}] {msg}");

    public void Dispose()
    {
        StopServer();
        InputBlocker.Dispose();
        ScreenGuard.Dispose();
        ClipboardSync.Dispose();
        EasyTier.Dispose();
        Vdd.Dispose();
        _capture.Dispose();
        _audio.Dispose();
        _udp.Dispose();
        _controlWriteLock.Dispose();
    }
}
