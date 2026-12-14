// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Security.Cryptography;
using System.Text;
using BedrockLan.Internal;

namespace BedrockLan.NetherNet;

public enum DiscoveryPacketType : ushort
{
    Request = 0,
    Response = 1,
    Message = 2,

    /// <summary>
    /// A signaling message wrapped with a recipient, session id and sequence number, sent by 1.26.70+ clients
    /// instead of <see cref="Message"/> and retransmitted until <see cref="Acknowledgement"/>d. See
    /// <see cref="DiscoveryPacketCodec.TryDecodeWrapped"/>.
    /// </summary>
    Wrapped = 3,

    /// <summary>
    /// Acknowledges a <see cref="Wrapped"/> packet: the wrapped packet's sender id, its session id and its sequence
    /// number (3 x uint64 LE), from the acknowledging side's id, with the reserved header field 1. Seen in captures
    /// of 1.26.70 clients and dedicated servers, sent within milliseconds of each wrapped packet.
    /// </summary>
    Acknowledgement = 4,
}

/// <summary>A decoded NetherNet LAN discovery packet (UDP 7551).</summary>
public sealed record DiscoveryPacket(DiscoveryPacketType Type, ulong SenderId, byte[] Body)
{
    /// <summary>The 8 header bytes after the sender id: zero in requests, responses and messages; 1 seen in wrapped packets.</summary>
    public ulong Reserved { get; init; }
}

/// <summary>A signaling message carried in a wrapped (type 3) discovery packet.</summary>
/// <param name="Layout">How the message was read: the embedded layout matched and what followed it (for diagnostics).</param>
/// <param name="Tail">Hex of the start of the bytes after the first embedded packet, if any (for diagnostics).</param>
public sealed record WrappedMessage(ulong RecipientId, ulong SessionId, ulong Sequence, string Data, string Layout, string Tail = "");

/// <summary>
/// NetherNet LAN discovery framing:
/// <c>HMAC-SHA256(key, payload)[32] || AES-256-ECB-PKCS7(key, payload)</c> where
/// <c>payload = u16le length(incl. itself) | u16le type | u64le sender | 8 zero bytes | body</c>
/// and <c>key = SHA-256(u64le 0xDEADBEEF)</c>.
/// </summary>
public static class DiscoveryPacketCodec
{
    public const int DefaultPort = 7551;

    private static readonly byte[] Key = CreateKey();

    private static byte[] CreateKey()
    {
        var applicationId = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(applicationId, 0xDEADBEEFUL);
        return SHA256.HashData(applicationId);
    }

    public static byte[] Encode(DiscoveryPacketType type, ulong senderId, ReadOnlySpan<byte> body, ulong reserved = 0)
    {
        var writer = new ByteWriter(20 + body.Length);
        writer.UInt16LE((ushort)(20 + body.Length));
        writer.UInt16LE((ushort)type);
        writer.UInt64LE(senderId);
        writer.UInt64LE(reserved);
        writer.Bytes(body);
        var payload = writer.ToArray();

        byte[] cipher;
        using (var aes = Aes.Create())
        {
            aes.Key = Key;
            cipher = aes.EncryptEcb(payload, PaddingMode.PKCS7);
        }

        var mac = HMACSHA256.HashData(Key, payload);
        var result = new byte[mac.Length + cipher.Length];
        mac.CopyTo(result, 0);
        cipher.CopyTo(result, mac.Length);
        return result;
    }

    public static bool TryDecode(ReadOnlySpan<byte> data, out DiscoveryPacket? packet)
    {
        packet = null;
        if (data.Length < 32 + 16 || (data.Length - 32) % 16 != 0)
        {
            return false;
        }

        byte[] payload;
        try
        {
            using var aes = Aes.Create();
            aes.Key = Key;
            payload = aes.DecryptEcb(data[32..], PaddingMode.PKCS7);
        }
        catch (CryptographicException)
        {
            return false;
        }

        var mac = HMACSHA256.HashData(Key, payload);
        if (!CryptographicOperations.FixedTimeEquals(mac, data[..32]))
        {
            return false;
        }

        try
        {
            var reader = new ByteReader(payload);
            reader.UInt16LE(); // length
            var type = (DiscoveryPacketType)reader.UInt16LE();
            var sender = reader.UInt64LE();
            var reserved = reader.UInt64LE();
            packet = new DiscoveryPacket(type, sender, reader.RemainingBytes()) { Reserved = reserved };
            return true;
        }
        catch (PacketFormatException)
        {
            return false;
        }
    }

