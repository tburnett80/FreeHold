using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FreeHold.Api.Http;
using FreeHold.Core.Accessors;
using FreeHold.Core.Engines;
using FreeHold.Core.Managers;
using FreeHold.Tests.Accessors;
using FreeHold.Tests.Engines;
using Microsoft.Extensions.DependencyInjection;

namespace FreeHold.Tests.Api;

/// <summary>Turning encryption on, and replacing the key, through the real server, database and disk.</summary>
[TestClass]
[TestCategory("Integration")]
[DoNotParallelize] // The work on accounts covers everyone in the shared database.
public sealed class EncryptionTests
{
    private static readonly byte[] FirstPrivateKey = RandomNumberGenerator.GetBytes(32);
    private static readonly string FirstKey = AgeReader.Recipient(AgeReader.PublicKey(FirstPrivateKey));
    private const string SecondKey = "age18lzveln5tpcw9sxenaclxrlsv4kgmmw5rnqa057nw6cdhe59utestrjymj";
    private const string Name = "holiday-secret.jpg";

    private static readonly byte[] Picture = Encoding.UTF8.GetBytes("plaintext-picture-marker");
    private static readonly byte[] Small = Encoding.UTF8.GetBytes("plaintext-thumbnail-marker");
    private static readonly byte[] Contact = Encoding.UTF8.GetBytes("plaintext-contact-marker");

    private readonly string _subject = $"user-{Guid.NewGuid():N}";
    private TestServer _server = null!;
    private HttpClient _client = null!;

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    [TestInitialize]
    public async Task StartAsync()
    {
        if (TestDatabase.ConnectionString is null)
        {
            Assert.Inconclusive("No test database.");
        }

        _server = new TestServer { DatabaseConnection = TestDatabase.ConnectionString }
            .With("Database:Provider", TestDatabase.Provider.ToString());
        _client = _server.CreateClient(TestServer.CreateToken(_subject));
        await JsonAsync(await _client.GetAsync("/api/v1/account", Token));
    }

    [TestCleanup]
    public void Stop()
    {
        _client?.Dispose();
        _server?.Dispose();
    }

    [TestMethod]
    public async Task TurningOn_EncryptsWhatIsStored_AndLeavesNoPlaintext()
    {
        var (file, binned, record) = await StoreThingsAsync();
        var before = await JsonAsync(await _client.GetAsync("/api/v1/files/changes", Token));

        await TurnOnAsync(file, binned);

        await AssertSentAgainAsync(before, FirstKey, file, binned);
        var status = await StatusAsync();
        Assert.AreEqual("signing", status.GetProperty("state").GetString());
        Assert.AreEqual(0, status.GetProperty("filesRemaining").GetInt32());
        Assert.IsEmpty(status.GetProperty("failed").EnumerateArray().ToList());
        AssertNoPlaintext();
        await AssertNoPlaintextRowsAsync();
        var listed = (await JsonAsync(await _client.GetAsync("/api/v1/files", Token))).GetProperty("files")[0];
        Assert.AreEqual(FirstKey, listed.GetProperty("key").GetString());
        Assert.AreEqual(JsonValueKind.Null, listed.GetProperty("name").ValueKind);
        Assert.IsNotEmpty(listed.GetProperty("info").GetBytesFromBase64());
        await AssertStatusAsync(HttpStatusCode.Conflict, _client.GetAsync("/api/v1/sync/contacts", Token));
        using var download = await _client.GetAsync($"/api/v1/files/{file}", Token);
        Assert.AreEqual(FirstKey, download.Headers.GetValues("FreeHold-Key").Single());
        var stored = await download.Content.ReadAsByteArrayAsync(Token);
        Assert.AreSequenceEqual(SHA256.HashData(stored), listed.GetProperty("sha256").GetBytesFromBase64());

        // What the server encrypted opens with the user's key, and holds what was uploaded.
        Assert.AreSequenceEqual(Picture, Open(stored));
        var details = JsonDocument.Parse(Open(listed.GetProperty("info").GetBytesFromBase64())).RootElement;
        Assert.AreEqual(Name, details.GetProperty("name").GetString());
        Assert.AreEqual("holiday-folder", details.GetProperty("folder").GetString());
        var dated = (await JsonAsync(await _client.GetAsync("/api/v1/files/deleted", Token))).GetProperty("files")[0];
        var datedDetails = JsonDocument.Parse(Open(dated.GetProperty("info").GetBytesFromBase64())).RootElement;
        Assert.AreEqual(JsonValueKind.Null, datedDetails.GetProperty("folder").ValueKind, "Filed by date.");
        Assert.AreEqual(Convert.ToHexStringLower(SHA256.HashData(Picture)), details.GetProperty("sha256").GetString());

        await SignAsync();

        Assert.AreEqual("on", (await StatusAsync()).GetProperty("state").GetString());
        var changed = (await JsonAsync(await _client.GetAsync("/api/v1/sync/contacts", Token)))
            .GetProperty("records")[0];
        Assert.AreEqual(record, changed.GetProperty("id").GetGuid());
        Assert.AreEqual(Code('r'), changed.GetProperty("code").GetString());
        Assert.AreEqual(JsonValueKind.Null, changed.GetProperty("contentSha256").ValueKind);
    }

