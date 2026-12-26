using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace NailongLink.Host.Services;

public sealed class EasyTierHelper : IDisposable
{
    public const string HostVirtualIpv4 = "10.144.144.1";

    private Process? _proc;

    public bool IsNoTunActive { get; private set; }

    public bool IsEasyTierRunning => (_proc != null && !_proc.HasExited) ||
                                     Process.GetProcessesByName("easytier-core").Length > 0;

    public bool IsTailscaleDetected =>
        Process.GetProcessesByName("tailscaled").Length > 0 ||
        NetworkInterface.GetAllNetworkInterfaces().Any(n =>
            n.OperationalStatus == OperationalStatus.Up &&
            n.Name.Contains("Tailscale", StringComparison.OrdinalIgnoreCase));

    public static string[] ParsePeers(string? peerSpec)
    {
        if (string.IsNullOrWhiteSpace(peerSpec)) return [];
        return peerSpec
            .Split([',', ';', '\r', '\n', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static string BuildArguments(string networkName, string networkSecret, string? peerSpec, bool noTun)
    {
        var parts = new List<string>
        {
            $"--ipv4 {HostVirtualIpv4}",
            $"--network-name \"{networkName}\"",
            $"--network-secret \"{networkSecret}\"",
            "--latency-first true",
            "--bind-device false",
            "-l tcp://0.0.0.0:11010",
            "-l udp://0.0.0.0:11010"
        };

        if (noTun)
        {
            parts.Add("--no-tun true");
            parts.Add("--use-smoltcp true");
        }
        else
        {
            parts.Add("--dev-name easytier");
        }

        foreach (var peer in ParsePeers(peerSpec))
            parts.Add($"-p \"{peer}\"");

        return string.Join(' ', parts);
    }

    public static string ResolveBundledExePath(string configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
            return configuredPath;

        var baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "easytier", "easytier-core.exe"),
            Path.Combine(baseDir, "..", "easytier", "easytier-core.exe"),
            Path.Combine(baseDir, "..", "..", "dist", "easytier", "easytier-core.exe")
        ];
        foreach (var c in candidates)
        {
            try
            {
                var full = Path.GetFullPath(c);
                if (File.Exists(full)) return full;
            }
            catch { }
        }
        return configuredPath;
    }

    public static (string NetworkName, string NetworkSecret) GenerateRandomCredentials()
    {
        const string hex = "abcdef0123456789";
        const string alphaNum = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789";
        var nameBytes = RandomNumberGenerator.GetBytes(8);
        var secretBytes = RandomNumberGenerator.GetBytes(24);
        var name = "nailong-" + new string(nameBytes.Select(b => hex[b % hex.Length]).ToArray());
        var secret = new string(secretBytes.Select(b => alphaNum[b % alphaNum.Length]).ToArray());
        return (name, secret);
    }

    public (bool Ok, string Message) StartEasyTier(string exePath, string networkName, string networkSecret, string peer, bool noTun = true)
    {
        exePath = ResolveBundledExePath(exePath);
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return (false, "未找到 easytier-core.exe，请先运行 scripts\\setup-remote.ps1 或手动指定路径。");
        if (string.IsNullOrWhiteSpace(networkName) || string.IsNullOrWhiteSpace(networkSecret))
            return (false, "请填写私有网络名称（network-name）和密钥（network-secret）。");

        StopEasyTier(killExistingAll: true);
        try
        {
            var args = BuildArguments(networkName, networkSecret, peer, noTun);
            var workDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;

            var psi = noTun
                ? new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = args,
                    WorkingDirectory = workDir,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
                : new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = args,
                    WorkingDirectory = workDir,
                    UseShellExecute = true,
                    Verb = "runas", // TUN adapter creation requires admin
                    WindowStyle = ProcessWindowStyle.Hidden
                };

            _proc = Process.Start(psi);
            IsNoTunActive = noTun;
            var modeDesc = noTun ? "免管理员无 TUN 模式（零 UAC、兼容 365VPN/Clash）" : "TUN 网卡模式（管理员）";
            var peerCount = ParsePeers(peer).Length;
            return (true, $"已启动 EasyTier P2P 组网 [{modeDesc}]，已配置 {peerCount} 个引导节点（虚拟 IP：{HostVirtualIpv4}，约 2 秒后自动刷新二维码）");
        }
        catch (Exception ex)
        {
            IsNoTunActive = false;
            return (false, $"启动 EasyTier 失败: {ex.Message}");
        }
    }

    public void StopEasyTier(bool killExistingAll = false)
    {
        try
        {
            if (_proc != null && !_proc.HasExited)
            {
                _proc.Kill(true);
                _proc.Dispose();
            }
        }
        catch { }
        _proc = null;

        if (killExistingAll)
        {
            foreach (var p in Process.GetProcessesByName("easytier-core"))
            {
                try { p.Kill(true); p.Dispose(); } catch { }
            }
            Thread.Sleep(250);
        }
        IsNoTunActive = false;
    }

    public void Dispose() => StopEasyTier();
}

public static class AutoStartService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "NAILONG LINK";

    public static bool IsEnabled()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, false);
            return k?.GetValue(ValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch { return false; }
    }

    public static void SetEnabled(bool enabled)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey, true);
            if (k == null) return;
            if (enabled)
            {
                var exe = Environment.ProcessPath ?? "";
                if (!string.IsNullOrEmpty(exe))
                    k.SetValue(ValueName, $"\"{exe}\" --minimized");
            }
            else
            {
                k.DeleteValue(ValueName, false);
            }
        }
        catch { }
    }
}
