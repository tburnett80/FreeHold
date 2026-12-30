using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FreeHold.Api.Http;
using FreeHold.Tests.Accessors;

namespace FreeHold.Tests.Api;

/// <summary>Thumbnails from HTTP to disk and database, with nothing mocked.</summary>
[TestClass]
[TestCategory("Integration")]
public sealed class ThumbnailEndpointTests : IDisposable
{
    private readonly TestServer _server = new TestServer { DatabaseConnection = TestDatabase.ConnectionString }
        .With("Database:Provider", TestDatabase.Provider.ToString())
        .With("Storage:MaxThumbnailBytes", "1000")
        .With("Storage:MaxFileBytes", "500000")
        .With("Storage:MaxUserBytes", "10");

    private readonly HttpClient _owner;
    private readonly Guid _id = Guid.NewGuid();

    public ThumbnailEndpointTests() =>
        _owner = _server.CreateClient(TestServer.CreateToken(Guid.NewGuid().ToString()));

    public required TestContext TestContext { get; set; }

    public void Dispose()
    {
        _owner.Dispose();
        _server.Dispose();
    }

    [TestMethod]
    public async Task Thumbnail_OfAStoredFile_IsKeptUntilTheFileIsErased()
    {
        var thumbnail = RandomNumberGenerator.GetBytes(1000);
        await UploadFileAsync(_owner);
        Assert.IsFalse(await HasThumbnailAsync("/api/v1/files"));

        // The file fills the limit of 10 bytes, so this shows that the thumbnail does not count.
        using var stored = await PutAsync(_owner, thumbnail);
        using var download = await GetAsync(_owner);

        Assert.AreEqual(HttpStatusCode.NoContent, stored.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, download.StatusCode);
        Assert.AreEqual("application/octet-stream", download.Content.Headers.ContentType?.MediaType);
        Assert.AreSequenceEqual(
            thumbnail, await download.Content.ReadAsByteArrayAsync(TestContext.CancellationToken));
        Assert.IsTrue(await HasThumbnailAsync("/api/v1/files"));

        using var deleted = await _owner.DeleteAsync($"/api/v1/files/{_id}", TestContext.CancellationToken);
        using var fromTheBin = await GetAsync(_owner);
        Assert.AreEqual(HttpStatusCode.OK, fromTheBin.StatusCode);
        Assert.IsTrue(await HasThumbnailAsync("/api/v1/files/deleted"));

        using var erased = await _owner.DeleteAsync(
            $"/api/v1/files/deleted/{_id}", TestContext.CancellationToken);
        using var after = await GetAsync(_owner);
        using var late = await PutAsync(_owner, thumbnail);

        Assert.AreEqual(HttpStatusCode.NotFound, after.StatusCode);
        await AssertRefusedAsync(late, HttpStatusCode.NotFound, "file_not_found");
        Assert.IsFalse(Directory.Exists(Path.Combine(_server.StorageRoot, "thumbnails"))
            && Directory.EnumerateFiles(
                Path.Combine(_server.StorageRoot, "thumbnails"), "*", SearchOption.AllDirectories).Any());
    }