    [TestMethod]
    public async Task Encrypted_UploadsAndRecords_NeedTheKey()
    {
        await AssertStatusAsync(
            HttpStatusCode.NoContent,
            _client.PutAsJsonAsync("/api/v1/account/key", new { publicKey = FirstKey }, Token));
        var content = await EncryptAsync(Picture, FirstKey);

        await AssertRefusedAsync(await UploadAsync(Guid.NewGuid(), Picture, Name), "encryption_required");
        await AssertRefusedAsync(
            await UploadEncryptedAsync(Guid.NewGuid(), content, SecondKey), "wrong_key");
        await AssertRefusedAsync(
            await UploadEncryptedAsync(Guid.NewGuid(), content, FirstKey, name: Name), "details_not_allowed");
        await AssertRefusedAsync(
            await UploadEncryptedAsync(Guid.NewGuid(), Picture, FirstKey), "not_encrypted");

        var original = Guid.NewGuid();
        var edit = Guid.NewGuid();
        var newer = Guid.NewGuid();
        await AssertStatusAsync(HttpStatusCode.Created, UploadEncryptedAsync(original, content, FirstKey));
        await AssertStatusAsync(HttpStatusCode.OK, UploadEncryptedAsync(original, content, FirstKey));
        await AssertStatusAsync(
            HttpStatusCode.Created, UploadEncryptedAsync(edit, content, FirstKey, editOf: original));
        await AssertStatusAsync(
            HttpStatusCode.Created, UploadEncryptedAsync(newer, content, FirstKey, editOf: original));
        await AssertRefusedAsync(
            await UploadEncryptedAsync(Guid.NewGuid(), content, FirstKey, editOf: Guid.NewGuid()), "unknown_original");

        var binned = (await JsonAsync(await _client.GetAsync("/api/v1/files/deleted", Token))).GetProperty("files");
        Assert.AreEqual(edit, binned[0].GetProperty("id").GetGuid());

        var thumbnail = await EncryptAsync(Small, FirstKey);
        await AssertRefusedAsync(await ThumbnailAsync(original, thumbnail, FirstKey, null), "wrong_key");
        await AssertStatusAsync(HttpStatusCode.NoContent, ThumbnailAsync(original, thumbnail, FirstKey, Code('t')));
        await AssertStatusAsync(HttpStatusCode.NoContent, ThumbnailAsync(original, thumbnail, FirstKey, Code('u')));
        using var got = await _client.GetAsync($"/api/v1/files/{original}/thumbnail", Token);
        Assert.AreEqual(Code('u'), got.Headers.GetValues("FreeHold-Code").Single());

        var id = Guid.NewGuid();
        var secret = await EncryptAsync(Contact, FirstKey);
        await AssertRefusedAsync(await PutRecordAsync(id, Contact, null, null, null), "wrong_key");
        await AssertRefusedAsync(await PutRecordAsync(id, Contact, FirstKey, Code('r'), null), "not_encrypted");
        var added = await JsonAsync(await PutRecordAsync(id, secret, FirstKey, Code('r'), null));
        var version = added.GetProperty("version").GetInt64();
        using var delete = new HttpRequestMessage(
            HttpMethod.Delete, $"/api/v1/sync/contacts/{id}?editedAt=2030-01-02T00:00:00Z&baseVersion={version}");
        delete.Headers.Add("FreeHold-Key", FirstKey);
        delete.Headers.Add("FreeHold-Code", Code('d'));
        var deleted = await JsonAsync(await _client.SendAsync(delete, Token));
        Assert.AreEqual(Code('d'), deleted.GetProperty("deleteCode").GetString());
        Assert.AreEqual(Code('r'), deleted.GetProperty("code").GetString());
        await AssertStatusAsync(
            HttpStatusCode.NoContent, _client.DeleteAsync($"/api/v1/sync/contacts/deleted/{id}", Token));
        await AssertStatusAsync(
            HttpStatusCode.NotFound, _client.DeleteAsync($"/api/v1/sync/contacts/deleted/{id}", Token));
        await AssertStatusAsync(HttpStatusCode.NoContent, _client.DeleteAsync("/api/v1/files/deleted", Token));
    }

