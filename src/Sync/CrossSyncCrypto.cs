using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PaperTodo.Sync;

/// <summary>
/// End-to-end encryption (AES-256-GCM) and deterministic topic derivation shared identically
/// between PC PaperTodo (.NET 10) and Mobile PaperTodo (WebCrypto / Android Java Cipher).
/// </summary>
public static class CrossSyncCrypto
{
    public const string ProtocolPrefix = "ptxs1";
    public const string DefaultBrokerUrl = "wss://broker-cn.emqx.io:8084/mqtt";
    public const string FallbackBrokerUrl = "ws://broker-cn.emqx.io:8083/mqtt";

    public static string GenerateRoomId()
    {
        var bytes = RandomNumberGenerator.GetBytes(9);
        return "pt_" + ToBase64Url(bytes);
    }

    public static string GenerateSecretKey()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return ToBase64Url(bytes);
    }

    public static string GenerateDeviceId(string prefix = "pc")
    {
        var bytes = RandomNumberGenerator.GetBytes(6);
        return $"{prefix}_{ToBase64Url(bytes)}";
    }

    public static string DeriveTopicRoot(string roomId, string secretKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{roomId}:{secretKey}"));
        var suffix = Convert.ToHexString(hash).ToLowerInvariant()[..12];
        return $"{ProtocolPrefix}/{roomId}_{suffix}";
    }

    public static byte[] DeriveAesKey(string secretKey)
    {
        return SHA256.HashData(Encoding.UTF8.GetBytes($"{ProtocolPrefix}-aes:{secretKey}"));
    }

    public static string ComputeShortSha256(string text)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text ?? ""));
        return Convert.ToHexString(hash).ToLowerInvariant()[..16];
    }

    public static byte[] EncryptJsonUtf8(string plaintextJson, byte[] aesKey)
    {
        var plainBytes = Encoding.UTF8.GetBytes(plaintextJson);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plainBytes.Length];
        var tag = new byte[16];

        using (var gcm = new AesGcm(aesKey, 16))
        {
            gcm.Encrypt(nonce, plainBytes, cipher, tag);
        }

        // WebCrypto AES-GCM appends the 16-byte auth tag to ciphertext. Match that exact layout.
        var combined = new byte[cipher.Length + tag.Length];
        Buffer.BlockCopy(cipher, 0, combined, 0, cipher.Length);
        Buffer.BlockCopy(tag, 0, combined, cipher.Length, tag.Length);

        var envelope = new EncryptedEnvelope(1, Convert.ToBase64String(nonce), Convert.ToBase64String(combined));
        return JsonSerializer.SerializeToUtf8Bytes(envelope, EnvelopeJsonOptions);
    }

    public static string? TryDecryptJsonUtf8(ReadOnlySpan<byte> payload, byte[] aesKey)
    {
        if (payload.IsEmpty)
        {
            return null;
        }

        try
        {
            var envelope = JsonSerializer.Deserialize<EncryptedEnvelope>(payload, EnvelopeJsonOptions);
            if (envelope == null || envelope.V != 1 || string.IsNullOrEmpty(envelope.Iv) || string.IsNullOrEmpty(envelope.Ct))
            {
                return null;
            }

            var nonce = Convert.FromBase64String(envelope.Iv);
            var combined = Convert.FromBase64String(envelope.Ct);
            if (nonce.Length != 12 || combined.Length < 16)
            {
                return null;
            }

            var cipherLen = combined.Length - 16;
            var cipher = combined.AsSpan(0, cipherLen);
            var tag = combined.AsSpan(cipherLen, 16);
            var plain = new byte[cipherLen];

            using (var gcm = new AesGcm(aesKey, 16))
            {
                gcm.Decrypt(nonce, cipher, tag, plain);
            }

            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return null;
        }
    }

    public static string BuildPairingUri(string roomId, string secretKey, string? brokerUrl = null)
    {
        var broker = string.IsNullOrWhiteSpace(brokerUrl) ? DefaultBrokerUrl : brokerUrl.Trim();
        return $"papertodo-sync://v1?r={Uri.EscapeDataString(roomId)}&k={Uri.EscapeDataString(secretKey)}&b={Uri.EscapeDataString(broker)}";
    }

    public static bool TryParsePairingCode(string input, out string roomId, out string secretKey, out string brokerUrl)
    {
        roomId = "";
        secretKey = "";
        brokerUrl = DefaultBrokerUrl;
        var trimmed = (input ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        if (trimmed.StartsWith("papertodo-sync://", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var uri = new Uri(trimmed);
                var query = uri.Query.TrimStart('?');
                foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = pair.IndexOf('=');
                    if (eq <= 0) continue;
                    var key = pair[..eq];
                    var val = Uri.UnescapeDataString(pair[(eq + 1)..]);
                    switch (key)
                    {
                        case "r": roomId = val.Trim(); break;
                        case "k": secretKey = val.Trim(); break;
                        case "b":
                            if (!string.IsNullOrWhiteSpace(val))
                            {
                                brokerUrl = val.Trim();
                            }
                            break;
                    }
                }

                return !string.IsNullOrWhiteSpace(roomId) && secretKey.Length >= 16;
            }
            catch
            {
                return false;
            }
        }

        var parts = trimmed.Split('|', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && parts[0].Trim().Length >= 4 && parts[1].Trim().Length >= 16)
        {
            roomId = parts[0].Trim();
            secretKey = parts[1].Trim();
            if (parts.Length >= 3 && !string.IsNullOrWhiteSpace(parts[2]))
            {
                brokerUrl = parts[2].Trim();
            }

            return true;
        }

        return false;
    }

    private static string ToBase64Url(byte[] bytes)
    {
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    private sealed record EncryptedEnvelope(int V, string Iv, string Ct);

    private static readonly JsonSerializerOptions EnvelopeJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
}
