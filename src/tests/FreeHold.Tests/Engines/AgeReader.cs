using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Math.EC.Rfc7748;

namespace FreeHold.Tests.Engines;

public enum AgeResult
{
    Success,
    HeaderFailure,
    NoMatch,
    HmacFailure,
    PayloadFailure,
}

/// <summary>
/// Opens age files, as a client would, so that what the server writes can be checked. The server has no such code.
/// The official test vectors check this reader first.
/// </summary>
public static class AgeReader
{
    private const string Characters = "qpzry9x8gf2tvdw0s3jn54khce6mua7l";
    private const int ChunkSize = 64 * 1024;
    private const int TagSize = 16;

    public static (AgeResult Result, byte[] Plaintext) Read(byte[] file, byte[] privateKey)
    {
        var at = 0;
        string? Line()
        {
            var end = Array.IndexOf(file, (byte)'\n', at);
            if (end < 0 || file.AsSpan(at, end - at).ContainsAnyExceptInRange((byte)32, (byte)126))
            {
                return null;
            }

            var line = Encoding.ASCII.GetString(file, at, end - at);
            at = end + 1;
            return line;
        }

        (AgeResult, byte[]) Fail(AgeResult result) => (result, []);

        if (Line() != "age-encryption.org/v1")
        {
            return Fail(AgeResult.HeaderFailure);
        }

        var stanzas = new List<(string[] Arguments, byte[] Body)>();
        string? line;
        while ((line = Line()) is not null && line.StartsWith("-> ", StringComparison.Ordinal))
        {
            var arguments = line[3..].Split(' ');
            var body = new StringBuilder();
            string? part;
            do
            {
                part = Line();
                if (part is null || part.Length > 64)
                {
                    return Fail(AgeResult.HeaderFailure);
                }

                body.Append(part);
            }
            while (part.Length == 64);

            if (arguments.Any(argument => argument.Length == 0) || Base64(body.ToString()) is not { } bytes)
            {
                return Fail(AgeResult.HeaderFailure);
            }

            stanzas.Add((arguments, bytes));
        }

        if (line is null || stanzas.Count == 0 || !line.StartsWith("--- ", StringComparison.Ordinal)
            || Base64(line[4..]) is not { Length: 32 } code)
        {
            return Fail(AgeResult.HeaderFailure);
        }

        var recipient = PublicKey(privateKey);
        byte[]? fileKey = null;
        foreach (var (arguments, body) in stanzas.Where(stanza => stanza.Arguments[0] == "X25519"))
        {
            if (arguments.Length != 2 || Base64(arguments[1]) is not { Length: 32 } share || body.Length != 32)
            {
                return Fail(AgeResult.HeaderFailure);
            }

            var shared = new byte[32];
            if (!X25519.CalculateAgreement(privateKey, 0, share, 0, shared, 0))
            {
                return Fail(AgeResult.HeaderFailure);
            }

            var wrapKey = HKDF.DeriveKey(
                HashAlgorithmName.SHA256, shared, 32, [.. share, .. recipient],
                "age-encryption.org/v1/X25519"u8.ToArray());
            var key = new byte[16];
            using var cipher = new ChaCha20Poly1305(wrapKey);
            try
            {
                cipher.Decrypt(new byte[12], body.AsSpan(0, 16), body.AsSpan(16), key);
                fileKey ??= key;
            }
            catch (AuthenticationTagMismatchException)
            {
                // For somebody else.
            }
        }

        if (fileKey is null)
        {
            return Fail(AgeResult.NoMatch);
        }

        // The code covers everything up to and including the three dashes of the last line.
        var covered = at - (line.Length - 3) - 1;
        if (!CryptographicOperations.FixedTimeEquals(
            HMACSHA256.HashData(Derive(fileKey, [], "header"), file.AsSpan(0, covered)), code))
        {
            return Fail(AgeResult.HmacFailure);
        }

        return file.Length - at < 16
            ? Fail(AgeResult.HeaderFailure)
            : Payload(file.AsSpan(at + 16), Derive(fileKey, file[at..(at + 16)], "payload"));
    }

