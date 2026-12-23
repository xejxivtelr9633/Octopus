using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Octopus.Plugins.Runtime.Modules;

/// <summary>
/// Cryptographic primitives for plugins (especially messaging channels needing signature verification or
/// media decryption): <c>hmacSha256</c>, <c>sha256</c>, <c>sha1</c>, <c>aesCbcDecrypt</c>, <c>aesEcbDecrypt</c>,
/// and <c>randomBytes</c>.
/// </summary>
public sealed class CryptoModule : IPluginApiModule
{
    public const int MaxRandomBytes = 64 * 1024;
    public const int MaxPayloadBytes = 16 * 1024 * 1024;

    public void Register(PluginApiRouter router)
    {
        router.Request("crypto.hmacSha256", (call, _) =>
        {
            var key = DecodeBase64(call.String("key") ?? "", "key");
            var data = DecodeBase64(call.Text.Length > 0 ? call.Text : call.String("data") ?? "", "data");
            var mac = HMACSHA256.HashData(key, data);
            return Task.FromResult(PluginReply.Of(new JsonObject
            {
                ["base64"] = Convert.ToBase64String(mac),
                ["hex"] = Convert.ToHexStringLower(mac),
            }));
        });

        router.Request("crypto.sha256", (call, _) =>
        {
            var data = DecodeBase64(call.Text.Length > 0 ? call.Text : call.String("data") ?? "", "data");
            var hash = SHA256.HashData(data);
            return Task.FromResult(PluginReply.Of(new JsonObject
            {
                ["base64"] = Convert.ToBase64String(hash),
                ["hex"] = Convert.ToHexStringLower(hash),
            }));
        });

        router.Request("crypto.sha1", (call, _) =>
        {
            var data = DecodeBase64(call.Text.Length > 0 ? call.Text : call.String("data") ?? "", "data");
#pragma warning disable CA5350 // Required by external IM webhook/signature verification protocols
            var hash = SHA1.HashData(data);
#pragma warning restore CA5350
            return Task.FromResult(PluginReply.Of(new JsonObject
            {
                ["base64"] = Convert.ToBase64String(hash),
                ["hex"] = Convert.ToHexStringLower(hash),
            }));
        });

        router.Request("crypto.aesCbcDecrypt", (call, _) =>
        {
            var key = DecodeBase64(call.String("key") ?? "", "key");
            var iv = DecodeBase64(call.String("iv") ?? "", "iv");
            var data = DecodeBase64(call.Text.Length > 0 ? call.Text : call.String("data") ?? "", "data");
            var blockSize = (int?)call.Long("blockSize") ?? 16;
            var plain = AesCbcDecryptBytes(key, iv, data, blockSize);
            return Task.FromResult(PluginReply.Of(new JsonObject { ["base64"] = Convert.ToBase64String(plain) }));
        });

        router.Request("crypto.aesEcbDecrypt", (call, _) =>
        {
            var key = DecodeBase64(call.String("key") ?? "", "key");
            var data = DecodeBase64(call.Text.Length > 0 ? call.Text : call.String("data") ?? "", "data");
            var plain = AesEcbDecryptBytes(key, data);
            return Task.FromResult(PluginReply.Of(new JsonObject { ["base64"] = Convert.ToBase64String(plain) }));
        });

        router.Request("crypto.randomBytes", (call, _) =>
        {
            var length = (int?)call.Long("length") ?? 32;
            if (length < 0 || length > MaxRandomBytes)
            {
                throw PluginApiException.Invalid($"length must be between 0 and {MaxRandomBytes}.");
            }
            var bytes = RandomNumberGenerator.GetBytes(length);
            return Task.FromResult(PluginReply.Of(new JsonObject
            {
                ["base64"] = Convert.ToBase64String(bytes),
                ["hex"] = Convert.ToHexStringLower(bytes),
            }));
        });
    }

    internal static byte[] AesCbcDecryptBytes(byte[] key, byte[] iv, byte[] ciphertext, int pkcs7BlockSize = 16)
    {
        if (key.Length is not (16 or 24 or 32))
            throw PluginApiException.Invalid("AES key must be 16, 24, or 32 bytes.");
        if (iv.Length != 16)
            throw PluginApiException.Invalid("AES-CBC IV must be 16 bytes.");
        if (ciphertext.Length == 0 || ciphertext.Length % 16 != 0)
            throw PluginApiException.Invalid("AES-CBC ciphertext length must be a non-zero multiple of 16 bytes.");

        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        if (pkcs7BlockSize == 32)
        {
            // WeCom uses 32-byte PKCS#7 padding over AES-256-CBC.
            aes.Padding = PaddingMode.None;
            var raw = aes.DecryptCbc(ciphertext, iv, PaddingMode.None);
            return StripPkcs7Padding(raw, 32);
        }
        aes.Padding = PaddingMode.PKCS7;
        return aes.DecryptCbc(ciphertext, iv, PaddingMode.PKCS7);
    }

    internal static byte[] AesEcbDecryptBytes(byte[] key, byte[] ciphertext)
    {
        if (key.Length is not (16 or 24 or 32))
            throw PluginApiException.Invalid("AES key must be 16, 24, or 32 bytes.");
        if (ciphertext.Length == 0 || ciphertext.Length % 16 != 0)
            throw PluginApiException.Invalid("AES-ECB ciphertext length must be a non-zero multiple of 16 bytes.");

        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.PKCS7;
#pragma warning disable CA5358 // Required by external IM media encryption protocols (e.g. WeChat ClawBot)
        return aes.DecryptEcb(ciphertext, PaddingMode.PKCS7);
#pragma warning restore CA5358
    }

    internal static byte[] AesEcbEncryptBytes(byte[] key, byte[] plaintext)
    {
        if (key.Length is not (16 or 24 or 32))
            throw PluginApiException.Invalid("AES key must be 16, 24, or 32 bytes.");

        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.PKCS7;
#pragma warning disable CA5358 // Required by external IM media encryption protocols (e.g. WeChat ClawBot)
        return aes.EncryptEcb(plaintext, PaddingMode.PKCS7);
#pragma warning restore CA5358
    }

    private static byte[] StripPkcs7Padding(byte[] padded, int blockSize)
    {
        if (padded.Length == 0) return padded;
        var pad = padded[^1];
        if (pad < 1 || pad > blockSize || pad > padded.Length)
        {
            throw PluginApiException.Invalid("Invalid PKCS#7 padding.");
        }
        for (var i = padded.Length - pad; i < padded.Length; i++)
        {
            if (padded[i] != pad) throw PluginApiException.Invalid("Invalid PKCS#7 padding.");
        }
        return padded[..^pad];
    }

    private static byte[] DecodeBase64(string b64, string name)
    {
        if (string.IsNullOrEmpty(b64)) return [];
        try
        {
            var bytes = Convert.FromBase64String(b64);
            if (bytes.Length > MaxPayloadBytes)
            {
                throw new PluginApiException("TooLarge", $"{name} exceeds {MaxPayloadBytes} bytes.");
            }
            return bytes;
        }
        catch (FormatException)
        {
            throw PluginApiException.Invalid($"{name} is not valid base64.");
        }
    }
}
