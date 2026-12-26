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
using NailongLink.Host.Services;
using Xunit;

namespace NailongLink.Tests;

public class NailongTests
{
    [Fact]
    public void ProtocolCodec_RoundTripsControlFrame()
    {
        using var ms = new MemoryStream();
        var payload = Encoding.UTF8.GetBytes("{\"hello\":\"nailong\"}");
        ProtocolCodec.WriteFrameAsync(ms, ControlMsgType.ConfigChange, payload, CancellationToken.None).GetAwaiter().GetResult();
        ms.Position = 0;

        var frame = ProtocolCodec.ReadFrameAsync(ms, CancellationToken.None).GetAwaiter().GetResult();
        Assert.NotNull(frame);
        Assert.Equal(ControlMsgType.ConfigChange, frame.Value.Type);
        Assert.Equal(payload, frame.Value.Payload);
    }

    [Fact]
    public void ProtocolCodec_StaticCrispPayloadHasCorrectHeader()
    {
        var fakePng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 };
        var packed = ProtocolCodec.BuildStaticCrispPayload(42, 2560, 1600, fakePng);
        Assert.Equal(42u, BinaryPrimitives.ReadUInt32BigEndian(packed.AsSpan(0, 4)));
        Assert.Equal((ushort)2560, BinaryPrimitives.ReadUInt16BigEndian(packed.AsSpan(4, 2)));
        Assert.Equal((ushort)1600, BinaryPrimitives.ReadUInt16BigEndian(packed.AsSpan(6, 2)));
        Assert.Equal((uint)fakePng.Length, BinaryPrimitives.ReadUInt32BigEndian(packed.AsSpan(8, 4)));
        Assert.Equal(fakePng, packed.AsSpan(12).ToArray());
    }

    [Fact]
    public void UdpCipher_RoundTripsAndRejectsTampering()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var salt = RandomNumberGenerator.GetBytes(4);
        var plain = new byte[ProtocolCodec.UdpPlainHeaderSize + 100];
        ProtocolCodec.WriteUdpHeader(plain, UdpMediaType.Video, UdpFlags.Keyframe | UdpFlags.EndOfFrame, 0, 1, 7, 99, 123456789UL, 100);
        RandomNumberGenerator.Fill(plain.AsSpan(ProtocolCodec.UdpPlainHeaderSize));

        var dgram = UdpMediaTransport.EncryptPacketForTest(key, salt, 12345UL, plain);
        var dec = UdpMediaTransport.DecryptPacket(key, salt, dgram);
        Assert.Equal(plain, dec);

        var hdr = ProtocolCodec.ReadUdpHeader(dec);
        Assert.Equal(UdpMediaType.Video, hdr.MediaType);
        Assert.Equal(99u, hdr.FrameSeq);
        Assert.Equal(123456789UL, hdr.CaptureTimestampUs);
        Assert.True(hdr.Flags.HasFlag(UdpFlags.Keyframe));

        // Flip 1 byte in ciphertext — must throw AuthenticationTagMismatchException
        dgram[12] ^= 0xFF;
        Assert.ThrowsAny<CryptographicException>(() => UdpMediaTransport.DecryptPacket(key, salt, dgram));
    }

    [Fact]
    public void XorFec_RecoversAnySingleDroppedShardWithVaryingLengths()
    {
        var shards = new byte[][]
        {
            RandomNumberGenerator.GetBytes(1200),
            RandomNumberGenerator.GetBytes(1200),
            RandomNumberGenerator.GetBytes(1150),
            RandomNumberGenerator.GetBytes(743)
        };
        var parity = XorFec.BuildParity(shards.Select(s => (ReadOnlyMemory<byte>)s).ToList());

        for (int drop = 0; drop < shards.Length; drop++)
        {
            var received = shards.Select((s, idx) => idx == drop ? null : s).ToList();
            var recovered = XorFec.RecoverShard(received, drop, parity);
            Assert.Equal(shards[drop], recovered);
        }
    }

    [Fact]
    public void SecurityManager_TofuPairingAndUntrustedRejection()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "nailong_sec_test_" + Guid.NewGuid().ToString("N"));
        try
        {
            var sec = new SecurityManager(tmpDir);
            using var clientKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var spkiB64 = Convert.ToBase64String(clientKey.ExportSubjectPublicKeyInfo());
            var nonce = RandomNumberGenerator.GetBytes(32);
            var sigB64 = Convert.ToBase64String(clientKey.SignData(nonce, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));

            // Wrong PIN must be rejected
            var bad = sec.VerifyAndAuthorize("pad-1", "MatePad Pro", spkiB64, "000000", nonce, sigB64);
            Assert.False(bad.Ok);

            // Correct PIN pairs and persists
            var ok1 = sec.VerifyAndAuthorize("pad-1", "MatePad Pro", spkiB64, sec.ActivePin, nonce, sigB64);
            Assert.True(ok1.Ok);
            Assert.True(ok1.NewlyPaired);

            // Subsequent connect without PIN succeeds (pinned!)
            var nonce2 = RandomNumberGenerator.GetBytes(32);
            var sig2 = Convert.ToBase64String(clientKey.SignData(nonce2, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
            var ok2 = sec.VerifyAndAuthorize("pad-1", "MatePad Pro", spkiB64, null, nonce2, sig2);
            Assert.True(ok2.Ok);
            Assert.False(ok2.NewlyPaired);

            // Spoofed deviceId with different key must be rejected
            using var attackerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var atkSpki = Convert.ToBase64String(attackerKey.ExportSubjectPublicKeyInfo());
            var atkSig = Convert.ToBase64String(attackerKey.SignData(nonce2, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
            var atk = sec.VerifyAndAuthorize("pad-1", "Evil", atkSpki, sec.ActivePin, nonce2, atkSig);
            Assert.False(atk.Ok);

            // Revoke removes trust
            sec.RevokeDevice("pad-1");
            Assert.Empty(sec.GetTrustedDevices());
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void NetworkClassifier_FiltersClashTunAndDetectsOverlay()
    {
        Assert.Equal("vpn_ignored", NetworkClassifier.ClassifyIpForTest("Meta", "Mihomo Tunnel", "198.18.0.1"));
        Assert.Equal("vpn_ignored", NetworkClassifier.ClassifyIpForTest("Clash", "Wintun Userspace Tunnel", "172.19.0.1"));
        Assert.Equal("overlay", NetworkClassifier.ClassifyIpForTest("Tailscale", "Tailscale Tunnel", "100.88.12.34"));
        Assert.Equal("overlay", NetworkClassifier.ClassifyIpForTest("easytier", "EasyTier TUN", "10.144.144.1"));
        Assert.Equal("lan", NetworkClassifier.ClassifyIpForTest("WLAN", "Intel Wi-Fi 6E", "192.168.1.55"));
        Assert.Equal("ipv6", NetworkClassifier.ClassifyIpForTest("WLAN", "Intel Wi-Fi 6E", "240e:3b0:1234::1"));
    }

    [Fact]
    public void AbrController_BacksOffOnLossAndRampsOnCleanLink()
    {
        var abr = new AbrController();
        abr.Reset(15000, 4000, 25000);
        Assert.True(abr.OnFeedback(180, 45, 50, out int lowered));
        Assert.True(lowered < 15000);

        int before = lowered;
        abr.OnFeedback(25, 0, 2, out _);
        Assert.True(abr.OnFeedback(25, 0, 2, out int raised));
        Assert.True(raised > before);
    }

    [Fact]
    public void InputInjector_MapsSecondaryMonitorRectAccurately()
    {
        // Primary 1920x1080 at (0,0), virtual secondary 2560x1600 at (1920,0). Total virtual width = 4480.
        var (ax, ay) = InputInjector.MapToVirtualDesktop(0, 0, 1920, 0, 2560, 1600, 0, 0, 4480, 1600);
        Assert.InRange(ax, 28000, 28200);
        Assert.Equal(0, ay);

        var (bx, by) = InputInjector.MapToVirtualDesktop(65535, 65535, 1920, 0, 2560, 1600, 0, 0, 4480, 1600);
        Assert.Equal(65535, bx);
        Assert.Equal(65535, by);
    }

    [Fact]
    public async Task TlsAndUdpLoopback_AuthenticatesAndDeliversEncryptedVideo()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "nailong_loopback_" + Guid.NewGuid().ToString("N"));
        try
        {
            var sec = new SecurityManager(tmpDir);
            using var serverUdp = new UdpMediaTransport();
            serverUdp.Start(0);
            int udpPort = serverUdp.BoundPort;

            using var tcpListener = new TcpListener(IPAddress.Loopback, 0);
            tcpListener.Start();
            int tcpPort = ((IPEndPoint)tcpListener.LocalEndpoint).Port;

            var sessionKey = RandomNumberGenerator.GetBytes(32);
            var sessionSalt = RandomNumberGenerator.GetBytes(4);
            var sid = "test-session-1";
            serverUdp.SetSession(sid, sessionKey, sessionSalt);

            var serverTask = Task.Run(async () =>
            {
                using var tcp = await tcpListener.AcceptTcpClientAsync();
                using var ssl = new SslStream(tcp.GetStream(), false);
                await ssl.AuthenticateAsServerAsync(sec.ServerCertificate, false, SslProtocols.Tls13 | SslProtocols.Tls12, false);
                var nonce = RandomNumberGenerator.GetBytes(32);
                await ProtocolCodec.WriteJsonAsync(ssl, ControlMsgType.ServerChallenge, new { nonceB64 = Convert.ToBase64String(nonce) }, CancellationToken.None);
                var hello = await ProtocolCodec.ReadFrameAsync(ssl, CancellationToken.None);
                using var doc = JsonDocument.Parse(hello!.Value.Payload);
                var r = doc.RootElement;
                var auth = sec.VerifyAndAuthorize(
                    r.GetProperty("deviceId").GetString()!,
                    "TestPad",
                    r.GetProperty("pubKeySpkiB64").GetString()!,
                    r.GetProperty("pin").GetString(),
                    nonce,
                    r.GetProperty("signatureB64").GetString()!);
                Assert.True(auth.Ok);
                await ProtocolCodec.WriteJsonAsync(ssl, ControlMsgType.AuthResult, new
                {
                    ok = true,
                    sessionId = sid,
                    udpPort,
                    udpKeyB64 = Convert.ToBase64String(sessionKey),
                    udpSaltB64 = Convert.ToBase64String(sessionSalt)
                }, CancellationToken.None);
            });

            using var clientTcp = new TcpClient();
            await clientTcp.ConnectAsync(IPAddress.Loopback, tcpPort);
            using var clientSsl = new SslStream(clientTcp.GetStream(), false, (_, cert, _, _) =>
            {
                var fp = Convert.ToHexString(SHA256.HashData(cert!.GetRawCertData()));
                return string.Equals(fp, sec.CertFingerprintHex, StringComparison.OrdinalIgnoreCase);
            });
            await clientSsl.AuthenticateAsClientAsync("NAILONG LINK Host");

            var ch = await ProtocolCodec.ReadFrameAsync(clientSsl, CancellationToken.None);
            using var chDoc = JsonDocument.Parse(ch!.Value.Payload);
            var nonceBytes = Convert.FromBase64String(chDoc.RootElement.GetProperty("nonceB64").GetString()!);

            using var clientKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var sig = clientKey.SignData(nonceBytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            await ProtocolCodec.WriteJsonAsync(clientSsl, ControlMsgType.HelloAuth, new
            {
                deviceId = "loopback-pad",
                deviceName = "TestPad",
                pubKeySpkiB64 = Convert.ToBase64String(clientKey.ExportSubjectPublicKeyInfo()),
                pin = sec.ActivePin,
                signatureB64 = Convert.ToBase64String(sig)
            }, CancellationToken.None);

            var resFrame = await ProtocolCodec.ReadFrameAsync(clientSsl, CancellationToken.None);
            using var resDoc = JsonDocument.Parse(resFrame!.Value.Payload);
            Assert.True(resDoc.RootElement.GetProperty("ok").GetBoolean());
            await serverTask;

            // Now test UDP encrypted keepalive punch + encrypted video frame delivery
            using var clientUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var keepPlain = new byte[ProtocolCodec.UdpPlainHeaderSize + Encoding.UTF8.GetByteCount(sid)];
            ProtocolCodec.WriteUdpHeader(keepPlain, UdpMediaType.KeepalivePunch, UdpFlags.None, 0, 1, 0, 0, 1UL, (uint)sid.Length);
            Encoding.UTF8.GetBytes(sid).CopyTo(keepPlain, ProtocolCodec.UdpPlainHeaderSize);
            var keepDgram = UdpMediaTransport.EncryptPacketForTest(sessionKey, sessionSalt, 1, keepPlain);
            await clientUdp.SendAsync(keepDgram, new IPEndPoint(IPAddress.Loopback, udpPort));

            for (int i = 0; i < 20 && !serverUdp.HasClientEndpoint; i++) await Task.Delay(25);
            Assert.True(serverUdp.HasClientEndpoint);

            var sampleVideo = RandomNumberGenerator.GetBytes(3000);
            serverUdp.FecEnabled = true;
            serverUdp.SendVideoFrame(sampleVideo, 10, 555555UL, true, 0);

            clientUdp.Client.ReceiveTimeout = 2000;
            var rx = await clientUdp.ReceiveAsync();
            var rxPlain = UdpMediaTransport.DecryptPacket(sessionKey, sessionSalt, rx.Buffer);
            var hdr = ProtocolCodec.ReadUdpHeader(rxPlain);
            Assert.Equal(UdpMediaType.Video, hdr.MediaType);
            Assert.Equal(10u, hdr.FrameSeq);
            Assert.True(hdr.Flags.HasFlag(UdpFlags.Keyframe));
            Assert.True(hdr.Flags.HasFlag(UdpFlags.FecEnabled));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void LocalInputBlocker_AllowsTabletMagicBlocksPhysicalAndTriggersEmergencyUnlock()
    {
        // Unlocked: allow everything
        Assert.False(LocalInputBlockerService.ShouldBlockMouse(false, 0));
        Assert.Equal((false, false), LocalInputBlockerService.EvaluateKey(false, 0, 0x41, true, false, false, false));

        // Locked: block physical mouse & keys
        Assert.True(LocalInputBlockerService.ShouldBlockMouse(true, 0));
        Assert.Equal((true, false), LocalInputBlockerService.EvaluateKey(true, 0, 0x41, true, false, false, false));

        // Locked: ALWAYS allow tablet-injected events tagged with TabletInputMagic
        Assert.False(LocalInputBlockerService.ShouldBlockMouse(true, InputInjector.TabletInputMagic));
        Assert.Equal((false, false), LocalInputBlockerService.EvaluateKey(true, InputInjector.TabletInputMagic, 0x41, true, false, false, false));

        // Locked: Ctrl + Alt + Shift + U triggers emergency unlock!
        Assert.Equal((true, true), LocalInputBlockerService.EvaluateKey(true, 0, LocalInputBlockerService.EmergencyUnlockVk, true, true, true, true));
        // Without Shift, must NOT trigger emergency unlock
        Assert.Equal((true, false), LocalInputBlockerService.EvaluateKey(true, 0, LocalInputBlockerService.EmergencyUnlockVk, true, true, true, false));
    }

    [Fact]
    public void HostScreenGuard_SelectsCorrectTargetsForVirtualVsMirror()
    {
        string[] screens = [@"\\.\DISPLAY1", @"\\.\DISPLAY2"];

        // Virtual display mode: overlay only physical DISPLAY1, never virtual DISPLAY2
        var vddTargets = HostScreenGuardService.SelectOverlayTargetDeviceNames(screens, @"\\.\DISPLAY2", isVirtualDisplay: true);
        Assert.Equal([@"\\.\DISPLAY1"], vddTargets);

        // Mirror mode: overlay all monitors (WDA_EXCLUDEFROMCAPTURE hides it from DXGI!)
        var mirrorTargets = HostScreenGuardService.SelectOverlayTargetDeviceNames(screens, @"\\.\DISPLAY1", isVirtualDisplay: false);
        Assert.Equal(2, mirrorTargets.Count);

        // Mode normalization
        Assert.Equal("turn_off", HostScreenGuardService.NormalizeMode("TURN_OFF"));
        Assert.Equal("screensaver", HostScreenGuardService.NormalizeMode("screensaver"));
        Assert.Equal("none", HostScreenGuardService.NormalizeMode("invalid"));
    }

    [Fact]
    public void AppSettings_PersistsNewControlPolicyFields()
    {
        var original = new AppSettings
        {
            HostScreenActionOnConnect = "screensaver",
            TabletOnlyInputOnConnect = true,
            AllowTabletVirtualKeyboard = false
        };
        var json = JsonSerializer.Serialize(original);
        var loaded = JsonSerializer.Deserialize<AppSettings>(json);
        Assert.NotNull(loaded);
        Assert.Equal("screensaver", loaded!.HostScreenActionOnConnect);
        Assert.True(loaded.TabletOnlyInputOnConnect);
        Assert.False(loaded.AllowTabletVirtualKeyboard);
    }

    [Fact]
    public void InputInjector_RespectsAllowKeyboardInputFlag()
    {
        var inj = new InputInjector { AllowKeyboardInput = false };
        Assert.False(inj.AllowKeyboardInput);
        // Should cleanly no-op without throwing when keyboard input is disallowed
        inj.HandleBinaryEvent([4, 0, 0x41, 0, 2]);
        inj.HandleBinaryEvent([5, 0, 2, (byte)'h', (byte)'i']);
    }

    [Fact]
    public void DisplayConfigStructs_HaveExactWin32SizesAndShiftOrigin()
    {
        // Exact x64/x86 Win32 ABI sizes from Windows SDK wingdi.h
        Assert.Equal(72, HostScreenGuardService.DisplayConfigPathInfoSize);
        Assert.Equal(64, HostScreenGuardService.DisplayConfigModeInfoSize);

        // Shifting secondary virtual monitor at (2560, 0) -> (0, 0) must preserve width/height/pixelFormat
        var mode = HostScreenGuardService.CreateSourceModeForTest(2560, 1600, 4, 2560, -120);
        HostScreenGuardService.ShiftSourceModeToOrigin(ref mode);
        var fields = HostScreenGuardService.ReadSourceModeFields(mode);
        Assert.Equal(2560u, fields.Width);
        Assert.Equal(1600u, fields.Height);
        Assert.Equal(4u, fields.PixelFormat);
        Assert.Equal(0, fields.PosX);
        Assert.Equal(0, fields.PosY);
    }

    [Fact]
    public void LocalInputBlocker_StartStopLifecycleDoesNotHangOrLeak()
    {
        using var blocker = new LocalInputBlockerService();
        var res = blocker.EnableLock();
        // Either succeeds (interactive desktop) or cleanly reports Win32 error (headless sandbox), never hangs!
        if (res.Ok)
        {
            Assert.True(blocker.IsLocked);
        }
        else
        {
            Assert.False(blocker.IsLocked);
            Assert.Contains("失败", res.Message);
        }
        blocker.DisableLock();
        Assert.False(blocker.IsLocked);
    }

    [Fact]
    public void EasyTierHelper_GeneratesValidCredentialsAndResolvesMissingPath()
    {
        var (name1, sec1) = EasyTierHelper.GenerateRandomCredentials();
        var (name2, sec2) = EasyTierHelper.GenerateRandomCredentials();
        Assert.StartsWith("nailong-", name1);
        Assert.Equal(16, name1.Length);
        Assert.Equal(24, sec1.Length);
        Assert.NotEqual(name1, name2);
        Assert.NotEqual(sec1, sec2);

        // Non-existent path returns gracefully without throwing
        var resolved = EasyTierHelper.ResolveBundledExePath(@"C:\definitely\missing\easytier-core.exe");
        Assert.False(string.IsNullOrEmpty(resolved));
    }

    [Fact]
    public void EasyTierHelper_ParsesMultiplePeersAndBuildsNoTunArguments()
    {
        var peers = EasyTierHelper.ParsePeers("tcp://a:11010, tcp://b:11010;tcp://a:11010\ntcp://c:11010");
        Assert.Equal(["tcp://a:11010", "tcp://b:11010", "tcp://c:11010"], peers);

        var noTunArgs = EasyTierHelper.BuildArguments("net1", "sec1", "tcp://a:11010,tcp://b:11010", noTun: true);
        Assert.Contains("--no-tun true", noTunArgs);
        Assert.Contains("--use-smoltcp true", noTunArgs);
        Assert.Contains("--bind-device false", noTunArgs);
        Assert.Contains("-l tcp://0.0.0.0:11010", noTunArgs);
        Assert.Contains("-l udp://0.0.0.0:11010", noTunArgs);
        Assert.Contains("-p \"tcp://a:11010\"", noTunArgs);
        Assert.Contains("-p \"tcp://b:11010\"", noTunArgs);

        var tunArgs = EasyTierHelper.BuildArguments("net1", "sec1", "tcp://a:11010", noTun: false);
        Assert.Contains("--dev-name easytier", tunArgs);
        Assert.DoesNotContain("--no-tun true", tunArgs);
    }

    [Fact]
    public void HostController_ClassifiesLoopbackAsRemoteOnlyWhenNoTunActive()
    {
        Assert.True(HostController.IsLikelyRemoteIp(IPAddress.Loopback, easyTierNoTunActive: true));
        Assert.False(HostController.IsLikelyRemoteIp(IPAddress.Loopback, easyTierNoTunActive: false));
        Assert.False(HostController.IsLikelyRemoteIp(IPAddress.Parse("192.168.28.5"), easyTierNoTunActive: true));
        Assert.True(HostController.IsLikelyRemoteIp(IPAddress.Parse("10.144.144.2"), easyTierNoTunActive: false));
    }

    [Fact]
    public void NetworkClassifier_Filters365VpnAdapter()
    {
        Assert.Equal("vpn_ignored", NetworkClassifier.ClassifyIpForTest("365VPN", "365VPN Tunnel", "198.18.0.1"));
    }
}