    [TestMethod]
    public async Task ReplacingTheKey_RewritesOnlyHeaders()
    {
        var (file, binned, _) = await StoreThingsAsync();
        await TurnOnAsync(file, binned);
        await SignAsync();
        var before = await DownloadAsync(file);
        var changes = await JsonAsync(await _client.GetAsync("/api/v1/files/changes", Token));

        await AssertStatusAsync(HttpStatusCode.Accepted, ReplaceAsync(SecondKey));
        await AssertRefusedAsync(await ReplaceAsync(FirstKey), "replacement_in_progress");
        var progress = await RewriteAsync(await ItemsAsync(), SecondKey);

        Assert.AreEqual(0, progress.GetProperty("filesRemaining").GetInt32());
        Assert.AreEqual(0, progress.GetProperty("thumbnailsRemaining").GetInt32());
        Assert.AreEqual(0, progress.GetProperty("recordsRemaining").GetInt32());
        Assert.IsEmpty(progress.GetProperty("skipped").EnumerateArray().ToList());
        Assert.AreEqual("on", (await StatusAsync()).GetProperty("state").GetString());
        var after = await DownloadAsync(file);
        Assert.AreSequenceEqual(Payload(before), Payload(after));
        Assert.IsFalse(before.AsSpan().SequenceEqual(after));
        await AssertRefusedAsync(await _client.GetAsync("/api/v1/account/key/replacement/items", Token), "not_replacing");
        var others = await JsonAsync(await _client.GetAsync("/api/v1/account/key/others", Token));
        Assert.AreEqual(0, others.GetProperty("files").GetArrayLength());
        await AssertSentAgainAsync(changes, SecondKey, file, binned);
    }

    [TestMethod]
    public async Task ReplacingTheKey_AThumbnailCanBeRemovedOrUploadedAnew()
    {
        var (file, binned, _) = await StoreThingsAsync();
        await TurnOnAsync(file, binned);
        await SignAsync();
        var path = $"/api/v1/files/{file}/thumbnail";
        var picture = await EncryptAsync(Small, FirstKey);
        await AssertStatusAsync(HttpStatusCode.NoContent, ThumbnailAsync(file, picture, FirstKey, Code('t')));
        await AssertStatusAsync(HttpStatusCode.Accepted, ReplaceAsync(SecondKey));

        await AssertStatusAsync(HttpStatusCode.NoContent, _client.DeleteAsync(path, Token));

        Assert.AreEqual(0, (await StatusAsync()).GetProperty("thumbnailsRemaining").GetInt32());
        await AssertStatusAsync(HttpStatusCode.NotFound, _client.GetAsync(path, Token));
        await AssertRefusedAsync(await _client.DeleteAsync(path, Token), "thumbnail_not_found");
        var fresh = await EncryptAsync(Small, SecondKey);
        await AssertStatusAsync(HttpStatusCode.NoContent, ThumbnailAsync(file, fresh, SecondKey, Code('v')));
        var progress = await RewriteAsync(await ItemsAsync(), SecondKey);
        Assert.AreEqual(0, progress.GetProperty("thumbnailsRemaining").GetInt32());
        Assert.AreEqual("on", (await StatusAsync()).GetProperty("state").GetString());
        Assert.AreSequenceEqual(fresh, await _client.GetByteArrayAsync(path, Token));
    }