    /// <summary>The acknowledgement for a wrapped packet that <paramref name="wrappedSenderId"/> sent to <paramref name="senderId"/>.</summary>
    public static byte[] EncodeAcknowledgement(ulong senderId, ulong wrappedSenderId, ulong sessionId, ulong sequence)
    {
        var writer = new ByteWriter(24);
        writer.UInt64LE(wrappedSenderId);
        writer.UInt64LE(sessionId);
        writer.UInt64LE(sequence);
        return Encode(DiscoveryPacketType.Acknowledgement, senderId, writer.WrittenSpan, reserved: 1);
    }

    public static byte[] EncodeRequest(ulong senderId) => Encode(DiscoveryPacketType.Request, senderId, ReadOnlySpan<byte>.Empty);

    public static byte[] EncodeResponse(ulong senderId, byte[] applicationData)
    {
        var hex = Encoding.ASCII.GetBytes(Convert.ToHexString(applicationData).ToLowerInvariant());
        var writer = new ByteWriter(4 + hex.Length);
        writer.UInt32LE((uint)hex.Length);
        writer.Bytes(hex);
        return Encode(DiscoveryPacketType.Response, senderId, writer.WrittenSpan);
    }

    public static byte[] EncodeMessage(ulong senderId, ulong recipientId, string data)
    {
        var bytes = Encoding.UTF8.GetBytes(data);
        var writer = new ByteWriter(12 + bytes.Length);
        writer.UInt64LE(recipientId);
        writer.UInt32LE((uint)bytes.Length);
        writer.Bytes(bytes);
        return Encode(DiscoveryPacketType.Message, senderId, writer.WrittenSpan);
    }

    public static byte[] DecodeResponseBody(byte[] body)
    {
        var reader = new ByteReader(body);
        var length = reader.UInt32LE();
        if (length > (uint)reader.Remaining)
        {
            throw new PacketFormatException("Response data length exceeds packet.");
        }

        var hex = Encoding.ASCII.GetString(reader.Bytes((int)length));
        try
        {
            return Convert.FromHexString(hex);
        }
        catch (FormatException ex)
        {
            throw new PacketFormatException($"Response data is not hex: {ex.Message}");
        }
    }

