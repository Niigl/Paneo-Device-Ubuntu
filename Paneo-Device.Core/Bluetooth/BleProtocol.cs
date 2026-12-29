// Wire format and encryption of the Bluetooth setup, see docs/ble-protocol.md.
//
// A message is split into packets: [0 = more follows | 1 = last][chunk].
// A message is [type][body]. The body of the encrypted types is AES-256-GCM (ciphertext + tag).

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Paneo.Device.Core.Bluetooth;

internal static class BleProtocol
{
    public const string ServiceUuid = "a7e50001-3c1b-4f6e-9d2a-70616e656f00";
    /// <summary>App to device (write).</summary>
    public const string RxUuid = "a7e50002-3c1b-4f6e-9d2a-70616e656f00";
    /// <summary>Device to app (notify).</summary>
    public const string TxUuid = "a7e50003-3c1b-4f6e-9d2a-70616e656f00";

    public const byte Hello = 1;
    /// <summary>Encrypted JSON: requests, responses and events.</summary>
    public const byte Json = 2;
    /// <summary>Plain text reason, the app has to start over with a hello.</summary>
    public const byte Error = 3;
    /// <summary>Encrypted terminal bytes.</summary>
    public const byte Terminal = 4;

    public const int NonceLength = 16;
    public const int SecretLength = 16;
    public const int MaxMessage = 32 * 1024;

    public static IEnumerable<byte[]> Split(byte[] message, int packetSize)
    {
        var chunk = Math.Max(1, packetSize - 1);
        for (var offset = 0; offset < message.Length; offset += chunk)
        {
            var length = Math.Min(chunk, message.Length - offset);
            var packet = new byte[length + 1];
            packet[0] = offset + length == message.Length ? (byte)1 : (byte)0;
            message.AsSpan(offset, length).CopyTo(packet.AsSpan(1));
            yield return packet;
        }
    }

    const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>RFC 4648 Base32 without padding: fits a QR code and can be typed.</summary>
    public static string Base32(byte[] data)
    {
        var result = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = ((buffer << 8) | b) & 0xffff;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                result.Append(Alphabet[(buffer >> bits) & 31]);
            }
        }
        if (bits > 0)
            result.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return result.ToString();
    }
}

/// <summary>Puts the packets of one message together again.</summary>
internal sealed class BleAssembler
{
    readonly MemoryStream _buffer = new();

    /// <summary>The complete message, or null while packets are missing.</summary>
    public byte[]? Add(byte[] packet)
    {
        if (packet.Length < 1 || _buffer.Length + packet.Length - 1 > BleProtocol.MaxMessage)
        {
            _buffer.SetLength(0);
            return null;
        }
        _buffer.Write(packet, 1, packet.Length - 1);
        if (packet[0] == 0)
            return null;
        var message = _buffer.ToArray();
        _buffer.SetLength(0);
        return message;
    }
}

/// <summary>
/// Keys of one connection, derived from the setup code and the nonces of both sides. The message
/// counter is the AES-GCM nonce, so a repeated, lost or reordered message does not decrypt.
/// </summary>
internal sealed class BleSession : IDisposable
{
    const int TagLength = 16;
    readonly AesGcm _receive;
    readonly AesGcm _send;
    ulong _received;
    ulong _sent;

    public BleSession(byte[] secret, byte[] appNonce, byte[] deviceNonce)
    {
        byte[] salt = [.. appNonce, .. deviceNonce];
        _receive = new AesGcm(Derive(secret, salt, "paneo-ble-v1 app"), TagLength);
        _send = new AesGcm(Derive(secret, salt, "paneo-ble-v1 device"), TagLength);
    }

    static byte[] Derive(byte[] secret, byte[] salt, string info) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, salt, Encoding.ASCII.GetBytes(info));

    static byte[] Nonce(ulong counter)
    {
        var nonce = new byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4), counter);
        return nonce;
    }

    public byte[] Seal(byte type, ReadOnlySpan<byte> plain)
    {
        var message = new byte[1 + plain.Length + TagLength];
        message[0] = type;
        _send.Encrypt(Nonce(_sent++), plain, message.AsSpan(1, plain.Length), message.AsSpan(1 + plain.Length),
            message.AsSpan(0, 1));
        return message;
    }

    /// <summary>Null if the message was not made with the setup code (or is out of order).</summary>
    public byte[]? Open(byte[] message)
    {
        if (message.Length < 1 + TagLength)
            return null;
        var plain = new byte[message.Length - 1 - TagLength];
        try
        {
            _receive.Decrypt(Nonce(_received), message.AsSpan(1, plain.Length), message.AsSpan(1 + plain.Length),
                plain, message.AsSpan(0, 1));
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }
        _received++;
        return plain;
    }

    public void Dispose()
    {
        _receive.Dispose();
        _send.Dispose();
    }
}
