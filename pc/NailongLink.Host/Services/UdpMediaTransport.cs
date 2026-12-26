using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace NailongLink.Host.Services;

/// <summary>
/// Dual-stack [::] UDP media transport with AES-256-GCM per-packet encryption,
/// video fragmentation, optional XOR FEC parity emission, NAT keepalive learning, and NACK parsing.
/// </summary>
public sealed class UdpMediaTransport : IDisposable
{
    private Socket? _socket;
    private CancellationTokenSource? _cts;
    private Task? _recvTask;
    private readonly object _cryptoLock = new();

    private byte[]? _key;
    private byte[]? _salt;
    private AesGcm? _aes;
    private ulong _sendCounter;
    private string _sessionId = "";
    private ushort _nextGroupId;

    private IPEndPoint? _remoteEndpoint;
    private readonly object _epLock = new();

    public bool HasClientEndpoint { get { lock (_epLock) return _remoteEndpoint != null; } }
    public IPEndPoint? ClientEndpoint { get { lock (_epLock) return _remoteEndpoint; } }
    public long BytesSent { get; private set; }
    public long PacketsSent { get; private set; }
    public bool FecEnabled { get; set; }
    public int MaxPayloadSize { get; set; } = 1350; // ~1400B LAN, 1180B remote

    public event Action<IPEndPoint>? ClientEndpointLearned;
    public event Action<uint, ushort>? NackReceived;

    public void Start(int port)
    {
        Stop();
        _socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp)
        {
            DualMode = true,
            SendBufferSize = 4 * 1024 * 1024,
            ReceiveBufferSize = 1 * 1024 * 1024
        };
        // Ignore ICMP Port Unreachable reset on Windows UDP sockets
        try { _socket.IOControl(-1744830452 /*SIO_UDP_CONNRESET*/, [0, 0, 0, 0], null); } catch { }
        _socket.Bind(new IPEndPoint(IPAddress.IPv6Any, port));

