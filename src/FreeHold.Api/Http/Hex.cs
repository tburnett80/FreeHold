namespace FreeHold.Api.Http;

/// <summary>Checks the hashes, codes and content tags that clients send.</summary>
public static class Hex
{
    /// <summary>True for 64 lowercase hex characters.</summary>
    public static bool Is32Bytes(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
}
