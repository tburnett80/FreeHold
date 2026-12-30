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
        // Not counting erased/, where the server's clean-up records what other tests on this database erased.
        var erased = Path.Combine(_server.StorageRoot, "erased") + Path.DirectorySeparatorChar;
        Assert.HasCount(3, Directory.GetFiles(_server.StorageRoot, "*", SearchOption.AllDirectories)
            .Where(f => !f.StartsWith(erased, StringComparison.Ordinal))
            .ToList());
    }

    private async Task<HttpStatusCode> UploadAsync(HttpClient client, Guid id, byte[] bytes, string? folder = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/files/{id}");
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.TryAddWithoutValidation("Content-Disposition", "attachment; filename=a.bin");
        request.Headers.TryAddWithoutValidation("Content-Digest", ContentDigest.Format(SHA256.HashData(bytes)));
        if (folder is not null)
        {
            request.Headers.Add("FreeHold-Folder", folder);
        }

        using var response = await client.SendAsync(request, TestContext.CancellationToken);
        return response.StatusCode;
    }

    [TestMethod]
    public async Task ChosenFolder_Uploaded_IsBrowsedAndSurvivesTheBin()
    {
        using var client = _server.CreateClient(TestServer.CreateToken(_subject));
        var id = Guid.NewGuid();
        var again = Guid.NewGuid();
        var bytes = RandomNumberGenerator.GetBytes(1000);

        Assert.AreEqual(HttpStatusCode.Created, await UploadAsync(client, id, bytes, "Family/Zo%C3%AB%20100%25"));
        Assert.AreEqual(HttpStatusCode.Created, await UploadAsync(client, again, bytes, "family/zo%C3%AB%20100%25"));

        var folders = await GetAsync(client, "/api/v1/files/folders");
        Assert.AreSequenceEqual(
            new[] { "Family", "Family/Zoë 100%" },
            folders.GetProperty("folders").EnumerateArray().Select(f => f.GetString()));
        var url = "/api/v1/files?folder=" + Uri.EscapeDataString("Family/Zoë 100%");
        var page = await GetAsync(client, url);
        Assert.AreSequenceEqual(
            new[] { id, again }, page.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("id").GetGuid()));
        Assert.IsEmpty((await GetAsync(client, "/api/v1/files?folder=Family")).GetProperty("files").EnumerateArray());
        var files = Directory.GetFiles(
            Path.Combine(_server.StorageRoot, "library"), "*", SearchOption.AllDirectories);
        Assert.AreSequenceEqual(
            new[] { "a (2).bin", "a.bin" }, files.Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal));

        await SendAsync(client, HttpMethod.Delete, $"/api/v1/files/{id}");
        await SendAsync(client, HttpMethod.Post, $"/api/v1/files/{id}/restore");
        Assert.AreSequenceEqual(
            bytes, await client.GetByteArrayAsync($"/api/v1/files/{id}", TestContext.CancellationToken));

        foreach (var file in new[] { id, again })
        {
            await SendAsync(client, HttpMethod.Delete, $"/api/v1/files/{file}");
            await SendAsync(client, HttpMethod.Delete, $"/api/v1/files/deleted/{file}");
        }

        Assert.IsEmpty((await GetAsync(client, "/api/v1/files/folders")).GetProperty("folders").EnumerateArray());
    }

    private Task<JsonElement> GetAsync(HttpClient client, string url) =>
        client.GetFromJsonAsync<JsonElement>(url, TestContext.CancellationToken);

    private async Task SendAsync(HttpClient client, HttpMethod method, string url)
    {
        using var request = new HttpRequestMessage(method, url);
        using var response = await client.SendAsync(request, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
    }
}
