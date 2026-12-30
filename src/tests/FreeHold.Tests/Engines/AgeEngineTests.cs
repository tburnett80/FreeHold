using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using FreeHold.Core.Engines;

namespace FreeHold.Tests.Engines;

[TestClass]
[TestCategory("Unit")]
public sealed class AgeEngineTests
{
    private static readonly string Vectors = Path.Combine(AppContext.BaseDirectory, "Engines", "age-testdata");

    private readonly AgeEngine _age = new();

    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Token => TestContext.CancellationToken;

    public static IEnumerable<object[]> VectorNames() =>
        Directory.GetFiles(Vectors).Select(path => Path.GetFileName(path)!)
            .Where(name => name is not "README.txt" and not ".gitattributes").Order(StringComparer.Ordinal).Select(name => new object[] { name });

    [TestMethod]
    [DynamicData(nameof(VectorNames))]
    public void Reader_OfficialVector_EndsAsItSays(string name)
    {
        var vector = Vector.Load(name);

        var (result, plaintext) = AgeReader.Read(
            vector.File, vector.Identity is null ? new byte[32] : AgeReader.PrivateKey(vector.Identity));

        Assert.AreEqual(vector.Expect, result);
        if (result == AgeResult.Success)
        {
            Assert.AreEqual(vector.Payload, Convert.ToHexStringLower(SHA256.HashData(plaintext)));
        }
    }

