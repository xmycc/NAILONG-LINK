using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using NailongLink.Host.Models;

namespace NailongLink.Host.Services;

/// <summary>
/// Classifies network interfaces to cleanly bypass Clash / Mihomo / v2rayN TUN virtual adapters
/// and expose accurate Physical LAN, EasyTier/Tailscale Overlay, and public IPv6 endpoints.
/// </summary>
public static class NetworkClassifier
{
    private static readonly string[] VpnKeywords =
    [
        "clash", "mihomo", "meta", "sing-box", "singbox", "v2ray", "xray", "365vpn",
        "wintun", "utun", "tun", "tap-windows", "wireguard", "openvpn", "nekoray", "flclash", "verge"
    ];

    private static readonly string[] OverlayKeywords =
    [
        "easytier", "tailscale", "zerotier"
    ];

    public static List<NetworkEndpointInfo> DiscoverEndpoints(bool includeIgnoredVpn = false)
    {
        var results = new List<NetworkEndpointInfo>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback) continue;

                var combined = $"{ni.Name} {ni.Description}".ToLowerInvariant();
                var props = ni.GetIPProperties();
                bool isOverlay = IsOverlayAdapter(combined, props);
                bool isVpnTun = !isOverlay && IsVpnTunAdapter(combined);

                foreach (var ua in props.UnicastAddresses)
                {
                    var ip = ua.Address;
                    if (IPAddress.IsLoopback(ip)) continue;

                    if (ip.AddressFamily == AddressFamily.InterNetwork)
                    {
                        var bytes = ip.GetAddressBytes();
                        // Skip APIPA 169.254.x.x
                        if (bytes[0] == 169 && bytes[1] == 254) continue;

                        // Fake-IP range used by Clash/Mihomo TUN (198.18.0.0/15)
                        bool isFakeIp = (bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19));
                        // CGNAT 100.64.0.0/10 commonly used by Tailscale
                        bool isTailscaleCgnat = (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127);

                        string type;
                        if (isOverlay || isTailscaleCgnat) type = "overlay";
                        else if (isVpnTun || isFakeIp) type = "vpn_ignored";
                        else if (IsPrivateIpv4(bytes)) type = "lan";
                        else type = "lan";

                        if (type == "vpn_ignored" && !includeIgnoredVpn) continue;
                        results.Add(new NetworkEndpointInfo
                        {
                            Type = type,
                            Host = ip.ToString(),
                            InterfaceName = ni.Name,
                            Description = ni.Description
                        });
                    }
                    else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
                    {
                        if (ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || ip.IsIPv6SiteLocal) continue;
                        // Skip ULA fd00::/8 unless it's an overlay adapter
                        var b = ip.GetAddressBytes();
                        bool isUla = (b[0] & 0xFE) == 0xFC;
                        if (isUla && !isOverlay) continue;
                        if (isVpnTun && !includeIgnoredVpn) continue;

                        results.Add(new NetworkEndpointInfo
                        {
                            Type = isOverlay ? "overlay" : (isVpnTun ? "vpn_ignored" : "ipv6"),
                            Host = ip.ToString(),
                            InterfaceName = ni.Name,
                            Description = ni.Description
                        });
                    }
                }
            }
        }
        catch { }

        return results
            .OrderBy(e => e.Type switch { "lan" => 0, "overlay" => 1, "ipv6" => 2, _ => 3 })
            .ThenBy(e => e.Host)
            .ToList();
    }

    public static string ClassifyIpForTest(string interfaceName, string description, string ipString)
    {
        var combined = $"{interfaceName} {description}".ToLowerInvariant();
        if (OverlayKeywords.Any(k => combined.Contains(k))) return "overlay";
        if (IPAddress.TryParse(ipString, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return "overlay";
            if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return "vpn_ignored";
        }
        if (VpnKeywords.Any(k => combined.Contains(k))) return "vpn_ignored";
        if (IPAddress.TryParse(ipString, out var ip2) && ip2.AddressFamily == AddressFamily.InterNetworkV6) return "ipv6";
        return "lan";
    }

    public static string GenerateClashTunBypassYaml(int controlPort = 24800, int mediaPort = 24801)
    {
        return $$"""
# Clash / Mihomo TUN 分流规则（复制到你的覆写配置或规则顶部）
# 1) 在 tun: 配置段中加入局域网网段排除，防止回包被 TUN 网卡劫持：
tun:
  route-exclude-address:
    - 192.168.0.0/16
    - 10.0.0.0/8
    - 172.16.0.0/12
    - 100.64.0.0/10   # Tailscale / P2P 组网
    - 10.144.144.0/24 # EasyTier 常用网段

# 2) 在 rules: 顶部添加直连规则：
rules:
  - PROCESS-NAME,NailongLink.Host.exe,DIRECT
  - PROCESS-NAME,easytier-core.exe,DIRECT
  - DST-PORT,{{controlPort}},DIRECT
  - DST-PORT,{{mediaPort}},DIRECT
""";
    }

    private static bool IsOverlayAdapter(string combined, IPInterfaceProperties props)
    {
        if (OverlayKeywords.Any(k => combined.Contains(k))) return true;
        foreach (var ua in props.UnicastAddresses)
        {
            if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = ua.Address.GetAddressBytes();
                if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true;
            }
        }
        return false;
    }

    private static bool IsVpnTunAdapter(string combined) => VpnKeywords.Any(k => combined.Contains(k));

    private static bool IsPrivateIpv4(byte[] b)
    {
        if (b[0] == 10) return true;
        if (b[0] == 192 && b[1] == 168) return true;
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
        return false;
    }
}