    [TestMethod]
    public async Task Thumbnail_OfAnotherUsersFile_CannotBeReadOrWritten()
    {
        using var other = _server.CreateClient(TestServer.CreateToken(Guid.NewGuid().ToString()));
        await UploadFileAsync(_owner);
        using var stored = await PutAsync(_owner, [1, 2, 3]);
        // Known to the server, with a file of their own, but not this one.
        using var own = await UploadAsync(other, Guid.NewGuid(), [1]);

        using var read = await GetAsync(other);
        using var written = await PutAsync(other, [4, 5, 6]);

        await AssertRefusedAsync(read, HttpStatusCode.NotFound, "thumbnail_not_found");
        await AssertRefusedAsync(written, HttpStatusCode.NotFound, "file_not_found");
        Assert.AreSequenceEqual(
            new byte[] { 1, 2, 3 },
            await _owner.GetByteArrayAsync($"/api/v1/files/{_id}/thumbnail", TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task Thumbnail_WithoutAToken_IsRefused()
    {
        using var client = _server.CreateClient(null);

        using var read = await GetAsync(client);
        using var written = await PutAsync(client, [1]);

        Assert.AreEqual(HttpStatusCode.Unauthorized, read.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, written.StatusCode);
    }

    [TestMethod]
    public async Task Put_OverTheLimit_IsRefusedWithTheLimit()
    {
        await UploadFileAsync(_owner);

        using var response = await PutAsync(_owner, new byte[1001]);

        var problem = await AssertRefusedAsync(
            response, HttpStatusCode.RequestEntityTooLarge, "thumbnail_too_large");
        Assert.AreEqual(1000, problem.GetProperty("limitBytes").GetInt64());
    }

    [TestMethod]
    [DataRow("empty", "empty_thumbnail")]
    [DataRow("bad digest", "invalid_digest")]
    [DataRow("wrong digest", "content_mismatch")]
    public async Task Put_Invalid_IsRefusedAndNothingStored(string fault, string code)
    {
        await UploadFileAsync(_owner);
        var digest = fault switch
        {
            "bad digest" => "nonsense",
            "wrong digest" => ContentDigest.Format(new byte[32]),
            _ => null,
        };

        using var response = await PutAsync(_owner, fault == "empty" ? [] : [1], digest);
        using var read = await GetAsync(_owner);

        await AssertRefusedAsync(response, HttpStatusCode.BadRequest, code);
        Assert.AreEqual(HttpStatusCode.NotFound, read.StatusCode);
    }

    [TestMethod]
    public async Task Put_NoLength_IsRefused()
    {
        using var request = Request([1], null);
        request.Content!.Headers.ContentLength = null;
        request.Headers.TransferEncodingChunked = true;

        using var response = await _owner.SendAsync(request, TestContext.CancellationToken);

        await AssertRefusedAsync(response, HttpStatusCode.LengthRequired, "length_required");
    }

    private async Task UploadFileAsync(HttpClient client)
    {
        using var response = await UploadAsync(client, _id, new byte[10]);
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
    }

    private async Task<HttpResponseMessage> UploadAsync(HttpClient client, Guid id, byte[] bytes)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/files/{id}");
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.TryAddWithoutValidation("Content-Disposition", "attachment; filename=a.bin");
        request.Headers.TryAddWithoutValidation("Content-Digest", ContentDigest.Format(SHA256.HashData(bytes)));
        return await client.SendAsync(request, TestContext.CancellationToken);
    }

    private HttpRequestMessage Request(byte[] bytes, string? digest)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/files/{_id}/thumbnail")
        {
            Content = new ByteArrayContent(bytes),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        request.Headers.TryAddWithoutValidation(
            "Content-Digest", digest ?? ContentDigest.Format(SHA256.HashData(bytes)));
        return request;
    }

    private async Task<HttpResponseMessage> PutAsync(HttpClient client, byte[] bytes, string? digest = null)
    {
        using var request = Request(bytes, digest);
        return await client.SendAsync(request, TestContext.CancellationToken);
    }

    private Task<HttpResponseMessage> GetAsync(HttpClient client) =>
        client.GetAsync($"/api/v1/files/{_id}/thumbnail", TestContext.CancellationToken);

    private async Task<bool> HasThumbnailAsync(string list)
    {
        var page = await _owner.GetFromJsonAsync<JsonElement>(list, TestContext.CancellationToken);
        return page.GetProperty("files").EnumerateArray().Single().GetProperty("hasThumbnail").GetBoolean();
    }

    private async Task<JsonElement> AssertRefusedAsync(
        HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.AreEqual(status, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.CancellationToken);
        Assert.AreEqual(code, problem.GetProperty("code").GetString());
        return problem;
    }
}