    [TestMethod]
    public async Task CancellingAReplacement_AfterChangesMeanwhile_KeepsTheChanges()
    {
        var (file, binned, record) = await StoreThingsAsync();
        var (toBin, toErase) = (Guid.NewGuid(), Guid.NewGuid());
        await AssertStatusAsync(HttpStatusCode.Created, UploadAsync(toBin, [.. Picture, 2], "to-bin.jpg"));
        await AssertStatusAsync(HttpStatusCode.Created, UploadAsync(toErase, [.. Picture, 3], "to-erase.jpg"));
        await AssertStatusAsync(HttpStatusCode.NoContent, ThumbnailAsync(toBin, Small, null, null));
        await TurnOnAsync(file, binned, toBin, toErase);
        await SignAsync();
        var before = await DownloadAsync(file);
        var beforeBinning = await DownloadAsync(toBin);
        await AssertStatusAsync(HttpStatusCode.Accepted, ReplaceAsync(SecondKey));
        await RewriteAsync(await ItemsAsync(), SecondKey, records: false);

        // A thumbnail and a record get new content, one file goes to the bin and loses its thumbnail, and one is
        // erased.
        var picture = await EncryptAsync(Small, SecondKey);
        await AssertStatusAsync(HttpStatusCode.NoContent, ThumbnailAsync(file, picture, SecondKey, Code('v')));
        await AssertStatusAsync(
            HttpStatusCode.OK,
            PutRecordAsync(record, await EncryptAsync(Contact, SecondKey), SecondKey, Code('s'), null));
        await AssertStatusAsync(HttpStatusCode.NoContent, _client.DeleteAsync($"/api/v1/files/{toBin}/thumbnail", Token));
        await AssertStatusAsync(HttpStatusCode.NoContent, _client.DeleteAsync($"/api/v1/files/{toBin}", Token));
        await AssertStatusAsync(HttpStatusCode.NoContent, _client.DeleteAsync($"/api/v1/files/{toErase}", Token));
        await AssertStatusAsync(
            HttpStatusCode.NoContent, _client.DeleteAsync($"/api/v1/files/deleted/{toErase}", Token));

        await AssertStatusAsync(
            HttpStatusCode.Accepted, _client.DeleteAsync("/api/v1/account/key/replacement", Token));
        await ProcessAsync();

        Assert.AreEqual("on", (await StatusAsync()).GetProperty("state").GetString());
        Assert.AreSequenceEqual(before, await DownloadAsync(file));
        Assert.AreSequenceEqual(picture, await _client.GetByteArrayAsync($"/api/v1/files/{file}/thumbnail", Token));
        var listed = (await JsonAsync(await _client.GetAsync("/api/v1/files", Token))).GetProperty("files");
        CollectionAssert.AreEqual(
            new[] { file }, listed.EnumerateArray().Select(f => f.GetProperty("id").GetGuid()).ToArray());
        var bin = (await JsonAsync(await _client.GetAsync("/api/v1/files/deleted", Token))).GetProperty("files")
            .EnumerateArray().ToDictionary(f => f.GetProperty("id").GetGuid());
        CollectionAssert.AreEquivalent(new[] { binned, toBin }, bin.Keys.ToArray());
        Assert.AreEqual(FirstKey, bin[toBin].GetProperty("key").GetString());
        Assert.IsFalse(bin[toBin].GetProperty("hasThumbnail").GetBoolean());
        await AssertStatusAsync(
            HttpStatusCode.NoContent, _client.PostAsync($"/api/v1/files/{toBin}/restore", null, Token));
        Assert.AreSequenceEqual(beforeBinning, await DownloadAsync(toBin));
        var others = await JsonAsync(await _client.GetAsync("/api/v1/account/key/others", Token));
        var other = others.GetProperty("files").EnumerateArray().Single();
        Assert.AreEqual((file, SecondKey), (other.GetProperty("id").GetGuid(), other.GetProperty("key").GetString()));
        var changed = others.GetProperty("records").EnumerateArray().Single();
        Assert.AreEqual(record, changed.GetProperty("id").GetGuid());
    }

    [TestMethod]
    public async Task CancellingAReplacement_PutsTheOldHeadersBack()
    {
        var (file, binned, record) = await StoreThingsAsync();
        await TurnOnAsync(file, binned);
        await SignAsync();
        var before = await DownloadAsync(file);
        await AssertStatusAsync(HttpStatusCode.Accepted, ReplaceAsync(SecondKey));
        await RewriteAsync(await ItemsAsync(), SecondKey, records: false);
        var fresh = Guid.NewGuid();
        await AssertStatusAsync(
            HttpStatusCode.Created, UploadEncryptedAsync(fresh, await EncryptAsync(Picture, SecondKey), SecondKey));
        using (var delete = new HttpRequestMessage(
            HttpMethod.Delete, $"/api/v1/sync/contacts/{record}?editedAt=2030-01-02T00:00:00Z"))
        {
            delete.Headers.Add("FreeHold-Key", SecondKey);
            delete.Headers.Add("FreeHold-Code", Code('d'));
            await AssertStatusAsync(HttpStatusCode.OK, _client.SendAsync(delete, Token));
        }

        await AssertStatusAsync(
            HttpStatusCode.Accepted, _client.DeleteAsync("/api/v1/account/key/replacement", Token));
        await ProcessAsync();

        Assert.AreEqual("on", (await StatusAsync()).GetProperty("state").GetString());
        Assert.AreSequenceEqual(before, await DownloadAsync(file));
        var changed = (await JsonAsync(await _client.GetAsync("/api/v1/sync/contacts", Token)))
            .GetProperty("records")[0];
        Assert.AreEqual(JsonValueKind.Null, changed.GetProperty("deletedAt").ValueKind);
        var others = await JsonAsync(await _client.GetAsync("/api/v1/account/key/others", Token));
        Assert.AreEqual(fresh, others.GetProperty("files")[0].GetProperty("id").GetGuid());
    }

