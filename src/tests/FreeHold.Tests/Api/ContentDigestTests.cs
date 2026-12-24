using FreeHold.Api.Http;

namespace FreeHold.Tests.Api;

[TestClass]
[TestCategory("Unit")]
public sealed class ContentDigestTests
{
    private static readonly byte[] Hash = [.. Enumerable.Range(0, 32).Select(i => (byte)i)];

    [TestMethod]
    [DataRow("{0}")]
    [DataRow("sha-512=:AAAA:, {0}")]
    [DataRow("{0}, unixsum=:AAAA:")]
    public void ParseSha256_ValidHeader_ReturnsTheHash(string format)
    {
        var header = format.Replace("{0}", ContentDigest.Format(Hash), StringComparison.Ordinal);

        Assert.AreSequenceEqual(Hash, ContentDigest.ParseSha256(header)!);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("sha-256=:")]
    [DataRow("sha-256=::")]
    [DataRow("sha-256=:AAAA:")]
    [DataRow("sha-256=:not base64!:")]
    [DataRow("sha-256=AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=")]
    [DataRow("sha-512=:AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=:")]
    public void ParseSha256_InvalidHeader_ReturnsNull(string? header)
    {
        Assert.IsNull(ContentDigest.ParseSha256(header));
    }
}
