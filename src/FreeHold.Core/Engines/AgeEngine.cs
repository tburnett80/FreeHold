using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Math.EC.Rfc7748;

namespace FreeHold.Core.Engines;

/// <summary>
/// X25519 comes from BouncyCastle, as .NET has none. HKDF, HMAC and ChaCha20-Poly1305 are .NET's own.
/// </summary>
public sealed class AgeEngine : IAgeEngine
{
    private const int ChunkSize = 64 * 1024;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int FileKeySize = 16;
    private const int NonceSize = 16;

    // A header with one X25519 stanza is under 200 bytes.
    private const int MaxHeaderSize = 512;

    private const string Version = "age-encryption.org/v1\n";
    private const string Characters = "qpzry9x8gf2tvdw0s3jn54khce6mua7l";

    public bool IsRecipient(string? text) => Decode(text) is not null;

    public async Task EncryptAsync(
        Stream plaintext, Stream ciphertext, string recipient, CancellationToken cancellationToken = default)
    {
        var publicKey = Decode(recipient) ?? throw new ArgumentException("Not an age recipient.", nameof(recipient));
        var fileKey = RandomNumberGenerator.GetBytes(FileKeySize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);

        await ciphertext.WriteAsync(Header(fileKey, publicKey), cancellationToken);
        await ciphertext.WriteAsync(nonce, cancellationToken);
        await EncryptPayloadAsync(
            plaintext, ciphertext, Derive(fileKey, nonce, "payload"), cancellationToken);
    }

    public async Task<byte[]?> ReadHeaderAsync(Stream file, CancellationToken cancellationToken = default)
    {
        // One byte at a time, so that nothing of the payload is taken.
        var header = new byte[MaxHeaderSize];
        var length = 0;
        var lineStart = 0;
        while (length < MaxHeaderSize)
        {
            if (await file.ReadAsync(header.AsMemory(length, 1), cancellationToken) == 0)
            {
                return null;
            }

            if (header[length++] != '\n')
            {
                continue;
            }

            if (header.AsSpan(lineStart).StartsWith("--- "u8))
            {
                var found = header[..length];
                return IsHeader(found) ? found : null;
            }

            lineStart = length;
        }

        return null;
    }

    public bool IsHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length > MaxHeaderSize)
        {
            return false;
        }

        foreach (var value in header)
        {
            if (value > 126 || (value < 32 && value != '\n'))
            {
                return false;
            }
        }

        // The version, the stanza's two lines, the code and what follows the last line's end.
        var lines = Encoding.ASCII.GetString(header).Split('\n');
        return lines.Length == 5
            && lines[0] + "\n" == Version
            && lines[1].StartsWith("-> X25519 ", StringComparison.Ordinal)
            && IsValue(lines[1][10..])
            && IsValue(lines[2])
            && lines[3].StartsWith("--- ", StringComparison.Ordinal)
            && IsValue(lines[3][4..])
            && lines[4].Length == 0;
    }

    // 32 bytes in base64 without padding, written the one way that is canonical.
    private static bool IsValue(string text)
    {
        Span<byte> bytes = stackalloc byte[KeySize];
        return text.Length == 43
            && Convert.TryFromBase64String(text + "=", bytes, out var written)
            && written == KeySize
            && ToBase64(bytes) == text;
    }

    private static byte[] Header(byte[] fileKey, byte[] recipient)
    {
        var ephemeral = RandomNumberGenerator.GetBytes(KeySize);
        var share = new byte[KeySize];
        X25519.ScalarMultBase(ephemeral, 0, share, 0);
        var shared = new byte[KeySize];
        if (!X25519.CalculateAgreement(ephemeral, 0, recipient, 0, shared, 0))
        {
            throw new ArgumentException("The recipient is not usable.", nameof(recipient));
        }

        var wrapKey = HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            shared,
            KeySize,
            salt: [.. share, .. recipient],
            info: "age-encryption.org/v1/X25519"u8.ToArray());
        var body = new byte[FileKeySize + TagSize];
        using (var cipher = new ChaCha20Poly1305(wrapKey))
        {
            cipher.Encrypt(new byte[12], fileKey, body.AsSpan(0, FileKeySize), body.AsSpan(FileKeySize));
        }

        var text = $"{Version}-> X25519 {ToBase64(share)}\n{ToBase64(body)}\n---";
        var mac = HMACSHA256.HashData(Derive(fileKey, [], "header"), Encoding.ASCII.GetBytes(text));
        return Encoding.ASCII.GetBytes($"{text} {ToBase64(mac)}\n");
    }

    private static byte[] Derive(byte[] fileKey, byte[] salt, string purpose) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, fileKey, KeySize, salt, Encoding.ASCII.GetBytes(purpose));

    // In chunks, each sealed with its number and whether it is the last (the STREAM construction).
    private static async Task EncryptPayloadAsync(
        Stream plaintext, Stream ciphertext, byte[] key, CancellationToken cancellationToken)
    {
        using var cipher = new ChaCha20Poly1305(key);

        // One byte more than a chunk shows whether the chunk in hand is the last.
        var buffer = ArrayPool<byte>.Shared.Rent(ChunkSize + 1);
        var sealedChunk = ArrayPool<byte>.Shared.Rent(ChunkSize + TagSize);
        try
        {
            var held = 0;
            var chunk = 0L;
            var nonce = new byte[12];
            while (true)
            {
                held += await plaintext.ReadAtLeastAsync(
                    buffer.AsMemory(held, ChunkSize + 1 - held),
                    ChunkSize + 1 - held,
                    throwOnEndOfStream: false,
                    cancellationToken);
                var last = held <= ChunkSize;
                var length = last ? held : ChunkSize;

                BinaryPrimitives.WriteInt64BigEndian(nonce.AsSpan(3, 8), chunk++);
                nonce[11] = last ? (byte)1 : (byte)0;
                cipher.Encrypt(
                    nonce, buffer.AsSpan(0, length), sealedChunk.AsSpan(0, length), sealedChunk.AsSpan(length, TagSize));
                await ciphertext.WriteAsync(sealedChunk.AsMemory(0, length + TagSize), cancellationToken);
                if (last)
                {
                    return;
                }

                buffer[0] = buffer[ChunkSize];
                held = 1;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            ArrayPool<byte>.Shared.Return(sealedChunk);
        }
    }

    private static string ToBase64(ReadOnlySpan<byte> bytes) => Convert.ToBase64String(bytes).TrimEnd('=');

    // Bech32 (BIP 173), as age writes recipients. Null when the text is not one of a 32-byte key.
    private static byte[]? Decode(string? text)
    {
        // "age1", 52 characters of key and 6 of checksum.
        if (text is not { Length: 62 } || !text.StartsWith("age1", StringComparison.Ordinal))
        {
            return null;
        }

        var values = new int[58];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = Characters.IndexOf(text[i + 4], StringComparison.Ordinal);
            if (values[i] < 0)
            {
                return null;
            }
        }

        // The checksum starts from the prefix "age".
        int[] prefix = ['a' >> 5, 'g' >> 5, 'e' >> 5, 0, 'a' & 31, 'g' & 31, 'e' & 31];
        if (Checksum(prefix.Concat(values)) != 1)
        {
            return null;
        }

        var key = new byte[KeySize];
        var bits = 0;
        var held = 0;
        var at = 0;
        foreach (var value in values.AsSpan(0, 52))
        {
            held = ((held << 5) | value) & 0xfff;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                key[at++] = (byte)(held >> bits);
            }
        }

        // What is left over must be zero.
        return (held & ((1 << bits) - 1)) == 0 ? key : null;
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