    [TestMethod]
    [DynamicData(nameof(VectorNames))]
    public async Task ReadHeaderAsync_OfficialVector_TakesOnlySoundHeaders(string name)
    {
        var vector = Vector.Load(name);
        using var file = new MemoryStream(vector.File);

        var header = await _age.ReadHeaderAsync(file, Token);

        if (header is not null)
        {
            // What only the private key shows cannot be told: a share of low order, or a nonce cut short.
            Assert.IsTrue(
                vector.Expect != AgeResult.HeaderFailure || name is "x25519_identity" or "x25519_low_order"
                    or "stream_no_nonce" or "stream_short_nonce",
                "A damaged header was taken.");
            CollectionAssert.AreEqual(vector.File[..header.Length], header);
            Assert.AreEqual(header.Length, file.Position, "Some of the payload was read.");
        }
        else
        {
            // The server takes one X25519 stanza, as FreeHold's apps write it.
            var text = Encoding.Latin1.GetString(vector.File);
            Assert.IsTrue(
                vector.Expect != AgeResult.Success || text.Split("\n-> ").Length != 2
                    || !text.Contains("\n-> X25519 ", StringComparison.Ordinal),
                "A sound header was refused.");
        }
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(65_535)]
    [DataRow(65_536)]
    [DataRow(65_537)]
    [DataRow(131_072)]
    public async Task ReadHeaderAsync_FileFromTheApp_IsTakenAndOpens(int length)
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "Engines", "age-app");
        var identity = File.ReadAllLines(Path.Combine(folder, "test-key.txt"))
            .Single(line => line.StartsWith("AGE-SECRET-KEY-1", StringComparison.Ordinal));
        var file = await File.ReadAllBytesAsync(Path.Combine(folder, $"{length}.age"), Token);

        var header = await _age.ReadHeaderAsync(new MemoryStream(file), Token);
        var (result, content) = AgeReader.Read(file, AgeReader.PrivateKey(identity.Trim()));

        Assert.IsNotNull(header);
        Assert.AreEqual(AgeResult.Success, result);
        CollectionAssert.AreEqual(
            Enumerable.Range(0, length).Select(i => (byte)((i * 31) + (i >> 9))).ToArray(), content);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(65_535)]
    [DataRow(65_536)]
    [DataRow(65_537)]
    [DataRow(131_072)]
    [DataRow(200_000)]
    public async Task EncryptAsync_AnyLength_OpensWithTheKey(int length)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var content = RandomNumberGenerator.GetBytes(length);

        var sealedFile = await EncryptAsync(content, key);
        var (result, opened) = AgeReader.Read(sealedFile, key);

        Assert.AreEqual(AgeResult.Success, result);
        CollectionAssert.AreEqual(content, opened);
        Assert.AreEqual(
            AgeResult.NoMatch, AgeReader.Read(sealedFile, RandomNumberGenerator.GetBytes(32)).Result);
    }

    [TestMethod]
    public async Task EncryptAsync_Damaged_NeverOpens()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var sealedFile = await EncryptAsync("a few words"u8.ToArray(), key);

        for (var i = 0; i < sealedFile.Length; i++)
        {
            var changed = sealedFile.ToArray();
            changed[i] ^= 1;
            Assert.AreNotEqual(AgeResult.Success, AgeReader.Read(changed, key).Result, $"Byte {i} changed.");
            Assert.AreNotEqual(AgeResult.Success, AgeReader.Read(sealedFile[..i], key).Result, $"Cut at {i}.");
        }

        Assert.AreNotEqual(AgeResult.Success, AgeReader.Read([.. sealedFile, 0], key).Result);
    }

    [TestMethod]
    public async Task ReadHeaderAsync_Damaged_RefusesWithoutFailing()
    {
        var sealedFile = await EncryptAsync([1, 2, 3], RandomNumberGenerator.GetBytes(32));
        var header = await _age.ReadHeaderAsync(new MemoryStream(sealedFile), Token);
        Assert.IsNotNull(header);

        for (var i = 0; i < header.Length; i++)
        {
            Assert.IsNull(await _age.ReadHeaderAsync(new MemoryStream(header[..i]), Token), $"Cut at {i}.");
            var changed = header.ToArray();
            changed[i] = 0;
            Assert.IsFalse(_age.IsHeader(changed), $"Byte {i} zeroed.");
        }

        for (var i = 0; i < 500; i++)
        {
            Assert.IsNull(await _age.ReadHeaderAsync(new MemoryStream(RandomNumberGenerator.GetBytes(i)), Token));
        }
    }

    [TestMethod]
    public void IsRecipient_OneCharacterWrong_IsRefused()
    {
        var recipient = AgeReader.Recipient(AgeReader.PublicKey(RandomNumberGenerator.GetBytes(32)));
        Assert.IsTrue(_age.IsRecipient(recipient));

        for (var i = 0; i < recipient.Length; i++)
        {
            foreach (var other in "qpzry9x8gf2tvdw0s3jn54khce6mua7l1b".Where(other => other != recipient[i]))
            {
                Assert.IsFalse(_age.IsRecipient($"{recipient[..i]}{other}{recipient[(i + 1)..]}"));
            }
        }
    }

    [TestMethod]
    public async Task EncryptAsync_NotARecipient_Throws() =>
        await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => _age.EncryptAsync(new MemoryStream(), new MemoryStream(), "age1nope", Token));

    private async Task<byte[]> EncryptAsync(byte[] content, byte[] privateKey)
    {
        using var sealedFile = new MemoryStream();
        await _age.EncryptAsync(
            new MemoryStream(content), sealedFile, AgeReader.Recipient(AgeReader.PublicKey(privateKey)), Token);
        return sealedFile.ToArray();
    }

    // A vector is lines of "name: value", an empty line and the age file, which may be compressed.
    private sealed record Vector(AgeResult Expect, string Payload, string? Identity, byte[] File)
    {
        public static Vector Load(string name)
        {
            var bytes = System.IO.File.ReadAllBytes(Path.Combine(Vectors, name));
            var end = bytes.AsSpan().IndexOf("\n\n"u8);
            var fields = Encoding.UTF8.GetString(bytes, 0, end).Split('\n')
                .Select(line => line.Split(": ", 2))
                .ToLookup(pair => pair[0], pair => pair[1]);
            var file = bytes[(end + 2)..];
            if (fields["compressed"].Contains("zlib"))
            {
                using var unpacked = new MemoryStream();
                new ZLibStream(new MemoryStream(file), CompressionMode.Decompress).CopyTo(unpacked);
                file = unpacked.ToArray();
            }

            var expect = fields["expect"].Single() switch
            {
                "success" => AgeResult.Success,
                "header failure" => AgeResult.HeaderFailure,
                "no match" => AgeResult.NoMatch,
                "HMAC failure" => AgeResult.HmacFailure,
                "payload failure" => AgeResult.PayloadFailure,
                var other => throw new InvalidOperationException(other),
            };

            return new Vector(expect, fields["payload"].SingleOrDefault() ?? "", fields["identity"].FirstOrDefault(), file);
        }
    }
}
