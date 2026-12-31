using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FreeHold.Api.Http;
using FreeHold.Core.Managers;
using FreeHold.Tests.Accessors;
using Microsoft.Extensions.DependencyInjection;

namespace FreeHold.Tests.Api;

/// <summary>
/// Approval, administration, keys and sync through the whole server on the real database. The database is shared with
/// other tests and nothing can be deleted from it, so every test uses people of its own.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class AccountAndAdminTests : IDisposable
{
    private const string Key = "age1w6fv8tf4gzacq0qzpvawuekd3zr3yv35agxxuu2rczkaw0l5x8ks9a0ked";
    private const string OtherKey = "age18lzveln5tpcw9sxenaclxrlsv4kgmmw5rnqa057nw6cdhe59utestrjymj";

    private readonly string _admin = $"admin-{Guid.NewGuid():N}";
    private readonly string _user = $"user-{Guid.NewGuid():N}";
    private readonly List<TestServer> _servers = [];

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    public void Dispose() => _servers.ForEach(server => server.Dispose());

    [TestMethod]
    public async Task NewUser_WaitsUntilAnAdminApproves_AndIsBlockedOnceRemoved()
    {
        var server = Server();
        using var admin = Client(server, _admin);
        // Its own name too: the database keeps the people of earlier runs, and this one is looked up by name.
        var name = $"Pat {_user}";
        using var user = Client(server, _user, name: name, email: $"{_user}@example.test");

        await AssertRefusedAsync(await user.GetAsync("/api/v1/files", Token), "approval_pending");
        var id = await IdOfAsync(admin, name);
        Assert.AreEqual("pending", (await UserAsync(admin, id)).GetProperty("status").GetString());
        Assert.AreEqual($"{_user}@example.test", (await UserAsync(admin, id)).GetProperty("email").GetString());

        await AssertStatusAsync(HttpStatusCode.NoContent, admin.PostAsync($"/api/v1/admin/users/{id}/decline", null, Token));
        await AssertRefusedAsync(await user.GetAsync("/api/v1/files", Token), "access_declined");

        await AssertStatusAsync(HttpStatusCode.NoContent, admin.PostAsync($"/api/v1/admin/users/{id}/approve", null, Token));
        await AssertStatusAsync(HttpStatusCode.OK, user.GetAsync("/api/v1/files", Token));

        await AssertStatusAsync(HttpStatusCode.NoContent, admin.PostAsync($"/api/v1/admin/users/{id}/remove", null, Token));
        await AssertRefusedAsync(await user.GetAsync("/api/v1/files", Token), "access_removed");
        var removed = await UserAsync(admin, id);
        Assert.AreEqual("removed", removed.GetProperty("status").GetString());
        Assert.AreNotEqual(JsonValueKind.Null, removed.GetProperty("eraseAt").ValueKind);
        Assert.AreEqual("removed", (await JsonAsync(await user.GetAsync("/api/v1/account", Token))).GetProperty("status").GetString());
    }

    [TestMethod]
    public async Task AdminApi_AnyoneElse_IsRefused()
    {
        var server = Server();
        using var user = Client(server, _user);
        using var anonymous = server.CreateClient();

        foreach (var path in new[] { "overview", "users" })
        {
            await AssertRefusedAsync(await user.GetAsync($"/api/v1/admin/{path}", Token), "admin_required");
            await AssertStatusAsync(HttpStatusCode.Unauthorized, anonymous.GetAsync($"/api/v1/admin/{path}", Token));
        }

        await AssertRefusedAsync(
            await user.PostAsync($"/api/v1/admin/users/{Guid.NewGuid()}/approve", null, Token), "admin_required");
        await AssertRefusedAsync(
            await user.PutAsJsonAsync("/api/v1/admin/limits", new { storageLimitBytes = -1 }, Token), "admin_required");
    }

    [TestMethod]
    public async Task AdminByEmail_IsRecognisedOnlyWhenVerified_AndCannotBeRemoved()
    {
        var email = $"{_admin}@example.test";
        var server = Server(("Admin:Emails:0", email));
        using var unverified = Client(server, _user, email: email, verified: false);
        using var admin = Client(server, $"{_user}-boss", email: email.ToUpperInvariant(), name: _admin);

        await AssertRefusedAsync(await unverified.GetAsync("/api/v1/admin/users", Token), "admin_required");
        var account = await JsonAsync(await admin.GetAsync("/api/v1/account", Token));
        Assert.IsTrue(account.GetProperty("isAdmin").GetBoolean());
        Assert.AreEqual("approved", account.GetProperty("status").GetString());

        var id = await IdOfAsync(admin, _admin);
        await AssertRefusedAsync(
            await admin.PostAsync($"/api/v1/admin/users/{id}/remove", null, Token), "is_admin", HttpStatusCode.Conflict);
        await AssertRefusedAsync(
            await admin.PostAsync($"/api/v1/admin/users/{Guid.NewGuid()}/remove", null, Token),
            "user_not_found",
            HttpStatusCode.NotFound);
        await AssertRefusedAsync(
            await admin.PutAsJsonAsync($"/api/v1/admin/users/{Guid.NewGuid()}/limits", new { fileLimitBytes = 1 }, Token),
            "user_not_found",
            HttpStatusCode.NotFound);
    }

    [TestMethod]
    public async Task AdminByEmail_NoLongerVerified_CanBeRemovedAgain()
    {
        var server = Server(("Access:RequireApproval", "false"));
        using var admin = Client(server, _admin);
        using var verified = Client(server, _user, name: _user, email: $"{_user}@example.test");
        await AssertStatusAsync(HttpStatusCode.OK, verified.GetAsync("/api/v1/account", Token));
        var id = await IdOfAsync(admin, _user);
        using var without = Client(server, _user);
        await AssertStatusAsync(HttpStatusCode.OK, without.GetAsync("/api/v1/account", Token));
        Assert.AreEqual($"{_user}@example.test", (await UserAsync(admin, id)).GetProperty("email").GetString());

        using var unverified = Client(server, _user, email: $"{_user}@example.test", verified: false);
        await AssertStatusAsync(HttpStatusCode.OK, unverified.GetAsync("/api/v1/account", Token));

        Assert.AreEqual(JsonValueKind.Null, (await UserAsync(admin, id)).GetProperty("email").ValueKind);
    }

    [TestMethod]
    public async Task Limits_SetByAnAdmin_ApplyToUploads()
    {
        var server = Server(("Access:RequireApproval", "false"));
        using var admin = Client(server, _admin);
        using var user = Client(server, _user, name: _user);
        await AssertStatusAsync(HttpStatusCode.OK, user.GetAsync("/api/v1/account", Token));
        var id = await IdOfAsync(admin, _user);

        await AssertStatusAsync(HttpStatusCode.NoContent, admin.PutAsJsonAsync(
            $"/api/v1/admin/users/{id}/limits", new { storageLimitBytes = 10, fileLimitBytes = 8 }, Token));
        await AssertStatusAsync(HttpStatusCode.RequestEntityTooLarge, UploadAsync(user, new byte[9]));
        await AssertStatusAsync(HttpStatusCode.Created, UploadAsync(user, new byte[8]));
        await AssertStatusAsync(HttpStatusCode.InsufficientStorage, UploadAsync(user, new byte[3]));

        var listed = await UserAsync(admin, id);
        Assert.AreEqual(1, listed.GetProperty("files").GetInt64());
        Assert.AreEqual(8, listed.GetProperty("usedBytes").GetInt64());
        var overview = await JsonAsync(await admin.GetAsync("/api/v1/admin/overview", Token));
        Assert.IsGreaterThanOrEqualTo(1L, overview.GetProperty("files").GetInt64());
        Assert.IsGreaterThan(0L, overview.GetProperty("diskFreeBytes").GetInt64());
        Assert.IsFalse(overview.GetProperty("diskFull").GetBoolean());

        // No limit of their own again, then none at all.
        await AssertStatusAsync(HttpStatusCode.NoContent, admin.PutAsJsonAsync(
            $"/api/v1/admin/users/{id}/limits", new { storageLimitBytes = -1, fileLimitBytes = -1 }, Token));
        await AssertStatusAsync(HttpStatusCode.Created, UploadAsync(user, new byte[50]));
        var account = await JsonAsync(await user.GetAsync("/api/v1/account", Token));
        Assert.AreEqual(JsonValueKind.Null, account.GetProperty("limitBytes").ValueKind);
        Assert.AreEqual(58, account.GetProperty("usedBytes").GetInt64());
        await AssertStatusAsync(HttpStatusCode.BadRequest, admin.PutAsJsonAsync(
            $"/api/v1/admin/users/{id}/limits", new { storageLimitBytes = -2 }, Token));
    }

    [TestMethod]
    [DoNotParallelize] // Everyone's limits are shared by every test on this database.
    public async Task ServerLimits_SetByAnAdmin_ReplaceTheSettings()
    {
        var server = Server(("Access:RequireApproval", "false"));
        using var admin = Client(server, _admin);
        const long huge = 1L << 50;

        try
        {
            for (var round = 0; round < 2; round++)
            {
                await AssertStatusAsync(HttpStatusCode.NoContent, admin.PutAsJsonAsync(
                    "/api/v1/admin/limits", new { storageLimitBytes = huge, fileLimitBytes = huge }, Token));
            }

            var overview = await JsonAsync(await admin.GetAsync("/api/v1/admin/overview", Token));
            Assert.AreEqual(huge, overview.GetProperty("storageLimitBytes").GetInt64());
            Assert.AreEqual(huge, overview.GetProperty("fileLimitBytes").GetInt64());
            Assert.AreEqual(huge, overview.GetProperty("setLimits").GetProperty("storageLimitBytes").GetInt64());
        }
        finally
        {
            await AssertStatusAsync(HttpStatusCode.NoContent, admin.PutAsJsonAsync(
                "/api/v1/admin/limits", new { }, Token));
        }

        // Nothing set: the settings apply, and the overview says nothing is set.
        {
            var overview = await JsonAsync(await admin.GetAsync("/api/v1/admin/overview", Token));
            Assert.AreEqual(
                JsonValueKind.Null, overview.GetProperty("setLimits").GetProperty("storageLimitBytes").ValueKind);
        }
    }

    [TestMethod]
    public async Task Key_IsStoredOnceForAnEmptyAccount()
    {
        var server = Server(("Access:RequireApproval", "false"));
        using var user = Client(server, _user);

        await AssertRefusedAsync(await user.GetAsync("/api/v1/account/key", Token), "no_key", HttpStatusCode.NotFound);
        await AssertRefusedAsync(
            await user.PutAsJsonAsync("/api/v1/account/key", new { publicKey = "AGE-SECRET-KEY-1" }, Token),
            "invalid_key",
            HttpStatusCode.BadRequest);
        await AssertStatusAsync(
            HttpStatusCode.NoContent, user.PutAsJsonAsync("/api/v1/account/key", new { publicKey = Key }, Token));
        await AssertStatusAsync(
            HttpStatusCode.NoContent, user.PutAsJsonAsync("/api/v1/account/key", new { publicKey = Key }, Token));
        await AssertRefusedAsync(
            await user.PutAsJsonAsync("/api/v1/account/key", new { publicKey = OtherKey }, Token),
            "key_exists",
            HttpStatusCode.Conflict);
        var stored = await JsonAsync(await user.GetAsync("/api/v1/account/key", Token));
        Assert.AreEqual(Key, stored.GetProperty("publicKey").GetString());
    }

    [TestMethod]
    public async Task Key_AccountWithFiles_NeedsContentTags_AndContentTagsAreReturned()
    {
        var server = Server(("Access:RequireApproval", "false"));
        using var user = Client(server, _user);
        var tag = new string('a', 64);

        await AssertStatusAsync(HttpStatusCode.BadRequest, UploadAsync(user, [1], "ABC"));
        var uploaded = await JsonAsync(await UploadAsync(user, [1], tag));
        Assert.AreEqual(tag, uploaded.GetProperty("contentTag").GetString());
        var listed = await JsonAsync(await user.GetAsync("/api/v1/files", Token));
        Assert.AreEqual(tag, listed.GetProperty("files")[0].GetProperty("contentTag").GetString());

        await AssertRefusedAsync(
            await user.PutAsJsonAsync("/api/v1/account/key", new { publicKey = Key }, Token),
            "content_tags_missing",
            HttpStatusCode.Conflict);
    }

    [TestMethod]
    public async Task Retention_SetByTheUser_DecidesWhenTheBinIsErased()
    {
        var server = Server(("Access:RequireApproval", "false"));
        using var user = Client(server, _user);
        var id = Guid.NewGuid();
        await AssertStatusAsync(HttpStatusCode.Created, UploadAsync(user, [1, 2], id: id));
        await AssertStatusAsync(HttpStatusCode.NoContent, user.DeleteAsync($"/api/v1/files/{id}", Token));

        await AssertStatusAsync(HttpStatusCode.NoContent, user.PutAsJsonAsync(
            "/api/v1/account/settings", new { deletedRetentionDays = 2 }, Token));
        var file = (await JsonAsync(await user.GetAsync("/api/v1/files/deleted", Token))).GetProperty("files")[0];

        Assert.AreEqual(
            TimeSpan.FromDays(2),
            file.GetProperty("eraseAt").GetDateTimeOffset() - file.GetProperty("deletedAt").GetDateTimeOffset());
        await AssertStatusAsync(HttpStatusCode.BadRequest, user.PutAsJsonAsync(
            "/api/v1/account/settings", new { deletedRetentionDays = 0 }, Token));
    }

    [TestMethod]
    public async Task RemovedUser_DataIsErasedAfterItsRetention()
    {
        var server = Server(("Access:RequireApproval", "false"), ("Access:RemovedRetentionDays", "0"));
        using var admin = Client(server, _admin);
        using var user = Client(server, _user, name: _user);
        var file = Guid.NewGuid();
        var record = Guid.NewGuid();
        await AssertStatusAsync(HttpStatusCode.Created, UploadAsync(user, [1, 2, 3], id: file));
        await AssertStatusAsync(HttpStatusCode.OK, PutRecordAsync(user, "contacts", record, "Sam", DateTimeOffset.UtcNow));
        var id = await IdOfAsync(admin, _user);

        await AssertStatusAsync(HttpStatusCode.NoContent, admin.PostAsync($"/api/v1/admin/users/{id}/remove", null, Token));
        using (var scope = server.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IFileManager>().EraseExpiredAsync(Token);
        }

        var erased = await UserAsync(admin, id);
        Assert.AreEqual(0, erased.GetProperty("usedBytes").GetInt64());
        await AssertStatusAsync(HttpStatusCode.NoContent, admin.PostAsync($"/api/v1/admin/users/{id}/approve", null, Token));
        await AssertStatusAsync(HttpStatusCode.NotFound, user.GetAsync($"/api/v1/files/{file}", Token));
        var changes = await JsonAsync(await user.GetAsync("/api/v1/sync/contacts", Token));
        Assert.AreEqual("", changes.GetProperty("records")[0].GetProperty("content").GetString());
    }

    // As after a database was restored without the files of its time.
    [TestMethod]
    public async Task Sync_ContentFileGone_IsSaidToBeMissing_AndCanBeSentAgain()
    {
        var server = Server(("Access:RequireApproval", "false"));
        using var user = Client(server, _user);
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var first = await JsonAsync(await PutRecordAsync(user, "contacts", id, "one", now));
        await JsonAsync(await PutRecordAsync(user, "contacts", id, "two", now));
        var records = Path.Combine(server.StorageRoot, "records");
        Assert.IsEmpty(Directory.GetFiles(Path.Combine(server.StorageRoot, "pending")));
        foreach (var path in Directory.GetFiles(records, "*", SearchOption.AllDirectories))
        {
            File.Delete(path);
        }

        var lost = (await JsonAsync(await user.GetAsync("/api/v1/sync/contacts", Token))).GetProperty("records")[0];
        var kept = (await JsonAsync(await user.GetAsync("/api/v1/sync/contacts/replaced", Token)))
            .GetProperty("records")[0];

        foreach (var record in new[] { lost, kept })
        {
            Assert.IsTrue(record.GetProperty("contentMissing").GetBoolean());
            Assert.AreEqual(JsonValueKind.Null, record.GetProperty("content").ValueKind);
        }

        Assert.IsFalse(first.GetProperty("contentMissing").GetBoolean());
        var repaired = await JsonAsync(await PutRecordAsync(
            user, "contacts", id, "two", now, lost.GetProperty("version").GetInt64()));
        Assert.IsFalse(repaired.GetProperty("contentMissing").GetBoolean());
        Assert.IsGreaterThan(lost.GetProperty("version").GetInt64(), repaired.GetProperty("version").GetInt64());
    }

    // What an app holds from before the database was rebuilt or restored.
    [TestMethod]
    public async Task Sync_PositionTheServerCannotHaveGiven_IsToldToStartAgain()
    {
        var server = Server(("Access:RequireApproval", "false"));
        using var user = Client(server, _user);
        var added = await JsonAsync(
            await PutRecordAsync(user, "contacts", Guid.NewGuid(), "one", DateTimeOffset.UtcNow));
        var last = added.GetProperty("version").GetInt64();
        var all = await JsonAsync(await user.GetAsync("/api/v1/sync/contacts", Token));
        var list = all.GetProperty("list").GetString();
        var files = await JsonAsync(await user.GetAsync("/api/v1/files/changes", Token));
        Assert.AreEqual(files.GetProperty("list").GetString(), list);

        // Events have none, and a position from the contacts is still one the server gave.
        var events = await JsonAsync(await user.GetAsync($"/api/v1/sync/events?list={list}&after={last}", Token));
        Assert.AreEqual(last, events.GetProperty("next").GetInt64());

        foreach (var query in new[] { "list=another", $"list=another&after={last}", $"after={last}",
            $"list={list}&after={last + 1}" })
        {
            using var response = await user.GetAsync($"/api/v1/sync/contacts?{query}", Token);
            Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode, query);
            Assert.AreEqual("list_reset", (await JsonAsync(response)).GetProperty("code").GetString(), query);
        }
    }

    [TestMethod]
    public async Task Sync_ChangesAndDeletes_ReachTheOtherDevice_AndTheLastEditWins()
    {
        var server = Server(("Access:RequireApproval", "false"));
        using var user = Client(server, _user);
        var id = Guid.NewGuid();
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        var empty = await JsonAsync(await user.GetAsync("/api/v1/sync/events", Token));
        Assert.AreEqual(0, empty.GetProperty("records").GetArrayLength());

        var added = await JsonAsync(await PutRecordAsync(user, "contacts", id, "one", start));
        var first = added.GetProperty("version").GetInt64();
        var again = await JsonAsync(await PutRecordAsync(user, "contacts", id, "one", start));
        Assert.AreEqual(first, again.GetProperty("version").GetInt64());
        var later = await JsonAsync(
            await PutRecordAsync(user, "contacts", id, "three", start.AddMinutes(20), first));
        var second = later.GetProperty("version").GetInt64();
        Assert.IsGreaterThan(first, second);

        // A device that had not seen that wins, as it synced last, and what it replaced is kept.
        var stale = await JsonAsync(await PutRecordAsync(user, "contacts", id, "two", start.AddMinutes(10), first));
        Assert.IsGreaterThan(second, stale.GetProperty("version").GetInt64());
        var kept = (await JsonAsync(await user.GetAsync("/api/v1/sync/contacts/replaced", Token)))
            .GetProperty("records");
        Assert.AreEqual("three", Encoding.UTF8.GetString(kept[0].GetProperty("content").GetBytesFromBase64()));
        Assert.AreEqual(
            Convert.ToHexStringLower(SHA256.HashData("three"u8)), kept[0].GetProperty("contentSha256").GetString());
        var entry = kept[0].GetProperty("entryId").GetGuid();
        await AssertStatusAsync(
            HttpStatusCode.NoContent, user.DeleteAsync($"/api/v1/sync/contacts/replaced/{entry}", Token));
        await AssertStatusAsync(
            HttpStatusCode.NotFound, user.DeleteAsync($"/api/v1/sync/contacts/replaced/{entry}", Token));
        second = stale.GetProperty("version").GetInt64();

        await AssertStatusAsync(HttpStatusCode.OK, PutRecordAsync(user, "contacts", Guid.NewGuid(), "other", start));
        var list = empty.GetProperty("list").GetString();
        var page = await JsonAsync(
            await user.GetAsync($"/api/v1/sync/contacts?list={list}&after={first}&limit=1", Token));
        Assert.IsTrue(page.GetProperty("more").GetBoolean());
        Assert.AreEqual(second, page.GetProperty("next").GetInt64());

        var editedAt = Uri.EscapeDataString(start.AddMinutes(30).ToString("O"));
        var deleted = await JsonAsync(await user.DeleteAsync(
            $"/api/v1/sync/contacts/{id}?editedAt={editedAt}&baseVersion={second}", Token));
        Assert.AreNotEqual(JsonValueKind.Null, deleted.GetProperty("deletedAt").ValueKind);
        Assert.AreEqual("two"u8.ToArray().Length, deleted.GetProperty("content").GetBytesFromBase64().Length);
        var restored = await JsonAsync(await PutRecordAsync(
            user, "contacts", id, "three", start.AddMinutes(40), deleted.GetProperty("version").GetInt64()));
        Assert.AreEqual(JsonValueKind.Null, restored.GetProperty("deletedAt").ValueKind);

        await AssertStatusAsync(HttpStatusCode.NotFound, user.DeleteAsync(
            $"/api/v1/sync/contacts/{Guid.NewGuid()}?editedAt={editedAt}", Token));
        await AssertStatusAsync(HttpStatusCode.BadRequest, PutRecordAsync(user, "contacts", id, "", start));
        await AssertStatusAsync(HttpStatusCode.NotFound, user.GetAsync("/api/v1/sync/notes", Token));
        await AssertRefusedAsync(
            await user.PutAsJsonAsync($"/api/v1/sync/contacts/{id}", new { content = new byte[] { 1 } }, Token),
            "missing_edit_time",
            HttpStatusCode.BadRequest);
    }

    [TestMethod]
    public async Task Sync_ContentThatArrivedDifferent_IsNotStored()
    {
        var server = Server(("Access:RequireApproval", "false"));
        using var user = Client(server, _user);
        var path = $"/api/v1/sync/contacts/{Guid.NewGuid()}";
        var sent = Convert.ToHexStringLower(SHA256.HashData("Ada"u8));
        Task<HttpResponseMessage> Put(string content, string digest) => user.PutAsJsonAsync(
            path,
            new { content = Encoding.UTF8.GetBytes(content), editedAt = DateTimeOffset.UtcNow, contentSha256 = digest },
            Token);

        await AssertRefusedAsync(await Put("Adb", sent), "content_mismatch", HttpStatusCode.BadRequest);
        await AssertRefusedAsync(
            await Put("Ada", sent.ToUpperInvariant()), "invalid_digest", HttpStatusCode.BadRequest);
        var none = await JsonAsync(await user.GetAsync("/api/v1/sync/contacts", Token));
        var stored = await JsonAsync(await Put("Ada", sent));

        Assert.AreEqual(0, none.GetProperty("records").GetArrayLength());
        Assert.AreEqual(sent, stored.GetProperty("contentSha256").GetString());
    }

    [TestMethod]
    public async Task Sync_OverTheLimits_IsRefused()
    {
        var server = Server(
            ("Access:RequireApproval", "false"), ("Storage:MaxUserBytes", "6"), ("Sync:MaxRecordBytes", "4"));
        using var user = Client(server, _user);
        var now = DateTimeOffset.UtcNow;

        await AssertStatusAsync(
            HttpStatusCode.RequestEntityTooLarge, PutRecordAsync(user, "events", Guid.NewGuid(), "12345", now));
        await AssertStatusAsync(HttpStatusCode.OK, PutRecordAsync(user, "events", Guid.NewGuid(), "1234", now));
        await AssertStatusAsync(
            HttpStatusCode.InsufficientStorage, PutRecordAsync(user, "events", Guid.NewGuid(), "123", now));
    }

    // A contact with a full-size photo.
    [TestMethod]
    public async Task Sync_ARecordOfTenMegabytes_GoesThereAndBack()
    {
        var server = Server(("Access:RequireApproval", "false"));
        using var user = Client(server, _user);
        var now = DateTimeOffset.UtcNow;
        var largest = new string('x', 10 * 1024 * 1024);
        var id = Guid.NewGuid();

        var stored = await JsonAsync(await PutRecordAsync(user, "contacts", id, largest, now));
        var again = await JsonAsync(await PutRecordAsync(user, "contacts", id, largest, now));
        await AssertStatusAsync(
            HttpStatusCode.RequestEntityTooLarge,
            PutRecordAsync(user, "contacts", Guid.NewGuid(), largest + "x", now));
        await JsonAsync(await PutRecordAsync(user, "contacts", Guid.NewGuid(), "small", now));
        var page = await JsonAsync(await user.GetAsync("/api/v1/sync/contacts", Token));

        Assert.AreEqual(largest.Length, stored.GetProperty("content").GetBytesFromBase64().Length);
        var sent = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(largest)));
        Assert.AreEqual(sent, stored.GetProperty("contentSha256").GetString());
        Assert.AreEqual(sent, page.GetProperty("records")[0].GetProperty("contentSha256").GetString());
        Assert.AreEqual(stored.GetProperty("version").GetInt64(), again.GetProperty("version").GetInt64());
        Assert.AreEqual(1, page.GetProperty("records").GetArrayLength());
        Assert.IsTrue(page.GetProperty("more").GetBoolean());
    }

    [TestMethod]
    public async Task AdminPage_IsServedWithoutSignIn_AndOnlyTalksToTheProvider()
    {
        var server = Server(("Admin:ClientId", "freehold-admin"));
        using var client = server.CreateClient();

        using var page = await client.GetAsync("/admin/", Token);
        var signIn = await JsonAsync(await client.GetAsync("/api/v1/admin/sign-in", Token));

        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("cannot download their files", await client.GetStringAsync("/admin/admin.js", Token));
        Assert.Contains("FreeHold admin", await page.Content.ReadAsStringAsync(Token));
        Assert.Contains(
            "connect-src 'self' https://issuer.test;",
            page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.AreEqual(TestServer.Issuer, signIn.GetProperty("authority").GetString());
        Assert.AreEqual("freehold-admin", signIn.GetProperty("clientId").GetString());
        Assert.Contains("href=\"../favicon.ico\"", await page.Content.ReadAsStringAsync(Token));
        using var icon = await client.GetAsync("/favicon.ico", Token);
        Assert.AreEqual(HttpStatusCode.OK, icon.StatusCode);
        Assert.AreEqual("image/x-icon", icon.Content.Headers.ContentType?.MediaType);
        foreach (var file in new[] { "admin.js", "admin.css", "theme.js", "sha256.js" })
        {
            await AssertStatusAsync(HttpStatusCode.OK, client.GetAsync($"/admin/{file}", Token));
        }
    }

    [TestMethod]
    public void Server_WithNoAdminNamed_DoesNotStart()
    {
        using var server = new TestServer().With("Access:RequireApproval", "true");

        var failure = Assert.ThrowsExactly<InvalidOperationException>(() => server.CreateClient());

        Assert.Contains("No admin is named", failure.Message);
    }

    [TestMethod]
    public async Task Changes_AreSentOnce_InPages_WithErasedFilesNamedOnly()
    {
        var server = Server(("Access:RequireApproval", "false"));
        using var user = Client(server, _user);
        var kept = Guid.NewGuid();
        var erased = Guid.NewGuid();

        var empty = await JsonAsync(await user.GetAsync("/api/v1/files/changes", Token));
        var list = empty.GetProperty("list").GetString();
        Assert.AreEqual((0, 0L, false, 0L), Summary(empty));

        await AssertStatusAsync(HttpStatusCode.Created, UploadAsync(user, [1], id: kept));
        await AssertStatusAsync(HttpStatusCode.Created, UploadAsync(user, [2], id: erased));
        var first = await JsonAsync(await user.GetAsync($"/api/v1/files/changes?list={list}&after=0&limit=1", Token));
        Assert.AreEqual((1, 1L, true, 2L), Summary(first));
        Assert.AreEqual(kept, first.GetProperty("files")[0].GetProperty("id").GetGuid());
        var second = await JsonAsync(await user.GetAsync($"/api/v1/files/changes?list={list}&after=1&limit=1", Token));
        Assert.AreEqual((1, 2L, false, 2L), Summary(second));
        var unchanged = await JsonAsync(await user.GetAsync($"/api/v1/files/changes?list={list}&after=2", Token));
        Assert.AreEqual((0, 2L, false, 2L), Summary(unchanged));

        await AssertStatusAsync(HttpStatusCode.NoContent, user.DeleteAsync($"/api/v1/files/{erased}", Token));
        var binned = await JsonAsync(await user.GetAsync($"/api/v1/files/changes?list={list}&after=2", Token));
        Assert.AreEqual(1L, binned.GetProperty("liveCount").GetInt64());
        Assert.AreNotEqual(JsonValueKind.Null, binned.GetProperty("files")[0].GetProperty("deletedAt").ValueKind);

        // The time it is erased at is part of what a client keeps, so a new retention sends the file again.
        var after = binned.GetProperty("next").GetInt64();
        await AssertStatusAsync(HttpStatusCode.NoContent, user.PutAsJsonAsync(
            "/api/v1/account/settings", new { deletedRetentionDays = 2 }, Token));
        var retimed = await JsonAsync(
            await user.GetAsync($"/api/v1/files/changes?list={list}&after={after}", Token));
        var entry = retimed.GetProperty("files")[0];
        Assert.AreEqual(
            TimeSpan.FromDays(2),
            entry.GetProperty("eraseAt").GetDateTimeOffset() - entry.GetProperty("deletedAt").GetDateTimeOffset());

        after = retimed.GetProperty("next").GetInt64();
        await AssertStatusAsync(HttpStatusCode.NoContent, user.DeleteAsync($"/api/v1/files/deleted/{erased}", Token));
        var gone = (await JsonAsync(await user.GetAsync($"/api/v1/files/changes?list={list}&after={after}", Token)))
            .GetProperty("files")[0];
        Assert.AreSequenceEqual(new[] { "id", "erased" }, gone.EnumerateObject().Select(p => p.Name));
        Assert.AreEqual(erased, gone.GetProperty("id").GetGuid());
        Assert.IsTrue(gone.GetProperty("erased").GetBoolean());

        foreach (var query in new[] { "list=another&after=0", "after=1", $"list={list}&after=1000000" })
        {
            await AssertRefusedAsync(
                await user.GetAsync($"/api/v1/files/changes?{query}", Token), "list_reset", HttpStatusCode.Conflict);
        }

        foreach (var query in new[] { "after=-1", "limit=0", "limit=501" })
        {
            await AssertStatusAsync(HttpStatusCode.BadRequest, user.GetAsync($"/api/v1/files/changes?{query}", Token));
        }

        static (int Files, long Next, bool More, long Live) Summary(JsonElement page) =>
            (page.GetProperty("files").GetArrayLength(), page.GetProperty("next").GetInt64(),
                page.GetProperty("more").GetBoolean(), page.GetProperty("liveCount").GetInt64());
    }

    private TestServer Server(params (string Setting, string Value)[] settings)
    {
        var server = new TestServer { DatabaseConnection = TestDatabase.ConnectionString }
            .With("Database:Provider", TestDatabase.Provider.ToString())
            .With("Access:RequireApproval", "true")
            .With("Admin:Subjects:0", _admin);
        foreach (var (setting, value) in settings)
        {
            server.With(setting, value);
        }

        _servers.Add(server);
        return server;
    }

    private static HttpClient Client(
        TestServer server, string subject, string? name = null, string? email = null, bool verified = true) =>
        server.CreateClient(TestServer.CreateToken(subject, name: name, email: email, emailVerified: verified));

    private Task<HttpResponseMessage> UploadAsync(
        HttpClient client, byte[] bytes, string? contentTag = null, Guid? id = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/files/{id ?? Guid.NewGuid()}")
        {
            Content = new ByteArrayContent(bytes),
        };
        request.Headers.Add("Content-Digest", ContentDigest.Format(SHA256.HashData(bytes)));
        request.Content.Headers.TryAddWithoutValidation("Content-Disposition", "attachment; filename=a.bin");
        if (contentTag is not null)
        {
            request.Headers.Add("FreeHold-Content-Tag", contentTag);
        }

        return client.SendAsync(request, Token);
    }

    private Task<HttpResponseMessage> PutRecordAsync(
        HttpClient client, string kind, Guid id, string content, DateTimeOffset editedAt, long? baseVersion = null) =>
        client.PutAsJsonAsync(
            $"/api/v1/sync/{kind}/{id}",
            new { content = System.Text.Encoding.UTF8.GetBytes(content), editedAt, baseVersion },
            Token);

    private async Task<Guid> IdOfAsync(HttpClient admin, string name)
    {
        var users = await JsonAsync(await admin.GetAsync("/api/v1/admin/users", Token));
        return users.EnumerateArray()
            .Single(u => u.GetProperty("name").GetString() == name)
            .GetProperty("id").GetGuid();
    }

    private async Task<JsonElement> UserAsync(HttpClient admin, Guid id)
    {
        var users = await JsonAsync(await admin.GetAsync("/api/v1/admin/users", Token));
        return users.EnumerateArray().Single(u => u.GetProperty("id").GetGuid() == id);
    }

    private async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Token));
        return document.RootElement.Clone();
    }

    private static async Task AssertStatusAsync(HttpStatusCode expected, Task<HttpResponseMessage> call)
    {
        using var response = await call;
        Assert.AreEqual(expected, response.StatusCode);
    }

    private async Task AssertRefusedAsync(
        HttpResponseMessage response, string code, HttpStatusCode status = HttpStatusCode.Forbidden)
    {
        Assert.AreEqual(status, response.StatusCode);
        Assert.AreEqual(code, (await JsonAsync(response)).GetProperty("code").GetString());
    }
}
