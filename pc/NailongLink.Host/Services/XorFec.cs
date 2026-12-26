using System.Buffers.Binary;
using System.IO;

namespace NailongLink.Host.Services;

/// <summary>
/// Lightweight XOR FEC matching PROTOCOL.md.
/// Parity payload = [uint16 BE xorOfShardLengths][XOR bytes of zero-padded shards up to maxLen].
/// Recovers any single dropped shard in a group with 0ms RTT wait.
/// </summary>
public static class XorFec
{
    public static byte[] BuildParity(IReadOnlyList<ReadOnlyMemory<byte>> shards)
    {
        int maxLen = 0;
        ushort xorLen = 0;
        foreach (var s in shards)
        {
            if (s.Length > maxLen) maxLen = s.Length;
            xorLen ^= (ushort)s.Length;
        }

        var parity = new byte[2 + maxLen];
        BinaryPrimitives.WriteUInt16BigEndian(parity.AsSpan(0, 2), xorLen);
        foreach (var s in shards)
        {
            var span = s.Span;
            for (int i = 0; i < span.Length; i++)
                parity[2 + i] ^= span[i];
        }
        return parity;
    }

    public static byte[] RecoverShard(IReadOnlyList<byte[]?> receivedShards, int missingIndex, byte[] parityPayload)
    {
        if (parityPayload.Length < 2) throw new ArgumentException("Invalid parity payload.");
        ushort xorLen = BinaryPrimitives.ReadUInt16BigEndian(parityPayload.AsSpan(0, 2));
        int maxLen = parityPayload.Length - 2;
        var recovered = new byte[maxLen];
        Buffer.BlockCopy(parityPayload, 2, recovered, 0, maxLen);

        ushort origLen = xorLen;
        for (int i = 0; i < receivedShards.Count; i++)
        {
            if (i == missingIndex) continue;
            var s = receivedShards[i] ?? throw new InvalidOperationException("Cannot recover more than 1 missing shard.");
            origLen ^= (ushort)s.Length;
            for (int b = 0; b < s.Length; b++)
                recovered[b] ^= s[b];
        }

        if (origLen > recovered.Length)
            throw new InvalidDataException($"Recovered length {origLen} exceeds parity buffer {recovered.Length}.");

        if (origLen == recovered.Length) return recovered;
        var exact = new byte[origLen];
        Buffer.BlockCopy(recovered, 0, exact, 0, origLen);
        return exact;
    }
}