    [TestMethod]
    public async Task TurningOn_WithAFileGoneOrDamaged_ReportsItAndCarriesOn()
    {
        var gone = Guid.NewGuid();
        var damaged = Guid.NewGuid();
        var fine = Guid.NewGuid();
        await AssertStatusAsync(HttpStatusCode.Created, UploadAsync(gone, [1, 1, 1], "gone.bin"));
        await AssertStatusAsync(HttpStatusCode.Created, UploadAsync(damaged, [2, 2, 2], "damaged.bin"));
        await AssertStatusAsync(HttpStatusCode.Created, UploadAsync(fine, [3, 3, 3], "fine.bin"));
        File.Delete(Stored("gone.bin"));
        await File.WriteAllBytesAsync(Stored("damaged.bin"), [9, 9, 9], Token);

        await TurnOnAsync(gone, damaged, fine);

        var status = await StatusAsync();
        Assert.AreEqual("converting", status.GetProperty("state").GetString());
        Assert.AreEqual(2, status.GetProperty("filesRemaining").GetInt32());
        CollectionAssert.AreEquivalent(
            new[] { $"{gone} missing", $"{damaged} corrupt" },
            status.GetProperty("failed").EnumerateArray()
                .Select(f => $"{f.GetProperty("id").GetGuid()} {f.GetProperty("reason").GetString()}").ToArray());

        // Deleting them for good lets the rest finish.
        foreach (var id in new[] { gone, damaged })
        {
            await AssertStatusAsync(HttpStatusCode.NoContent, _client.DeleteAsync($"/api/v1/files/{id}", Token));
            await AssertStatusAsync(
                HttpStatusCode.NoContent, _client.DeleteAsync($"/api/v1/files/deleted/{id}", Token));
        }

        await ProcessAsync();

        Assert.AreEqual("on", (await StatusAsync()).GetProperty("state").GetString());
    }

    [TestMethod]
    public async Task Folders_AreEncryptedWithTheAccount_AndFollowTheKey()
    {
        var id = Guid.NewGuid();
        await AssertStatusAsync(
            HttpStatusCode.NoContent,
            _client.PutAsJsonAsync($"/api/v1/folders/{id}", new { path = "holiday-empty" }, Token));
        await AssertStatusAsync(
            HttpStatusCode.NoContent,
            _client.PutAsJsonAsync("/api/v1/account/key", new { publicKey = FirstKey }, Token));

        var sealedFolder = await FolderAsync();
        Assert.AreEqual(FirstKey, sealedFolder.GetProperty("key").GetString());
        Assert.AreEqual(JsonValueKind.Null, sealedFolder.GetProperty("path").ValueKind);
        var first = sealedFolder.GetProperty("info").GetBytesFromBase64();
        Assert.AreEqual("""{"path":"holiday-empty"}""", Encoding.UTF8.GetString(Open(first)));
        AssertNoPlaintext();
        Assert.AreEqual("on", (await StatusAsync()).GetProperty("state").GetString());
        await AssertRefusedAsync(
            await _client.PutAsJsonAsync($"/api/v1/folders/{id}", new { path = "x" }, Token), "encryption_required");
        await AssertRefusedAsync(
            await _client.PutAsJsonAsync($"/api/v1/folders/{id}", new { key = FirstKey, path = "x" }, Token),
            "details_not_allowed");
        await AssertRefusedAsync(
            await _client.PutAsJsonAsync($"/api/v1/folders/{id}", new { key = FirstKey, info = new byte[] { 1 } }, Token),
            "not_encrypted");

        // An app that would leave the name behind is turned away, and nothing changes.
        await AssertRefusedAsync(await ReplaceAsync(SecondKey), "app_update_needed");
        Assert.AreEqual("on", (await StatusAsync()).GetProperty("state").GetString());

        await AssertStatusAsync(
            HttpStatusCode.Accepted,
            _client.PostAsJsonAsync(
                "/api/v1/account/key/replacement", new { publicKey = SecondKey, folders = true }, Token));
        Assert.AreEqual(1, (await StatusAsync()).GetProperty("foldersRemaining").GetInt32());
        var listed = (await ItemsAsync()).GetProperty("folders").EnumerateArray().Single();
        var info = await EncryptAsync([7], SecondKey);
        var answer = await JsonAsync(await _client.PutAsJsonAsync(
            "/api/v1/account/key/replacement/items",
            new
            {
                key = SecondKey,
                folders = new[]
                {
                    new { id, sha256 = listed.GetProperty("sha256").GetString(), info },
                    new { id = Guid.NewGuid(), sha256 = (string?)Code('a'), info },
                },
            },
            Token));
        Assert.AreEqual(0, answer.GetProperty("foldersRemaining").GetInt32());
        Assert.AreEqual("folder", answer.GetProperty("skipped")[0].GetProperty("type").GetString());

        Assert.AreSequenceEqual(info, (await FolderAsync()).GetProperty("info").GetBytesFromBase64());
    }

