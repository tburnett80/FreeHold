using System.Globalization;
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

    [TestMethod]
    public async Task File_SentInPieces_IsStoredWithTheLastOne()
    {
        using var client = _server.CreateClient(TestServer.CreateToken(_subject));
        var id = Guid.NewGuid();
        var bytes = RandomNumberGenerator.GetBytes(10_000);

        using (var first = await PieceAsync(client, id, bytes, 0, 4000, "/"))
        {
            Assert.AreEqual(HttpStatusCode.NoContent, first.StatusCode);
            Assert.AreEqual("4000", first.Headers.GetValues("Upload-Offset").Single());
        }

        using (var past = await PieceAsync(client, id, bytes, 4000, 6000, "/", wholeLength: 9000))
        {
            await RefusedAsync(past, HttpStatusCode.BadRequest, "invalid_offset");
        }

        using (var wrong = await PieceAsync(client, id, bytes, 5000, 1000, "/"))
        {
            await RefusedAsync(wrong, HttpStatusCode.Conflict, "offset_mismatch");
        }

        using (var last = await PieceAsync(client, id, bytes, 4000, 6000, "/"))
        {
            Assert.AreEqual(HttpStatusCode.Created, last.StatusCode);
        }

        Assert.AreSequenceEqual(
            bytes, await client.GetByteArrayAsync($"/api/v1/files/{id}", TestContext.CancellationToken));
        var top = (await GetAsync(client, "/api/v1/files?folder=%2F")).GetProperty("files").EnumerateArray().Single();
        Assert.AreEqual("/", top.GetProperty("folder").GetString());
    }

    [TestMethod]
    public async Task File_RenamedAndMoved_KeepsItsContentAndGivesUpItsOldPlace()
    {
        using var client = _server.CreateClient(TestServer.CreateToken(_subject));
        using var other = _server.CreateClient(TestServer.CreateToken(Guid.NewGuid().ToString()));
        var id = Guid.NewGuid();
        var bytes = RandomNumberGenerator.GetBytes(1000);
        Assert.AreEqual(HttpStatusCode.Created, await UploadAsync(client, id, bytes, "Family"));
        var cursor = await GetAsync(client, "/api/v1/files/changes");

        var renamed = await DetailsAsync(client, id, new { name = "b.bin" });
        Assert.AreEqual(("b.bin", "Family"), Place(renamed));
        var moved = await DetailsAsync(client, id, new { folder = "Work/Old" });
        Assert.AreEqual(("b.bin", "Work/Old"), Place(moved));
        Assert.AreEqual(("b.bin", "Work/Old"), Place(await DetailsAsync(client, id, new { })));
        var top = await DetailsAsync(client, id, new { name = "2024", folder = "/" });
        Assert.AreEqual(("2024", "/"), Place(top));

        var stored = Directory.GetFiles(
            Path.Combine(_server.StorageRoot, "library"), "*", SearchOption.AllDirectories);
        Assert.AreEqual("_2024", Path.GetFileName(stored.Single()));
        Assert.AreSequenceEqual(
            bytes, await client.GetByteArrayAsync($"/api/v1/files/{id}", TestContext.CancellationToken));
        var changes = await GetAsync(
            client,
            $"/api/v1/files/changes?list={cursor.GetProperty("list").GetString()}"
                + $"&after={cursor.GetProperty("next").GetInt64()}");
        Assert.AreEqual(id, changes.GetProperty("files").EnumerateArray().Single().GetProperty("id").GetGuid());

        await DetailsRefusedAsync(client, id, new { folder = "a/.." }, HttpStatusCode.BadRequest, "invalid_folder");
        await DetailsRefusedAsync(client, id, new { name = " " }, HttpStatusCode.BadRequest, "invalid_name");
        await DetailsRefusedAsync(
            client, id, new { key = "age1nobody", info = new byte[] { 1 } }, HttpStatusCode.Conflict, "wrong_key");
        await DetailsRefusedAsync(
            client, id, new { info = new byte[20_000] }, HttpStatusCode.BadRequest, "invalid_info");
        await DetailsRefusedAsync(other, id, new { name = "c" }, HttpStatusCode.NotFound, "file_not_found");
        await SendAsync(client, HttpMethod.Delete, $"/api/v1/files/{id}");
        await DetailsRefusedAsync(client, id, new { name = "c" }, HttpStatusCode.NotFound, "file_not_found");
    }

    [TestMethod]
    public async Task Folder_Created_IsKeptWhileEmptyForItsOwnerOnly()
    {
        using var client = _server.CreateClient(TestServer.CreateToken(_subject));
        using var other = _server.CreateClient(TestServer.CreateToken(Guid.NewGuid().ToString()));
        var id = Guid.NewGuid();
        var url = $"/api/v1/folders/{id}";

        foreach (var path in new[] { "Family/Scans", "Family/Papers" })
        {
            using var saved = await client.PutAsJsonAsync(url, new { path }, TestContext.CancellationToken);
            Assert.AreEqual(HttpStatusCode.NoContent, saved.StatusCode);
        }

        var stored = (await GetAsync(client, "/api/v1/folders")).GetProperty("folders").EnumerateArray().Single();
        Assert.AreEqual((id, "Family/Papers"), (stored.GetProperty("id").GetGuid(), stored.GetProperty("path").GetString()));
        var listed = await GetAsync(client, "/api/v1/files/folders");
        Assert.AreSequenceEqual(
            new[] { "Family", "Family/Papers" },
            listed.GetProperty("folders").EnumerateArray().Select(f => f.GetString()));
        Assert.IsEmpty((await GetAsync(other, "/api/v1/folders")).GetProperty("folders").EnumerateArray());

        foreach (var (body, status, code) in new (object, HttpStatusCode, string)[]
        {
            (new { path = "/" }, HttpStatusCode.BadRequest, "invalid_folder"),
            (new { }, HttpStatusCode.BadRequest, "invalid_folder"),
            (new { key = "age1nobody" }, HttpStatusCode.Conflict, "wrong_key"),
            (new { info = new byte[20_000] }, HttpStatusCode.BadRequest, "invalid_info"),
        })
        {
            using var refused = await client.PutAsJsonAsync(url, body, TestContext.CancellationToken);
            await RefusedAsync(refused, status, code);
        }

        using (var denied = await other.DeleteAsync(url, TestContext.CancellationToken))
        {
            await RefusedAsync(denied, HttpStatusCode.NotFound, "folder_not_found");
        }

        await SendAsync(client, HttpMethod.Delete, url);
        Assert.IsEmpty((await GetAsync(client, "/api/v1/folders")).GetProperty("folders").EnumerateArray());
    }

    private static (string?, string?) Place(JsonElement file) =>
        (file.GetProperty("name").GetString(), file.GetProperty("folder").GetString());

    private async Task<JsonElement> DetailsAsync(HttpClient client, Guid id, object body)
    {
        using var response = await client.PutAsJsonAsync(
            $"/api/v1/files/{id}/details", body, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.CancellationToken);
    }

    private async Task DetailsRefusedAsync(
        HttpClient client, Guid id, object body, HttpStatusCode status, string code)
    {
        using var response = await client.PutAsJsonAsync(
            $"/api/v1/files/{id}/details", body, TestContext.CancellationToken);
        await RefusedAsync(response, status, code);
    }

    private async Task RefusedAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.AreEqual(status, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.CancellationToken);
        Assert.AreEqual(code, problem.GetProperty("code").GetString());
    }

    private async Task<HttpResponseMessage> PieceAsync(
        HttpClient client, Guid id, byte[] bytes, int offset, int length, string folder, int? wholeLength = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/files/{id}");
        request.Content = new ByteArrayContent(bytes, offset, length);
        request.Content.Headers.TryAddWithoutValidation("Content-Disposition", "attachment; filename=a.bin");
        request.Headers.TryAddWithoutValidation("Content-Digest", ContentDigest.Format(SHA256.HashData(bytes)));
        request.Headers.Add("Upload-Offset", offset.ToString(CultureInfo.InvariantCulture));
        request.Headers.Add("Upload-Length", (wholeLength ?? bytes.Length).ToString(CultureInfo.InvariantCulture));
        request.Headers.Add("FreeHold-Folder", folder);
        return await client.SendAsync(request, TestContext.CancellationToken);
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