    /// <summary>
    /// Unwraps a type-3 packet. Layout (little-endian, confirmed from captures): recipient id (8), the sender's
    /// session id (8, constant for that sender), a sequence number (8, counting up per message), the embedded packet's
    /// length including its own 2-byte length field (2), then the embedded signaling packet: id 2 (2), sender id (8),
    /// reserved (8), recipient id (8), text length (4), text. Text longer than 1140 bytes (an SDP offer or answer)
    /// continues straight after the embedded packet; further length-prefixed embedded packets are joined on too.
    /// </summary>
    public static bool TryDecodeWrapped(DiscoveryPacket packet, out WrappedMessage? message)
    {
        message = null;
        var body = packet.Body;
        if (packet.Type != DiscoveryPacketType.Wrapped || body.Length < 26)
        {
            return false;
        }

        try
        {
            var reader = new ByteReader(body);
            var recipient = reader.UInt64LE();
            var session = reader.UInt64LE();
            var sequence = reader.UInt64LE();
            var embeddedLength = reader.UInt16LE();
            var fits = embeddedLength >= 2 && embeddedLength - 2 <= reader.Remaining;
            var embedded = fits ? reader.Bytes(embeddedLength - 2) : body[24..]; // length doesn't fit: search the rest

            if (!TryDecodeEmbedded(embedded, packet.SenderId, recipient, out var data, out var layout))
            {
                return false;
            }

            var tail = fits ? reader.RemainingBytes() : Array.Empty<byte>();
            var tailHex = tail.Length > 0 ? Hex(tail, 48) : "";
            var text = new StringBuilder(data);
            var position = 0;
            var chunks = 1;
            while (position < tail.Length)
            {
                // Another length-prefixed embedded packet?
                if (tail.Length - position >= 2)
                {
                    var length = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(position, 2));
                    if (length >= 2 && length <= tail.Length - position
                        && TryDecodeEmbedded(tail[(position + 2)..(position + length)], packet.SenderId, recipient, out var more, out _))
                    {
                        text.Append(more);
                        position += length;
                        chunks++;
                        continue;
                    }
                }

                // Otherwise the text just continues.
                text.Append(Encoding.UTF8.GetString(tail, position, tail.Length - position).TrimEnd('\0'));
                layout += $" + {tail.Length - position} bytes of continued text";
                position = tail.Length;
            }

            if (chunks > 1)
            {
                layout += $" + {chunks - 1} more embedded packet(s)";
            }

            message = new WrappedMessage(recipient, session, sequence, text.ToString(), layout, tailHex);
            return true;
        }
        catch (PacketFormatException)
        {
            return false;
        }
    }

    private static readonly string[] SignalNames = { "CONNECTREQUEST", "CONNECTRESPONSE", "CANDIDATEADD", "CONNECTERROR" };

    private static bool TryDecodeEmbedded(byte[] embedded, ulong sender, ulong recipient, out string data, out string layout)
    {
        // Candidates: [id u16 = 2][sender u64][8 reserved][recipient u64][length u32][text],
        //             [id u16 = 2][sender u64][recipient u64][length u32][text], or a bare message body.
        foreach (var (name, header) in new[] { ("id+sender+reserved", 18), ("id+sender", 10), ("message body", 0) })
        {
            try
            {
                var r = new ByteReader(embedded);
                if (header > 0)
                {
                    if (r.UInt16LE() != (ushort)DiscoveryPacketType.Message || r.UInt64LE() != sender)
                    {
                        continue;
                    }

                    r.Skip(header - 10);
                }

                if (r.UInt64LE() != recipient)
                {
                    continue;
                }

                var length = r.UInt32LE();
                if (length > (uint)r.Remaining)
                {
                    continue;
                }

                data = Encoding.UTF8.GetString(r.Bytes((int)length));
                layout = name;
                return true;
            }
            catch (PacketFormatException)
            {
                // Too short for this candidate.
            }
        }

        // Last resort: find the signal text, preceded by its uint32 length.
        var ascii = Encoding.ASCII.GetString(embedded);
        foreach (var signal in SignalNames)
        {
            var at = ascii.IndexOf(signal, StringComparison.Ordinal);
            if (at >= 4)
            {
                var length = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(embedded.AsSpan(at - 4, 4));
                if (length <= (uint)(embedded.Length - at))
                {
                    data = Encoding.UTF8.GetString(embedded, at, (int)length);
                    layout = $"text search at {at}";
                    return true;
                }
            }
        }

        data = "";
        layout = "";
        return false;
    }

    /// <summary>Hex of the first <paramref name="max"/> bytes, for diagnostics.</summary>
    public static string Hex(ReadOnlySpan<byte> data, int max) =>
        Convert.ToHexString(data[..Math.Min(data.Length, max)]).ToLowerInvariant() + (data.Length > max ? "…" : "");

    public static (ulong RecipientId, string Data) DecodeMessageBody(byte[] body)
    {
        var reader = new ByteReader(body);
        var recipient = reader.UInt64LE();
        var length = reader.UInt32LE();
        if (length > (uint)reader.Remaining)
        {
            throw new PacketFormatException("Message data length exceeds packet.");
        }

        var data = reader.Bytes((int)length);
        var trailing = reader.RemainingBytes(); // tolerated like the reference implementation
        return (recipient, Encoding.UTF8.GetString(data) + Encoding.UTF8.GetString(trailing));
    }
}