    [TestMethod]
    public async Task CancellingAReplacement_PutsTheOldFolderNamesBack()
    {
        var id = Guid.NewGuid();
        var (file, binned, _) = await StoreThingsAsync();
        await AssertStatusAsync(
            HttpStatusCode.NoContent,
            _client.PutAsJsonAsync($"/api/v1/folders/{id}", new { path = "holiday-empty" }, Token));
        await TurnOnAsync(file, binned);
        await SignAsync();
        var before = (await FolderAsync()).GetProperty("info").GetBytesFromBase64();
        await AssertStatusAsync(
            HttpStatusCode.Accepted,
            _client.PostAsJsonAsync(
                "/api/v1/account/key/replacement", new { publicKey = SecondKey, folders = true }, Token));
        var listed = (await ItemsAsync()).GetProperty("folders").EnumerateArray().Single();
        await JsonAsync(await _client.PutAsJsonAsync(
            "/api/v1/account/key/replacement/items",
            new
            {
                key = SecondKey,
                folders = new[]
                {
                    new
                    {
                        id,
                        sha256 = listed.GetProperty("sha256").GetString(),
                        info = await EncryptAsync([7], SecondKey),
                    },
                },
            },
            Token));

        await AssertStatusAsync(
            HttpStatusCode.Accepted, _client.DeleteAsync("/api/v1/account/key/replacement", Token));
        await ProcessAsync();

        var folder = await FolderAsync();
        Assert.AreEqual(FirstKey, folder.GetProperty("key").GetString());
        Assert.AreSequenceEqual(before, folder.GetProperty("info").GetBytesFromBase64());
    }

    [TestMethod]
    public async Task Encrypted_DetailsChange_MovesTheFileAndKeepsItsContent()
    {
        await AssertStatusAsync(
            HttpStatusCode.NoContent,
            _client.PutAsJsonAsync("/api/v1/account/key", new { publicKey = FirstKey }, Token));
        var id = Guid.NewGuid();
        var content = await EncryptAsync(Picture, FirstKey);
        await AssertStatusAsync(HttpStatusCode.Created, UploadEncryptedAsync(id, content, FirstKey));
        var url = $"/api/v1/files/{id}/details";
        var info = await EncryptAsync([9], FirstKey);

        var changed = await JsonAsync(await _client.PutAsJsonAsync(url, new { key = FirstKey, info }, Token));

        Assert.AreSequenceEqual(info, changed.GetProperty("info").GetBytesFromBase64());
        Assert.AreSequenceEqual(content, await DownloadAsync(id));
        var stored = Directory.GetFiles(
            Path.Combine(_server.StorageRoot, "library"), "*.age", SearchOption.AllDirectories);
        Assert.HasCount(2, stored.Where(f => new FileInfo(f).Length > 0).ToList());
        await AssertRefusedAsync(
            await _client.PutAsJsonAsync(url, new { key = FirstKey, info, name = "x" }, Token), "details_not_allowed");
        await AssertRefusedAsync(
            await _client.PutAsJsonAsync(url, new { key = FirstKey, info = new byte[] { 1 } }, Token),
            "not_encrypted");
        await AssertRefusedAsync(
            await _client.PutAsJsonAsync(url, new { name = "x" }, Token), "encryption_required");
    }

    private async Task<JsonElement> FolderAsync() =>
        (await JsonAsync(await _client.GetAsync("/api/v1/folders", Token))).GetProperty("folders")[0];

    private static string Code(char letter) => new(Convert.ToHexStringLower([(byte)letter])[0], 64);

    private string Stored(string name) =>
        Directory.EnumerateFiles(_server.StorageRoot, name, SearchOption.AllDirectories).Single();

    private async Task AssertNoPlaintextRowsAsync()
    {
        using var scope = _server.Services.CreateScope();
        var user = await scope.ServiceProvider.GetRequiredService<IUserAccessor>()
            .FindAsync(TestServer.Issuer, _subject, Token);
        var rows = await scope.ServiceProvider.GetRequiredService<IFileIndexAccessor>().ListAllAsync(user!.Id, Token);
        var checksums = new[] { Picture, [.. Picture, 1] }.Select(b => Convert.ToHexStringLower(SHA256.HashData(b)));
        foreach (var row in rows)
        {
            Assert.AreEqual(("", "application/octet-stream", null), (row.Name, row.ContentType, row.TakenAt));
            Assert.DoesNotContain("holiday", row.Path ?? "");
            Assert.IsNull(row.ReplacedPath);
            Assert.DoesNotContain(Convert.ToHexStringLower(row.Sha256), checksums);
        }
    }