    public static byte[] PublicKey(byte[] privateKey)
    {
        var publicKey = new byte[32];
        X25519.ScalarMultBase(privateKey, 0, publicKey, 0);
        return publicKey;
    }

    /// <summary>The 32 bytes of an "AGE-SECRET-KEY-1" line.</summary>
    public static byte[] PrivateKey(string identity) => Bytes(identity.ToLowerInvariant()["age-secret-key-1".Length..^6]);

    /// <summary>The "age1..." text of a public key.</summary>
    public static string Recipient(byte[] publicKey)
    {
        var values = new List<int>();
        int held = 0, bits = 0;
        foreach (var value in publicKey)
        {
            held = ((held << 8) | value) & 0xfff;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                values.Add((held >> bits) & 31);
            }
        }

        values.Add((held << (5 - bits)) & 31);
        int[] prefix = ['a' >> 5, 'g' >> 5, 'e' >> 5, 0, 'a' & 31, 'g' & 31, 'e' & 31];
        var checksum = Checksum([.. prefix, .. values, 0, 0, 0, 0, 0, 0]) ^ 1;
        values.AddRange(Enumerable.Range(0, 6).Select(i => (checksum >> (5 * (5 - i))) & 31));
        return "age1" + new string([.. values.Select(value => Characters[value])]);
    }

    private static (AgeResult, byte[]) Payload(ReadOnlySpan<byte> payload, byte[] key)
    {
        using var cipher = new ChaCha20Poly1305(key);
        using var plaintext = new MemoryStream();
        var nonce = new byte[12];
        for (var chunk = 0L; ; chunk++)
        {
            var length = Math.Min(payload.Length, ChunkSize + TagSize);
            var last = payload.Length <= ChunkSize + TagSize;
            if (length < TagSize || (last && chunk > 0 && length == TagSize))
            {
                return (AgeResult.PayloadFailure, []);
            }

            var opened = new byte[length - TagSize];
            BinaryPrimitives.WriteInt64BigEndian(nonce.AsSpan(3, 8), chunk);
            nonce[11] = last ? (byte)1 : (byte)0;
            try
            {
                cipher.Decrypt(nonce, payload[..opened.Length], payload[opened.Length..length], opened);
            }
            catch (AuthenticationTagMismatchException)
            {
                return (AgeResult.PayloadFailure, []);
            }

            plaintext.Write(opened);
            if (last)
            {
                return (AgeResult.Success, plaintext.ToArray());
            }

            payload = payload[length..];
        }
    }

    private static byte[] Derive(byte[] fileKey, byte[] salt, string purpose) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, fileKey, 32, salt, Encoding.ASCII.GetBytes(purpose));

    // Without padding, written the one way that is canonical.
    private static byte[]? Base64(string text)
    {
        var bytes = new byte[text.Length];
        return !text.Contains('=')
            && Convert.TryFromBase64String(text.PadRight((text.Length + 3) / 4 * 4, '='), bytes, out var written)
            && Convert.ToBase64String(bytes, 0, written).TrimEnd('=') == text
                ? bytes[..written]
                : null;
    }

    private static byte[] Bytes(string characters)
    {
        var bytes = new List<byte>();
        int held = 0, bits = 0;
        foreach (var character in characters)
        {
            held = ((held << 5) | Characters.IndexOf(character, StringComparison.Ordinal)) & 0xfff;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                bytes.Add((byte)(held >> bits));
            }
        }

        return [.. bytes];
    }

    private static int Checksum(IEnumerable<int> values)
    {
        int[] generators = [0x3b6a57b2, 0x26508e6d, 0x1ea119fa, 0x3d4233dd, 0x2a1462b3];
        var sum = 1;
        foreach (var value in values)
        {
            var top = sum >> 25;
            sum = ((sum & 0x1ffffff) << 5) ^ value;
            for (var i = 0; i < generators.Length; i++)
            {
                if (((top >> i) & 1) != 0)
                {
                    sum ^= generators[i];
                }
            }
        }

        return sum;
    }
}
