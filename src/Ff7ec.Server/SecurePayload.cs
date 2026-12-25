using System.Security.Cryptography;
using K4os.Compression.LZ4.Streams;

namespace Ff7ec.Server;

/// <summary>
/// The game's API body envelope: AES-CBC (random IV prefix) over an LZ4 frame over protobuf.
/// Requests use the client key; responses use the server key.
/// </summary>
internal static class SecurePayload
{
    public static readonly byte[] ClientApiKey = Convert.FromBase64String("Gs69+UiZDGBrjzj0uGq/m6mFs66bBUAP5ykHOROesZ4=");
    public static readonly byte[] ServerApiKey = Convert.FromBase64String("CMMnsenXvr7izAFborJvCZHwFrG40sykNgUSqgJ99+A=");

    public static byte[] Decrypt(byte[] payload, byte[] key)
    {
        if (payload.Length < 32) throw new InvalidDataException("Encrypted payload is too short.");
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = payload[..16];
        using var input = new MemoryStream(payload, 16, payload.Length - 16);
        using var crypto = new CryptoStream(input, aes.CreateDecryptor(), CryptoStreamMode.Read);
        using var output = new MemoryStream();
        crypto.CopyTo(output);
        return output.ToArray();
    }

    public static byte[] Encrypt(byte[] payload, byte[] key)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.GenerateIV();
        using var output = new MemoryStream();
        output.Write(aes.IV);
        using (var crypto = new CryptoStream(output, aes.CreateEncryptor(), CryptoStreamMode.Write, leaveOpen: true))
        {
            crypto.Write(payload);
            crypto.FlushFinalBlock();
        }
        return output.ToArray();
    }

    public static byte[] Decompress(byte[] bytes)
    {
        using var input = new MemoryStream(bytes);
        using var decoder = LZ4Stream.Decode(input);
        using var output = new MemoryStream();
        decoder.CopyTo(output);
        return output.ToArray();
    }

    public static byte[] Compress(byte[] bytes)
    {
        using var output = new MemoryStream();
        using (var encoder = LZ4Stream.Encode(output))
            encoder.Write(bytes);
        return output.ToArray();
    }
}