    private void AssertNoPlaintext()
    {
        foreach (var folder in Directory.EnumerateDirectories(_server.StorageRoot, "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain("holiday", folder);
        }

        foreach (var path in Directory.EnumerateFiles(_server.StorageRoot, "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain("holiday", path);
            byte[] content;
            try
            {
                content = File.ReadAllBytes(path);
            }
            catch (FileNotFoundException)
            {
                continue; // The server's cleaning of the bin, which runs alongside, removes a file of its own.
            }

            var text = Encoding.Latin1.GetString(content);
            Assert.DoesNotContain("marker", text, path);
            Assert.DoesNotContain("holiday", text, path);
        }
    }

    // A file, another in the bin, a thumbnail and a contact, all unencrypted.
    // Each file rewritten since an earlier list of changes is in the next one, with its new key.
    private async Task AssertSentAgainAsync(JsonElement earlier, string key, params Guid[] files)
    {
        var changes = await JsonAsync(await _client.GetAsync(
            $"/api/v1/files/changes?list={earlier.GetProperty("list").GetString()}"
                + $"&after={earlier.GetProperty("next").GetInt64()}",
            Token));
        var sent = changes.GetProperty("files").EnumerateArray()
            .ToDictionary(f => f.GetProperty("id").GetGuid(), f => f.GetProperty("key").GetString());

        Assert.AreSequenceEqual(files.Order(), sent.Keys.Order());
        Assert.IsTrue(sent.Values.All(k => k == key));
    }

    private async Task<(Guid File, Guid Binned, Guid Record)> StoreThingsAsync()
    {
        var file = Guid.NewGuid();
        var binned = Guid.NewGuid();
        var record = Guid.NewGuid();
        await AssertStatusAsync(HttpStatusCode.Created, UploadAsync(file, Picture, Name, "holiday-folder"));
        await AssertStatusAsync(HttpStatusCode.Created, UploadAsync(binned, [.. Picture, 1], "holiday-old.jpg"));
        await AssertStatusAsync(HttpStatusCode.NoContent, _client.DeleteAsync($"/api/v1/files/{binned}", Token));
        await AssertStatusAsync(HttpStatusCode.NoContent, ThumbnailAsync(file, Small, null, null));
        await AssertStatusAsync(HttpStatusCode.OK, PutRecordAsync(record, Contact, null, null, null));
        // A second device that had not seen the first change, so that a version is kept.
        await AssertStatusAsync(HttpStatusCode.OK, PutRecordAsync(record, [.. Contact, 2], null, null, null));
        return (file, binned, record);
    }

    private async Task TurnOnAsync(params Guid[] files)
    {
        await AssertStatusAsync(
            HttpStatusCode.NoContent,
            _client.PutAsJsonAsync(
                "/api/v1/files/content-tags",
                new { publicKey = FirstKey, tags = files.Select(id => new { id, contentTag = Code('c') }) },
                Token));
        await AssertStatusAsync(
            HttpStatusCode.Accepted,
            _client.PutAsJsonAsync("/api/v1/account/key", new { publicKey = FirstKey }, Token));
        await ProcessAsync();
    }

    private async Task ProcessAsync()
    {
        using var scope = _server.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IEncryptionManager>().ProcessPendingAsync(Token);
    }

    private async Task SignAsync()
    {
        var page = await JsonAsync(await _client.GetAsync("/api/v1/account/encryption/unsigned", Token));
        var codes = new
        {
            key = FirstKey,
            thumbnails = page.GetProperty("thumbnails").EnumerateArray().Select(t => new
            {
                fileId = t.GetProperty("fileId").GetGuid(),
                payloadSha256 = t.GetProperty("payloadSha256").GetString(),
                code = Code('t'),
            }),
            records = page.GetProperty("records").EnumerateArray().Select(r => new
            {
                kind = r.GetProperty("kind").GetString(),
                id = r.GetProperty("id").GetGuid(),
                payloadSha256 = r.GetProperty("payloadSha256").GetString(),
                code = Code('r'),
            }),
            replaced = page.GetProperty("replaced").EnumerateArray().Select(v => new
            {
                entryId = v.GetProperty("entryId").GetGuid(),
                payloadSha256 = v.GetProperty("payloadSha256").GetString(),
                code = Code('v'),
            }),
        };
        var answer = await JsonAsync(
            await _client.PutAsJsonAsync("/api/v1/account/encryption/codes", codes, Token));
        Assert.IsEmpty(answer.GetProperty("skipped").EnumerateArray().ToList());
    }

    private Task<HttpResponseMessage> ReplaceAsync(string key) =>
        _client.PostAsJsonAsync("/api/v1/account/key/replacement", new { publicKey = key }, Token);

    private async Task<JsonElement> ItemsAsync() =>
        await JsonAsync(await _client.GetAsync("/api/v1/account/key/replacement/items", Token));

    // What a device does, except that it cannot open anything here: each header is one of its own making.
    private async Task<JsonElement> RewriteAsync(JsonElement items, string key, bool records = true)
    {
        var header = Header(await EncryptAsync([], key));
        var info = await EncryptAsync([7], key);
        object Rewritten(JsonElement item, string name, Guid id) => new
        {
            kind = item.TryGetProperty("kind", out var kind) ? kind.GetString() : null,
            fileId = id,
            entryId = id,
            id,
            payloadSha256 = item.GetProperty(name).GetString(),
            headerSha256 = Convert.ToHexStringLower(SHA256.HashData(item.GetProperty("header").GetBytesFromBase64())),
            header,
            code = Code('n'),
        };
        var body = new
        {
            key,
            files = items.GetProperty("files").EnumerateArray().Select(f => new
            {
                id = f.GetProperty("id").GetGuid(),
                sha256 = f.GetProperty("sha256").GetString(),
                header,
                info,
                contentTag = Code('e'),
            }),
            thumbnails = items.GetProperty("thumbnails").EnumerateArray()
                .Select(t => Rewritten(t, "payloadSha256", t.GetProperty("fileId").GetGuid())),
            records = items.GetProperty("records").EnumerateArray().Where(_ => records)
                .Select(r => Rewritten(r, "payloadSha256", r.GetProperty("id").GetGuid())),
            replaced = items.GetProperty("replaced").EnumerateArray().Where(_ => records)
                .Select(v => Rewritten(v, "payloadSha256", v.GetProperty("entryId").GetGuid())),
        };
        return await JsonAsync(
            await _client.PutAsJsonAsync("/api/v1/account/key/replacement/items", body, Token));
    }

    private static byte[] Open(byte[] file)
    {
        var (result, plaintext) = AgeReader.Read(file, FirstPrivateKey);
        Assert.AreEqual(AgeResult.Success, result);
        return plaintext;
    }

    private static byte[] Header(byte[] file)
    {
        var end = file.AsSpan().IndexOf("\n--- "u8) + 1;
        return file[..(end + file.AsSpan(end).IndexOf((byte)'\n') + 1)];
    }

    private static byte[] Payload(byte[] file) => file[Header(file).Length..];

    private async Task<byte[]> EncryptAsync(byte[] content, string key)
    {
        using var plaintext = new MemoryStream(content);
        using var ciphertext = new MemoryStream();
        await new AgeEngine().EncryptAsync(plaintext, ciphertext, key, Token);
        return ciphertext.ToArray();
    }

    private async Task<byte[]> DownloadAsync(Guid id) =>
        await _client.GetByteArrayAsync($"/api/v1/files/{id}", Token);

    private async Task<JsonElement> StatusAsync() =>
        (await JsonAsync(await _client.GetAsync("/api/v1/account", Token))).GetProperty("encryption");

    private Task<HttpResponseMessage> UploadAsync(Guid id, byte[] bytes, string name, string? folder = null)
    {
        var request = Put($"/api/v1/files/{id}", bytes);
        if (folder is not null)
        {
            request.Headers.Add("FreeHold-Folder", folder);
        }

        request.Content!.Headers.TryAddWithoutValidation("Content-Disposition", $"attachment; filename={name}");
        return _client.SendAsync(request, Token);
    }

    private async Task<HttpResponseMessage> UploadEncryptedAsync(
        Guid id, byte[] bytes, string key, string? name = null, Guid? editOf = null)
    {
        var request = Put($"/api/v1/files/{id}", bytes);
        request.Headers.Add("FreeHold-Key", key);
        request.Headers.Add("FreeHold-Content-Tag", Code('c'));
        request.Headers.Add("FreeHold-Info", Convert.ToBase64String(await EncryptAsync([5], key)));
        if (name is not null)
        {
            request.Content!.Headers.TryAddWithoutValidation("Content-Disposition", $"attachment; filename={name}");
        }

        if (editOf is not null)
        {
            request.Headers.Add("FreeHold-Edit-Of", editOf.Value.ToString());
        }

        return await _client.SendAsync(request, Token);
    }

    private Task<HttpResponseMessage> ThumbnailAsync(Guid id, byte[] bytes, string? key, string? code)
    {
        var request = Put($"/api/v1/files/{id}/thumbnail", bytes);
        if (key is not null)
        {
            request.Headers.Add("FreeHold-Key", key);
        }

        if (code is not null)
        {
            request.Headers.Add("FreeHold-Code", code);
        }

        return _client.SendAsync(request, Token);
    }

    private static HttpRequestMessage Put(string path, byte[] bytes)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, path) { Content = new ByteArrayContent(bytes) };
        request.Headers.Add("Content-Digest", ContentDigest.Format(SHA256.HashData(bytes)));
        return request;
    }

    private Task<HttpResponseMessage> PutRecordAsync(
        Guid id, byte[] content, string? key, string? code, long? baseVersion) =>
        _client.PutAsJsonAsync(
            $"/api/v1/sync/contacts/{id}",
            new { content, editedAt = "2030-01-01T00:00:00Z", baseVersion, key, code },
            Token);

    private async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(Token);
            Assert.IsTrue(response.IsSuccessStatusCode || text.Contains("\"code\""), $"{response.StatusCode}: {text}");
            return JsonDocument.Parse(text).RootElement.Clone();
        }
    }

    private async Task AssertStatusAsync(HttpStatusCode expected, Task<HttpResponseMessage> call)
    {
        using var response = await call;
        Assert.AreEqual(expected, response.StatusCode, await response.Content.ReadAsStringAsync(Token));
    }

    private async Task AssertRefusedAsync(HttpResponseMessage response, string code) =>
        Assert.AreEqual(code, (await JsonAsync(response)).GetProperty("code").GetString());
}
