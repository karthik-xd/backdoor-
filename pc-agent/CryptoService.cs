using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace PcAgent;

public static class CryptoService
{
    private static readonly byte[] Magic = [0x42, 0x44]; // "BD"
    private const byte Version = 0x01;
    private static readonly byte[] HkdfInfo = Encoding.UTF8.GetBytes("backdoor-remote-v1");

    public const byte ChannelHandshake = 0x01;
    public const byte ChannelControl = 0x02;
    public const byte ChannelScreen = 0x03;
    public const byte ChannelCamera = 0x04;
    public const byte ChannelFile = 0x05;

    public const byte RolePc = 0x01;
    public const byte RolePhone = 0x02;

    public static void EnsureIdentityKeys(AgentConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.PcIdentityPrivatePkcs8) &&
            !string.IsNullOrWhiteSpace(config.PcIdentityPublicSpki))
        {
            return;
        }

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        config.PcIdentityPrivatePkcs8 = Convert.ToBase64String(ecdsa.ExportPkcs8PrivateKey());
        config.PcIdentityPublicSpki = Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo());
    }

    public static string SignBase64(string privatePkcs8Base64, byte[] data)
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(Convert.FromBase64String(privatePkcs8Base64), out _);
        var sig = ecdsa.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return Convert.ToBase64String(sig);
    }

    public static bool VerifyBase64(string publicSpkiBase64, byte[] data, string sigBase64)
    {
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicSpkiBase64), out _);
            return ecdsa.VerifyData(
                data,
                Convert.FromBase64String(sigBase64),
                HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence);
        }
        catch
        {
            return false;
        }
    }

    public static (ECDiffieHellman Ecdh, string PublicSpkiBase64) CreateEphemeralEcdh()
    {
        var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var pub = Convert.ToBase64String(ecdh.PublicKey.ExportSubjectPublicKeyInfo());
        return (ecdh, pub);
    }

    public static byte[] DeriveSessionKey(
        ECDiffieHellman localEcdh,
        string peerPublicSpkiBase64,
        byte[] clientNonce,
        byte[] serverNonce)
    {
        using var peerEcdh = ECDiffieHellman.Create();
        peerEcdh.ImportSubjectPublicKeyInfo(Convert.FromBase64String(peerPublicSpkiBase64), out _);

        var sharedSecret = localEcdh.DeriveRawSecretAgreement(peerEcdh.PublicKey);
        var salt = new byte[clientNonce.Length + serverNonce.Length];
        Buffer.BlockCopy(clientNonce, 0, salt, 0, clientNonce.Length);
        Buffer.BlockCopy(serverNonce, 0, salt, clientNonce.Length, serverNonce.Length);

        return HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, 32, salt, HkdfInfo);
    }

    public static byte[] PackPlaintext(byte channel, byte senderRole, byte[] payload)
    {
        var frame = new byte[17 + payload.Length];
        frame[0] = Magic[0];
        frame[1] = Magic[1];
        frame[2] = Version;
        frame[3] = channel;
        frame[4] = senderRole;
        // bytes 5..16 = zero nonce
        Buffer.BlockCopy(payload, 0, frame, 17, payload.Length);
        return frame;
    }

    public static byte[] PackEncrypted(byte channel, byte senderRole, byte[] sessionKey, byte[] plaintext)
    {
        var frame = new byte[17 + plaintext.Length + 16];
        frame[0] = Magic[0];
        frame[1] = Magic[1];
        frame[2] = Version;
        frame[3] = channel;
        frame[4] = senderRole;

        var nonce = frame.AsSpan(5, 12);
        RandomNumberGenerator.Fill(nonce);

        var ciphertext = frame.AsSpan(17, plaintext.Length);
        var tag = frame.AsSpan(17 + plaintext.Length, 16);
        var aad = frame.AsSpan(0, 5);

        using var aes = new AesGcm(sessionKey, 16);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        return frame;
    }

    public static bool TryUnpack(
        byte[] frame,
        byte[]? sessionKey,
        out byte channel,
        out byte senderRole,
        out byte[] payload)
    {
        channel = 0;
        senderRole = 0;
        payload = [];

        if (frame.Length < 17 || frame[0] != Magic[0] || frame[1] != Magic[1] || frame[2] != Version)
            return false;

        channel = frame[3];
        senderRole = frame[4];

        if (channel == ChannelHandshake)
        {
            payload = new byte[frame.Length - 17];
            Buffer.BlockCopy(frame, 17, payload, 0, payload.Length);
            return true;
        }

        if (sessionKey is null || frame.Length < 17 + 16)
            return false;

        var cipherLen = frame.Length - 17 - 16;
        payload = new byte[cipherLen];

        try
        {
            using var aes = new AesGcm(sessionKey, 16);
            aes.Decrypt(
                frame.AsSpan(5, 12),
                frame.AsSpan(17, cipherLen),
                frame.AsSpan(17 + cipherLen, 16),
                payload,
                frame.AsSpan(0, 5));
            return true;
        }
        catch
        {
            payload = [];
            return false;
        }
    }

    public static byte[] PackFileChunk(string transferId, ulong offset, bool isLast, ReadOnlySpan<byte> chunk)
    {
        var idBytes = Encoding.UTF8.GetBytes(transferId);
        var buf = new byte[1 + idBytes.Length + 8 + 1 + chunk.Length];
        buf[0] = (byte)idBytes.Length;
        Buffer.BlockCopy(idBytes, 0, buf, 1, idBytes.Length);
        BinaryPrimitives.WriteUInt64BigEndian(buf.AsSpan(1 + idBytes.Length, 8), offset);
        buf[1 + idBytes.Length + 8] = isLast ? (byte)1 : (byte)0;
        chunk.CopyTo(buf.AsSpan(1 + idBytes.Length + 9));
        return buf;
    }

    public static bool TryUnpackFileChunk(
        byte[] payload,
        out string transferId,
        out ulong offset,
        out bool isLast,
        out byte[] chunk)
    {
        transferId = "";
        offset = 0;
        isLast = false;
        chunk = [];

        if (payload.Length < 10) return false;
        var idLen = payload[0];
        if (payload.Length < 1 + idLen + 9) return false;
        transferId = Encoding.UTF8.GetString(payload, 1, idLen);
        offset = BinaryPrimitives.ReadUInt64BigEndian(payload.AsSpan(1 + idLen, 8));
        isLast = payload[1 + idLen + 8] != 0;
        var dataStart = 1 + idLen + 9;
        chunk = new byte[payload.Length - dataStart];
        Buffer.BlockCopy(payload, dataStart, chunk, 0, chunk.Length);
        return true;
    }

    public static byte[] PackScreenPayload(ushort width, ushort height, byte codec, ulong timestampMs, byte[] imageBytes)
    {
        var buf = new byte[13 + imageBytes.Length];
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(0, 2), width);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), height);
        buf[4] = codec;
        BinaryPrimitives.WriteUInt64BigEndian(buf.AsSpan(5, 8), timestampMs);
        Buffer.BlockCopy(imageBytes, 0, buf, 13, imageBytes.Length);
        return buf;
    }
}
