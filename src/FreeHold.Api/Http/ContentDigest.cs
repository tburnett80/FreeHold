using System.Security.Cryptography;

namespace FreeHold.Api.Http;

/// <summary>The SHA-256 entry of a Content-Digest header (RFC 9530), such as <c>sha-256=:base64:</c>.</summary>
public static class ContentDigest
{
    public const string HeaderName = "Content-Digest";

    private const string Prefix = "sha-256=:";

    public static string Format(byte[] sha256) => $"{Prefix}{Convert.ToBase64String(sha256)}:";

    /// <summary>Returns null when there is no valid SHA-256 entry. Other algorithms are ignored.</summary>
    public static byte[]? ParseSha256(string? header)
    {
        foreach (var entry in (header ?? "").Split(',', StringSplitOptions.TrimEntries))
        {
            if (!entry.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
                || entry.Length <= Prefix.Length
                || !entry.EndsWith(':'))
            {
                continue;
            }

            var hash = new byte[SHA256.HashSizeInBytes];
            if (Convert.TryFromBase64String(entry[Prefix.Length..^1], hash, out var written)
                && written == hash.Length)
            {
                return hash;
            }
        }

        return null;
    }
}
