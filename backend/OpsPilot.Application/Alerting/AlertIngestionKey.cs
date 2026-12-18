using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace OpsPilot.Application.Alerting;

/// <summary>
/// Ingestion keys have the form <c>opsk_&lt;prefix&gt;_&lt;secret&gt;</c> (ADR 0035 decision 3). The prefix finds the
/// integration; only the SHA-256 of the whole key is stored and it is compared in constant time.
/// </summary>
public static class AlertIngestionKey
{
    public const string Marker = "opsk";
    public const int PrefixLength = 10;
    private const string PrefixAlphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
    private const int MaxKeyLength = 200;

    public sealed record IssuedKey(string Key, string Prefix, byte[] Hash);

    public static IssuedKey Generate()
    {
        var prefix = RandomNumberGenerator.GetString(PrefixAlphabet, PrefixLength);
        var secret = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var key = $"{Marker}_{prefix}_{secret}";
        return new IssuedKey(key, prefix, Hash(key));
    }

    /// <summary>Reads the prefix of a presented key without trusting anything else about it.</summary>
    public static bool TryGetPrefix(string? presented, out string prefix)
    {
        prefix = string.Empty;
        if (string.IsNullOrEmpty(presented) || presented.Length > MaxKeyLength)
            return false;
        var parts = presented.Split('_', 3);
        if (parts.Length != 3 || parts[0] != Marker || parts[1].Length != PrefixLength || parts[2].Length == 0)
            return false;
        if (parts[1].Any(c => !PrefixAlphabet.Contains(c)))
            return false;
        prefix = parts[1];
        return true;
    }

    public static byte[] Hash(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key));

    public static bool Matches(string presented, byte[] storedHash) =>
        storedHash.Length == SHA256.HashSizeInBytes && CryptographicOperations.FixedTimeEquals(Hash(presented), storedHash);
}
