using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FreeHold.Api.Http;
using FreeHold.Tests.Accessors;

namespace FreeHold.Tests.Api;

/// <summary>HTTP to disk and database, with nothing mocked.</summary>
[TestClass]
[TestCategory("Integration")]
public sealed class FullStackTests : IDisposable
{
    private readonly string _subject = Guid.NewGuid().ToString();

    private readonly TestServer _server = new TestServer { DatabaseConnection = TestDatabase.ConnectionString }
        .With("Database:Provider", TestDatabase.Provider.ToString())
        .With("Storage:MaxFileBytes", "500000")
        .With("Storage:MaxUserBytes", "1000000");

    public required TestContext TestContext { get; set; }

    public void Dispose() => _server.Dispose();

    [TestMethod]
    public async Task File_Uploaded_IsListedAndDownloadedUnchangedByItsOwnerOnly()
    {
        var bytes = RandomNumberGenerator.GetBytes(400_000);
        var id = Guid.NewGuid();
        using var owner = _server.CreateClient(TestServer.CreateToken(_subject));
        using var other = _server.CreateClient(TestServer.CreateToken(Guid.NewGuid().ToString()));

        Assert.AreEqual(HttpStatusCode.Created, await UploadAsync(owner, id, bytes));
        Assert.AreEqual(HttpStatusCode.OK, await UploadAsync(owner, id, bytes));

        var page = await owner.GetFromJsonAsync<JsonElement>("/api/v1/files", TestContext.CancellationToken);
        Assert.AreEqual(id, page.GetProperty("files").EnumerateArray().Single().GetProperty("id").GetGuid());
        Assert.AreSequenceEqual(
            bytes, await owner.GetByteArrayAsync($"/api/v1/files/{id}", TestContext.CancellationToken));

        using var denied = await other.GetAsync($"/api/v1/files/{id}", TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.NotFound, denied.StatusCode);
    }

    [TestMethod]
    public async Task Uploads_AtTheSameTime_StopAtTheUserLimitAndLeaveNothingExtra()
    {
        using var client = _server.CreateClient(TestServer.CreateToken(_subject));

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(
            _ => UploadAsync(client, Guid.NewGuid(), RandomNumberGenerator.GetBytes(300_000))));

        Assert.AreEqual(3, results.Count(r => r == HttpStatusCode.Created));
        Assert.AreEqual(5, results.Count(r => r == HttpStatusCode.InsufficientStorage));
        Assert.HasCount(3, Directory.GetFiles(_server.StorageRoot, "*", SearchOption.AllDirectories));
    }

    private async Task<HttpStatusCode> UploadAsync(HttpClient client, Guid id, byte[] bytes)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/files/{id}");
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.TryAddWithoutValidation("Content-Disposition", "attachment; filename=a.bin");
        request.Headers.TryAddWithoutValidation("Content-Digest", ContentDigest.Format(SHA256.HashData(bytes)));
        using var response = await client.SendAsync(request, TestContext.CancellationToken);
        return response.StatusCode;
    }
}
