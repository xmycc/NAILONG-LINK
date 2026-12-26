using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using NailongLink.Host.Models;

namespace NailongLink.Host.Services;

/// <summary>
/// Manages TLS 1.3 self-signed ECDSA P-256 server cert, ephemeral 6-digit pairing PIN,
/// and TOFU trusted tablet public-key fingerprint pinning.
/// </summary>
public sealed class SecurityManager
{
    private readonly string _certPath;
    private readonly string _trustedPath;
    private readonly object _lock = new();
    private List<TrustedDevice> _trusted = [];

    public X509Certificate2 ServerCertificate { get; }
    public string CertFingerprintHex { get; }
    public string ActivePin { get; private set; } = "";
    public DateTimeOffset PinExpiresAt { get; private set; } = DateTimeOffset.MinValue;

    public SecurityManager(string? customDataDir = null)
    {
        var dir = customDataDir ?? SettingsService.DataDir;
        Directory.CreateDirectory(dir);
        _certPath = Path.Combine(dir, "server.pfx");
        _trustedPath = Path.Combine(dir, "trusted_devices.json");

        ServerCertificate = LoadOrCreateServerCert(_certPath);
        CertFingerprintHex = Convert.ToHexString(ServerCertificate.GetCertHash(HashAlgorithmName.SHA256));
        LoadTrustedDevices();
        RegeneratePin();
    }

    public string RegeneratePin()
    {
        lock (_lock)
        {
            int num = RandomNumberGenerator.GetInt32(0, 1_000_000);
            ActivePin = num.ToString("D6");
            PinExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
            return ActivePin;
        }
    }

    public string GetValidPin()
    {
        lock (_lock)
        {
            if (DateTimeOffset.UtcNow >= PinExpiresAt || string.IsNullOrEmpty(ActivePin))
                return RegeneratePin();
            return ActivePin;
        }
    }

    public List<TrustedDevice> GetTrustedDevices()
    {
        lock (_lock) return _trusted.ToList();
    }

    public void RevokeDevice(string deviceId)
    {
        lock (_lock)
        {
            _trusted.RemoveAll(d => d.DeviceId == deviceId);
            SaveTrustedDevices();
        }
    }

    /// <summary>
    /// Verifies client ECDSA P-256 signature over server nonce, then checks trusted_devices.json
    /// or binds a new device if the active 6-digit pairing PIN matches.
    /// </summary>
    public (bool Ok, string Reason, bool NewlyPaired) VerifyAndAuthorize(
        string deviceId,
        string deviceName,
        string pubKeySpkiB64,
        string? pin,
        byte[] serverNonce,
        string signatureB64)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(pubKeySpkiB64) || string.IsNullOrWhiteSpace(signatureB64))
            return (false, "鉴权参数不完整", false);

        byte[] spkiBytes;
        byte[] sigBytes;
        try
        {
            spkiBytes = Convert.FromBase64String(pubKeySpkiB64);
            sigBytes = Convert.FromBase64String(signatureB64);
        }
        catch
        {
            return (false, "公钥或签名格式错误", false);
        }

        // Verify signature using client's ECDSA P-256 SPKI public key
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(spkiBytes, out _);
            bool valid = ecdsa.VerifyData(serverNonce, sigBytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            if (!valid)
            {
                // Also tolerate IEEE P1363 just in case
                valid = ecdsa.VerifyData(serverNonce, sigBytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            }
            if (!valid) return (false, "设备签名验证失败", false);
        }
        catch (Exception ex)
        {
            return (false, $"公钥验证异常: {ex.Message}", false);
        }

        var fp = Convert.ToHexString(SHA256.HashData(spkiBytes));

        lock (_lock)
        {
            var existing = _trusted.FirstOrDefault(d => d.DeviceId == deviceId);
            if (existing != null)
            {
                if (!string.Equals(existing.Fingerprint, fp, StringComparison.OrdinalIgnoreCase))
                {
                    return (false, "设备指纹不匹配（可能被篡改），请在电脑端移除后重新扫码配对", false);
                }
                existing.DeviceName = string.IsNullOrWhiteSpace(deviceName) ? existing.DeviceName : deviceName;
                existing.LastSeenAt = DateTimeOffset.UtcNow;
                SaveTrustedDevices();
                return (true, "已信任设备自动放行", false);
            }

            // New device — must present valid 6-digit PIN
            if (DateTimeOffset.UtcNow > PinExpiresAt)
                return (false, "配对码已过期，请刷新电脑端二维码后重试", false);

            if (string.IsNullOrWhiteSpace(pin) || !string.Equals(pin.Trim(), ActivePin, StringComparison.Ordinal))
                return (false, "未信任设备：配对码错误，请扫码或输入电脑端 6 位配对码", false);

            _trusted.Add(new TrustedDevice
            {
                DeviceId = deviceId,
                DeviceName = string.IsNullOrWhiteSpace(deviceName) ? "HUAWEI MatePad Pro" : deviceName,
                PubKeySpkiB64 = pubKeySpkiB64,
                Fingerprint = fp,
                PairedAt = DateTimeOffset.UtcNow,
                LastSeenAt = DateTimeOffset.UtcNow
            });
            SaveTrustedDevices();
            return (true, "配对成功并已加入信任列表", true);
        }
    }

    private void LoadTrustedDevices()
    {
        try
        {
            if (File.Exists(_trustedPath))
            {
                var json = File.ReadAllText(_trustedPath);
                _trusted = JsonSerializer.Deserialize<List<TrustedDevice>>(json) ?? [];
            }
        }
        catch { _trusted = []; }
    }

    private void SaveTrustedDevices()
    {
        try
        {
            var json = JsonSerializer.Serialize(_trusted, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_trustedPath, json);
        }
        catch { }
    }

    private static X509Certificate2 LoadOrCreateServerCert(string path)
    {
        const string pwd = "nailong-link-local-cert";
        if (File.Exists(path))
        {
            try
            {
                return X509CertificateLoader.LoadPkcs12FromFile(path, pwd, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
            }
            catch { }
        }

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=NAILONG LINK Host", ecdsa, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        var pfxBytes = cert.Export(X509ContentType.Pfx, pwd);
        File.WriteAllBytes(path, pfxBytes);
        return X509CertificateLoader.LoadPkcs12(pfxBytes, pwd, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
    }
}
