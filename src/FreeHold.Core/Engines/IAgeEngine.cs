namespace FreeHold.Core.Engines;

/// <summary>
/// Encrypts in the age format (age-encryption.org/v1) to an X25519 recipient, and reads the header of what clients
/// send. It cannot decrypt: the server holds no private key.
/// </summary>
public interface IAgeEngine
{
    /// <summary>Whether the text is an age X25519 recipient, "age1..." of 62 characters with a good checksum.</summary>
    bool IsRecipient(string? text);

    /// <summary>Writes the whole of one stream to another as an age file, without holding either in memory.</summary>
    Task EncryptAsync(
        Stream plaintext, Stream ciphertext, string recipient, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the header of an age file with exactly one X25519 stanza, leaving the stream at the payload's start.
    /// Null when the stream does not start with one.
    /// </summary>
    Task<byte[]?> ReadHeaderAsync(Stream file, CancellationToken cancellationToken = default);

    /// <summary>Whether the bytes are such a header and nothing more.</summary>
    bool IsHeader(ReadOnlySpan<byte> header);
}
