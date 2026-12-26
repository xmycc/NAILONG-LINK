using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;

namespace NailongLink.Host.Services;

public enum ControlMsgType : byte
{
    ServerChallenge = 0x00,
    HelloAuth = 0x01,
    AuthResult = 0x02,
    ConfigChange = 0x10,
    KeyframeReq = 0x11,
    Ping = 0x12,
    Pong = 0x13,
    InputEvent = 0x20,
    ClipboardSync = 0x21,
    StaticCrispFrame = 0x30,
    StatsFeedback = 0x40,
    ServerStats = 0x41,
    Disconnect = 0x50
}

public enum UdpMediaType : byte
{
    Video = 1,
    AudioOpus = 2,
    VideoFecParity = 3,
    KeepalivePunch = 4,
    Nack = 5
}

[Flags]
public enum UdpFlags : byte
{
    None = 0,
    Keyframe = 1 << 0,
    CodecH264 = 1 << 1,
    EndOfFrame = 1 << 2,
    FecEnabled = 1 << 3
}

public static class ProtocolCodec
{
    public const int MaxControlPayload = 16 * 1024 * 1024;
    public const int UdpPlainHeaderSize = 24;

    public static async Task WriteFrameAsync(Stream stream, ControlMsgType type, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var header = new byte[5];
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0, 4), (uint)payload.Length);
        header[4] = (byte)type;
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        if (!payload.IsEmpty)
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static Task WriteJsonAsync<T>(Stream stream, ControlMsgType type, T obj, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(obj);
        return WriteFrameAsync(stream, type, bytes, ct);
    }

    public static async Task<(ControlMsgType Type, byte[] Payload)?> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[5];
        if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false))
            return null;

        uint len = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
        if (len > MaxControlPayload)
            throw new InvalidDataException($"Control frame payload too large: {len}");

        var type = (ControlMsgType)header[4];
        var payload = len == 0 ? [] : new byte[len];
        if (len > 0 && !await ReadExactAsync(stream, payload, ct).ConfigureAwait(false))
            return null;

        return (type, payload);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }

    public static byte[] BuildStaticCrispPayload(uint frameSeq, ushort width, ushort height, byte[] pngBytes)
    {
        var buf = new byte[12 + pngBytes.Length];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), frameSeq);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), width);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6, 2), height);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8, 4), (uint)pngBytes.Length);
        Buffer.BlockCopy(pngBytes, 0, buf, 12, pngBytes.Length);
        return buf;
    }

    public static void WriteUdpHeader(
        Span<byte> dst,
        UdpMediaType mediaType,
        UdpFlags flags,
        ushort fragIndex,
        ushort fragCount,
        ushort groupId,
        uint frameSeq,
        ulong captureTimestampUs,
        uint payloadLen)
    {
        dst[0] = (byte)mediaType;
        dst[1] = (byte)flags;
        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(2, 2), fragIndex);
        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(4, 2), fragCount);
        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(6, 2), groupId);
        BinaryPrimitives.WriteUInt32BigEndian(dst.Slice(8, 4), frameSeq);
        BinaryPrimitives.WriteUInt64BigEndian(dst.Slice(12, 8), captureTimestampUs);
        BinaryPrimitives.WriteUInt32BigEndian(dst.Slice(20, 4), payloadLen);
    }

    public static (UdpMediaType MediaType, UdpFlags Flags, ushort FragIndex, ushort FragCount, ushort GroupId, uint FrameSeq, ulong CaptureTimestampUs, uint PayloadLen)
        ReadUdpHeader(ReadOnlySpan<byte> src)
    {
        return (
            (UdpMediaType)src[0],
            (UdpFlags)src[1],
            BinaryPrimitives.ReadUInt16BigEndian(src.Slice(2, 2)),
            BinaryPrimitives.ReadUInt16BigEndian(src.Slice(4, 2)),
            BinaryPrimitives.ReadUInt16BigEndian(src.Slice(6, 2)),
            BinaryPrimitives.ReadUInt32BigEndian(src.Slice(8, 4)),
            BinaryPrimitives.ReadUInt64BigEndian(src.Slice(12, 8)),
            BinaryPrimitives.ReadUInt32BigEndian(src.Slice(20, 4))
        );
    }

    public static string DecodeUtf8(byte[] data) => Encoding.UTF8.GetString(data);
    public static byte[] EncodeUtf8(string text) => Encoding.UTF8.GetBytes(text);
}
