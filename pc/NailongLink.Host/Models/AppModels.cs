using System.Text.Json.Serialization;

namespace NailongLink.Host.Models;

public enum StreamPresetId
{
    Code,
    Video,
    Game,
    Remote
}

public sealed record StreamPreset(
    string Id,
    string DisplayName,
    int LanBitrateKbps,
    int RemoteBitrateKbps,
    bool CrispStaticEnabled,
    int CrispDelayMs,
    bool PowerSaveEnabled,
    int PowerSaveDelayMs,
    bool FecEnabled,
    int KeyframeIntervalMs)
{
    public static readonly StreamPreset Code = new("code", "代码文字", 45000, 18000, true, 150, true, 300, false, 0);
    public static readonly StreamPreset Video = new("video", "影音同步", 35000, 16000, false, 150, true, 400, false, 0);
    public static readonly StreamPreset Game = new("game", "游戏极速", 50000, 20000, false, 150, false, 300, false, 0);
    public static readonly StreamPreset Remote = new("remote", "远程省流", 22000, 12000, true, 250, true, 300, true, 2000);

    public static StreamPreset FromId(string? id) => id?.ToLowerInvariant() switch
    {
        "video" => Video,
        "game" => Game,
        "remote" => Remote,
        _ => Code
    };

    public static readonly StreamPreset[] All = [Code, Video, Game, Remote];
}

public sealed record ResolutionOption(int Width, int Height, int Fps = 60)
{
    public string Label => $"{Width}×{Height}@{Fps}";
    public static readonly ResolutionOption[] Presets =
    [
        new(2560, 1600, 60),
        new(1920, 1200, 60),
        new(1600, 1000, 60),
        new(1280, 800, 60)
    ];
}

public sealed class AppSettings
{
    public int ControlPort { get; set; } = 24800;
    public int MediaPort { get; set; } = 24801;
    public int DefaultWidth { get; set; } = 2560;
    public int DefaultHeight { get; set; } = 1600;
    public int DefaultFps { get; set; } = 60;
    public string DefaultPreset { get; set; } = "code";
    public string PreferredCodec { get; set; } = "hevc";
    public bool AudioEnabled { get; set; } = true;
    public bool ClipboardSyncEnabled { get; set; } = true;
    public bool AutoStartWithWindows { get; set; } = false;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool UseVirtualDisplay { get; set; } = true;
    public string ManualDisplayDevice { get; set; } = "";
    public string HostScreenActionOnConnect { get; set; } = "none"; // none | turn_off | screensaver
    public bool TabletOnlyInputOnConnect { get; set; } = false;
    public bool AllowTabletVirtualKeyboard { get; set; } = true;
    public string EasyTierNetworkName { get; set; } = "";
    public string EasyTierNetworkSecret { get; set; } = "";
    public string EasyTierPeer { get; set; } = "tcp://et1.fuis.top:11010,tcp://easytier.weiai.org.cn:11010,tcp://183.230.36.171:11010";
    public string EasyTierExePath { get; set; } = "";
    public bool EasyTierAutoStart { get; set; } = false;
    public bool EasyTierNoTun { get; set; } = true;
}

public sealed class TrustedDevice
{
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string PubKeySpkiB64 { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public DateTimeOffset PairedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSeenAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class NetworkEndpointInfo
{
    [JsonPropertyName("type")] public string Type { get; set; } = "lan"; // lan, overlay, ipv6, vpn_ignored
    [JsonPropertyName("host")] public string Host { get; set; } = "";
    [JsonIgnore] public string InterfaceName { get; set; } = "";
    [JsonIgnore] public string Description { get; set; } = "";
    [JsonIgnore] public string Badge => Type switch
    {
        "lan" => "物理局域网",
        "overlay" => "P2P 组网",
        "ipv6" => "公网 IPv6",
        "vpn_ignored" => "已过滤 VPN/TUN",
        _ => Type
    };
}

public sealed class PairingQrPayload
{
    [JsonPropertyName("v")] public int Version { get; set; } = 1;
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("fp")] public string CertFingerprint { get; set; } = "";
    [JsonPropertyName("pin")] public string Pin { get; set; } = "";
    [JsonPropertyName("port")] public int Port { get; set; } = 24800;
    [JsonPropertyName("udp")] public int UdpPort { get; set; } = 24801;
    [JsonPropertyName("endpoints")] public List<NetworkEndpointInfo> Endpoints { get; set; } = [];
}

public sealed class LiveStreamStats
{
    public bool IsRunning { get; set; }
    public bool IsClientConnected { get; set; }
    public string ConnectedDeviceName { get; set; } = "";
    public string ConnectedEndpoint { get; set; } = "";
    public string ActiveDisplayName { get; set; } = "";
    public string EncoderName { get; set; } = "未启动";
    public string ActivePreset { get; set; } = "code";
    public int ActiveWidth { get; set; } = 2560;
    public int ActiveHeight { get; set; } = 1600;
    public double CaptureFps { get; set; }
    public double EncodeFps { get; set; }
    public double ClientRxFps { get; set; }
    public double AvgEncodeMs { get; set; }
    public double ClientDecodeMs { get; set; }
    public double RttMs { get; set; }
    public double LossPermille { get; set; }
    public uint CurrentBitrateKbps { get; set; }
    public ulong CrispFrames { get; set; }
    public bool IsIdlePowerSave { get; set; }
    public bool AudioEnabled { get; set; }
    public string ActiveHostScreenMode { get; set; } = "none";
    public bool IsLocalInputLocked { get; set; }
    public bool AllowTabletVirtualKeyboard { get; set; } = true;
}