        _cts = new CancellationTokenSource();
        _recvTask = Task.Run(() => ReceiveLoop(_cts.Token));
    }

    public int BoundPort => (_socket?.LocalEndPoint as IPEndPoint)?.Port ?? 0;

    public void SetSession(string sessionId, byte[] udpKey32, byte[] udpSalt4)
    {
        lock (_cryptoLock)
        {
            _aes?.Dispose();
            _sessionId = sessionId;
            _key = (byte[])udpKey32.Clone();
            _salt = (byte[])udpSalt4.Clone();
            _aes = new AesGcm(_key, 16);
            _sendCounter = 1;
            BytesSent = 0;
            PacketsSent = 0;
        }
        lock (_epLock) { _remoteEndpoint = null; }
    }

    public void ClearSession()
    {
        lock (_cryptoLock)
        {
            _aes?.Dispose();
            _aes = null;
            _key = null;
            _salt = null;
            _sessionId = "";
        }
        lock (_epLock) { _remoteEndpoint = null; }
    }

    public void SendVideoFrame(byte[] data, uint frameSeq, ulong captureTimestampUs, bool isKeyframe, int codec)
    {
        var ep = ClientEndpoint;
        if (ep == null || _socket == null || data.Length == 0) return;

        int maxFrag = Math.Clamp(MaxPayloadSize, 900, 1400);
        int totalFrags = (data.Length + maxFrag - 1) / maxFrag;
        if (totalFrags > ushort.MaxValue) return;

        var baseFlags = UdpFlags.None;
        if (isKeyframe) baseFlags |= UdpFlags.Keyframe;
        if (codec == 1) baseFlags |= UdpFlags.CodecH264;
        if (FecEnabled) baseFlags |= UdpFlags.FecEnabled;

        int fecGroupSize = isKeyframe ? 4 : 6;
        var groupShards = FecEnabled ? new List<ReadOnlyMemory<byte>>(fecGroupSize) : null;
        ushort groupId = 0;
        ushort groupStart = 0;

        for (int i = 0; i < totalFrags; i++)
        {
            int offset = i * maxFrag;
            int len = Math.Min(maxFrag, data.Length - offset);
            var flags = baseFlags;
            if (i == totalFrags - 1) flags |= UdpFlags.EndOfFrame;

            if (FecEnabled && groupShards != null)
            {
                if (groupShards.Count == 0)
                {
                    groupStart = (ushort)i;
                    groupId = unchecked(++_nextGroupId);
                }
                groupShards.Add(data.AsMemory(offset, len));
            }

            SendPacket(ep, UdpMediaType.Video, flags, (ushort)i, (ushort)totalFrags, groupId,
                frameSeq, captureTimestampUs, data.AsSpan(offset, len));

            if (FecEnabled && groupShards != null && (groupShards.Count == fecGroupSize || i == totalFrags - 1))
            {
                var parity = XorFec.BuildParity(groupShards);
                SendPacket(ep, UdpMediaType.VideoFecParity, flags, groupStart, (ushort)groupShards.Count, groupId,
                    frameSeq, captureTimestampUs, parity);
                groupShards.Clear();
            }
        }
    }

    public void SendAudioFrame(ReadOnlySpan<byte> opusBytes, uint frameSeq, ulong captureTimestampUs)
    {
        var ep = ClientEndpoint;
        if (ep == null || _socket == null || opusBytes.IsEmpty) return;
        SendPacket(ep, UdpMediaType.AudioOpus, UdpFlags.EndOfFrame, 0, 1, 0, frameSeq, captureTimestampUs, opusBytes);
    }

    public void SendKeepalive(IPEndPoint target, string sessionId)
    {
        if (_socket == null) return;
        var payload = Encoding.UTF8.GetBytes(sessionId);
        SendPacket(target, UdpMediaType.KeepalivePunch, UdpFlags.None, 0, 1, 0, 0, NativeCaptureEngine.NowUs(), payload);
    }

    private void SendPacket(
        IPEndPoint ep,
        UdpMediaType type,
        UdpFlags flags,
        ushort fragIndex,
        ushort fragCount,
        ushort groupId,
        uint frameSeq,
        ulong captureTimestampUs,
        ReadOnlySpan<byte> payload)
    {
        byte[] datagram;
        lock (_cryptoLock)
        {
            if (_aes == null || _salt == null) return;
            ulong counter = _sendCounter++;

            int plainLen = ProtocolCodec.UdpPlainHeaderSize + payload.Length;
            var plain = new byte[plainLen];
            ProtocolCodec.WriteUdpHeader(plain, type, flags, fragIndex, fragCount, groupId, frameSeq, captureTimestampUs, (uint)payload.Length);
            payload.CopyTo(plain.AsSpan(ProtocolCodec.UdpPlainHeaderSize));

            // Layout: [8-byte BE counter][ciphertext (plainLen)][16-byte GCM tag]
            datagram = new byte[8 + plainLen + 16];
            BinaryPrimitives.WriteUInt64BigEndian(datagram.AsSpan(0, 8), counter);

            Span<byte> nonce = stackalloc byte[12];
            _salt.CopyTo(nonce.Slice(0, 4));
            datagram.AsSpan(0, 8).CopyTo(nonce.Slice(4, 8));

            _aes.Encrypt(
                nonce,
                plain,
                datagram.AsSpan(8, plainLen),
                datagram.AsSpan(8 + plainLen, 16),
                datagram.AsSpan(0, 8));
        }

        try
        {
            _socket?.SendTo(datagram, ep);
            BytesSent += datagram.Length;
            PacketsSent++;
        }
        catch { }
    }

    public static byte[] EncryptPacketForTest(byte[] key32, byte[] salt4, ulong counter, ReadOnlySpan<byte> plain)
    {
        using var aes = new AesGcm(key32, 16);
        var datagram = new byte[8 + plain.Length + 16];
        BinaryPrimitives.WriteUInt64BigEndian(datagram.AsSpan(0, 8), counter);
        Span<byte> nonce = stackalloc byte[12];
        salt4.CopyTo(nonce.Slice(0, 4));
        datagram.AsSpan(0, 8).CopyTo(nonce.Slice(4, 8));
        aes.Encrypt(nonce, plain, datagram.AsSpan(8, plain.Length), datagram.AsSpan(8 + plain.Length, 16), datagram.AsSpan(0, 8));
        return datagram;
    }

    public static byte[] DecryptPacket(byte[] key32, byte[] salt4, ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length < 8 + ProtocolCodec.UdpPlainHeaderSize + 16)
            throw new CryptographicException("UDP datagram too short.");
        using var aes = new AesGcm(key32, 16);
        Span<byte> nonce = stackalloc byte[12];
        salt4.CopyTo(nonce.Slice(0, 4));
        datagram.Slice(0, 8).CopyTo(nonce.Slice(4, 8));
        int cipherLen = datagram.Length - 8 - 16;
        var plain = new byte[cipherLen];
        aes.Decrypt(nonce, datagram.Slice(8, cipherLen), datagram.Slice(8 + cipherLen, 16), plain, datagram.Slice(0, 8));
        return plain;
    }

    private async Task ReceiveLoop(CancellationToken ct)
    {
        var buf = new byte[4096];
        var nonce = new byte[12];
        while (!ct.IsCancellationRequested && _socket != null)
        {
            try
            {
                var res = await _socket.ReceiveFromAsync(buf, SocketFlags.None, new IPEndPoint(IPAddress.IPv6Any, 0), ct).ConfigureAwait(false);
                if (res.ReceivedBytes < 8 + ProtocolCodec.UdpPlainHeaderSize + 16) continue;

                byte[]? plain = null;
                string expectedSession;
                lock (_cryptoLock)
                {
                    if (_aes == null || _salt == null) continue;
                    expectedSession = _sessionId;
                    try
                    {
                        _salt.CopyTo(nonce.AsSpan(0, 4));
                        buf.AsSpan(0, 8).CopyTo(nonce.AsSpan(4, 8));
                        int cipherLen = res.ReceivedBytes - 8 - 16;
                        plain = new byte[cipherLen];
                        _aes.Decrypt(nonce, buf.AsSpan(8, cipherLen), buf.AsSpan(8 + cipherLen, 16), plain, buf.AsSpan(0, 8));
                    }
                    catch
                    {
                        continue; // Drop unauthenticated/tampered packet
                    }
                }

                var hdr = ProtocolCodec.ReadUdpHeader(plain);
                var payloadSpan = plain.AsSpan(ProtocolCodec.UdpPlainHeaderSize, Math.Min((int)hdr.PayloadLen, plain.Length - ProtocolCodec.UdpPlainHeaderSize));

                if (hdr.MediaType == UdpMediaType.KeepalivePunch)
                {
                    var sid = Encoding.UTF8.GetString(payloadSpan);
                    if (!string.IsNullOrEmpty(expectedSession) && sid == expectedSession && res.RemoteEndPoint is IPEndPoint ipe)
                    {
                        bool changed = false;
                        lock (_epLock)
                        {
                            if (_remoteEndpoint == null || !_remoteEndpoint.Equals(ipe))
                            {
                                _remoteEndpoint = ipe;
                                changed = true;
                            }
                        }
                        if (changed) ClientEndpointLearned?.Invoke(ipe);
                    }
                }
                else if (hdr.MediaType == UdpMediaType.Nack && payloadSpan.Length >= 6)
                {
                    uint frameSeq = BinaryPrimitives.ReadUInt32BigEndian(payloadSpan.Slice(0, 4));
                    ushort fragIdx = BinaryPrimitives.ReadUInt16BigEndian(payloadSpan.Slice(4, 2));
                    NackReceived?.Invoke(frameSeq, fragIdx);
                }
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    public void Stop()
    {
        _cts?.Cancel();
        try { _socket?.Close(); } catch { }
        try { _socket?.Dispose(); } catch { }
        _socket = null;
        try { _recvTask?.Wait(500); } catch { }
        _cts?.Dispose();
        _cts = null;
        ClearSession();
    }

    public void Dispose() => Stop();
}
