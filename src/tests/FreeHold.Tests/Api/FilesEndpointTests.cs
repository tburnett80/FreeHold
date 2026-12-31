using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FreeHold.Api.Http;
using FreeHold.Core.Accessors;
using Moq;

namespace FreeHold.Tests.Api;

[TestClass]
[TestCategory("Integration")]
public sealed class FilesEndpointTests : IDisposable
{
    private readonly TestServer _server = new TestServer()
        .With("Storage:MaxFileBytes", "500000")
        .With("Storage:MaxUserBytes", "1000000");

    // What the mocked database was asked to keep, by user and id
    private readonly ConcurrentDictionary<(long User, Guid Id), FileRecord> _files = new();

    public FilesEndpointTests()
    {
        SetUser("subject-1", 1);
        SetUser("subject-2", 2);
        _server.Index.Setup(i => i.FindAsync(It.IsAny<long>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long user, Guid id, CancellationToken _) => _files.GetValueOrDefault((user, id)));
        _server.Index.Setup(i => i.AddAsync(
                It.IsAny<long>(), It.IsAny<FileRecord>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long user, FileRecord file, long _, CancellationToken _) =>
                _files.TryAdd((user, file.PublicId), file) ? AddFileOutcome.Added : AddFileOutcome.IdAlreadyUsed);
        _server.Index.Setup(i => i.ListAsync(
                It.IsAny<long>(), It.IsAny<Guid?>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long user, Guid? _, int _, string? _, CancellationToken _) =>
                [.. _files.Where(f => f.Key.User == user).Select(f => f.Value)]);
    }

    public required TestContext TestContext { get; set; }

    public void Dispose() => _server.Dispose();

    [TestMethod]
    public async Task Upload_ThenListAndDownload_ReturnsIdenticalFile()
    {
        const string name = "Zoë's vidéo 🎬.mov";
        var bytes = RandomNumberGenerator.GetBytes(400_000);
        var id = Guid.NewGuid();
        using var client = Client();

        using var upload = await UploadAsync(client, id, bytes, name, "video/quicktime");
        using var list = await client.GetAsync("/api/v1/files", TestContext.CancellationToken);
        using var download = await client.GetAsync($"/api/v1/files/{id}", TestContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.Created, upload.StatusCode);
        var listed = (await ReadJsonAsync(list)).GetProperty("files")[0];
        Assert.AreEqual(id, listed.GetProperty("id").GetGuid());
        Assert.AreEqual(name, listed.GetProperty("name").GetString());
        Assert.AreSequenceEqual(SHA256.HashData(bytes), listed.GetProperty("sha256").GetBytesFromBase64());
        Assert.IsFalse(listed.TryGetProperty("storageKey", out _));

        Assert.AreEqual(HttpStatusCode.OK, download.StatusCode);
        Assert.AreSequenceEqual(bytes, await download.Content.ReadAsByteArrayAsync(TestContext.CancellationToken));
        Assert.AreEqual("video/quicktime", download.Content.Headers.ContentType?.MediaType);
        Assert.AreEqual(name, download.Content.Headers.ContentDisposition?.FileNameStar);
        Assert.AreEqual(bytes.Length, download.Content.Headers.ContentLength);
        Assert.AreEqual(
            ContentDigest.Format(SHA256.HashData(bytes)),
            download.Headers.Concat(download.Content.Headers).Single(h => h.Key == "Content-Digest").Value.Single());
    }

    [TestMethod]
    public async Task Upload_EmptyFile_IsStored()
    {
        using var client = Client();

        using var response = await UploadAsync(client, Guid.NewGuid(), []);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
    }

    [TestMethod]
    public async Task Upload_Repeated_IsStoredOnce()
    {
        var id = Guid.NewGuid();
        using var client = Client();

        using var first = await UploadAsync(client, id, [1, 2, 3]);
        using var second = await UploadAsync(client, id, [1, 2, 3]);

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.HasCount(1, StoredFiles());
    }

    [TestMethod]
    public async Task Upload_SameIdDifferentContent_KeepsTheOriginal()
    {
        var id = Guid.NewGuid();
        using var client = Client();

        using var first = await UploadAsync(client, id, [1, 2, 3]);
        using var second = await UploadAsync(client, id, [4, 5, 6]);

        await AssertRefusedAsync(second, HttpStatusCode.Conflict, "id_in_use");
        Assert.AreSequenceEqual(
            new byte[] { 1, 2, 3 },
            await client.GetByteArrayAsync($"/api/v1/files/{id}", TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task Upload_SameIdAtTheSameTime_StoresOneAndLeavesNothingBehind()
    {
        var id = Guid.NewGuid();
        var bytes = RandomNumberGenerator.GetBytes(100_000);
        using var client = Client();

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => UploadAsync(client, id, bytes)));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.HasCount(1, StoredFiles());
        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    [TestMethod]
    public async Task Upload_WrongChecksum_IsRefusedAndRemoved()
    {
        using var client = Client();

        using var response = await UploadAsync(
            client, Guid.NewGuid(), [1, 2, 3], digest: ContentDigest.Format(new byte[32]));

        await AssertRefusedAsync(response, HttpStatusCode.BadRequest, "content_mismatch");
        Assert.IsEmpty(StoredFiles());
        Assert.IsEmpty(_files);
    }

    [TestMethod]
    public async Task Upload_OverFileLimit_IsRefusedWithTheLimit()
    {
        using var client = Client();

        using var response = await UploadAsync(client, Guid.NewGuid(), new byte[500_001]);

        var problem = await AssertRefusedAsync(
            response, HttpStatusCode.RequestEntityTooLarge, "file_too_large");
        Assert.AreEqual(500_000, problem.GetProperty("limitBytes").GetInt64());
        Assert.IsEmpty(StoredFiles());
    }

    [TestMethod]
    public async Task Upload_OverUserLimit_IsRefusedWithTheLimit()
    {
        _server.Index.Setup(i => i.GetUsedBytesAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(999_998);
        using var client = Client();

        using var response = await UploadAsync(client, Guid.NewGuid(), [1, 2, 3]);

        var problem = await AssertRefusedAsync(
            response, HttpStatusCode.InsufficientStorage, "user_limit_reached");
        Assert.AreEqual(1_000_000, problem.GetProperty("limitBytes").GetInt64());
    }

    [TestMethod]
    public async Task Upload_DiskAlmostFull_IsRefused()
    {
        _server.With("Storage:MinFreeBytes", long.MaxValue.ToString(CultureInfo.InvariantCulture));
        using var client = Client();

        using var response = await UploadAsync(client, Guid.NewGuid(), [1, 2, 3]);

        await AssertRefusedAsync(response, HttpStatusCode.InsufficientStorage, "server_storage_full");
    }

    [TestMethod]
    [DataRow("nonsense", "attachment; filename=a", "text/plain", "invalid_digest")]
    [DataRow(null, "attachment", "text/plain", "invalid_name")]
    [DataRow(null, "attachment; filename=\"\"", "text/plain", "invalid_name")]
    [DataRow(null, "attachment; filename*=UTF-8''a%00b", "text/plain", "invalid_name")]
    [DataRow(null, ";;", "text/plain", "invalid_name")]
    [DataRow(null, "attachment; filename=a", "not a type", "invalid_content_type")]
    public async Task Upload_InvalidHeader_IsRefused(
        string? digest, string disposition, string contentType, string code)
    {
        using var client = Client();
        using var request = UploadRequest(Guid.NewGuid(), [1], digest, disposition, contentType);

        using var response = await client.SendAsync(request, TestContext.CancellationToken);

        await AssertRefusedAsync(response, HttpStatusCode.BadRequest, code);
    }

    [TestMethod]
    [DataRow(1024, HttpStatusCode.Created)]
    [DataRow(1025, HttpStatusCode.BadRequest)]
    public async Task Upload_LongName_IsLimited(int length, HttpStatusCode expected)
    {
        using var client = Client();

        using var response = await UploadAsync(client, Guid.NewGuid(), [1], new string('a', length));

        Assert.AreEqual(expected, response.StatusCode);
    }

    [TestMethod]
    [DataRow("Content-Digest")]
    [DataRow("Content-Disposition")]
    public async Task Upload_MissingHeader_IsRefused(string header)
    {
        using var client = Client();
        using var request = UploadRequest(Guid.NewGuid(), [1], null, "attachment; filename=a", "text/plain");
        HttpHeaders headers = header == "Content-Digest" ? request.Headers : request.Content!.Headers;
        Assert.IsTrue(headers.Remove(header));

        using var response = await client.SendAsync(request, TestContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task Upload_NoLength_IsRefused()
    {
        using var client = Client();
        using var request = UploadRequest(Guid.NewGuid(), [1], null, "attachment; filename=a", "text/plain");
        request.Content!.Headers.ContentLength = null;
        request.Headers.TransferEncodingChunked = true;

        using var response = await client.SendAsync(request, TestContext.CancellationToken);

        await AssertRefusedAsync(response, HttpStatusCode.LengthRequired, "length_required");
    }

    [TestMethod]
    public async Task Upload_NameLooksLikeAPath_StaysInsideTheStorageFolder()
    {
        using var client = Client();

        using var response = await UploadAsync(client, Guid.NewGuid(), [1], "../../escape.txt");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreSequenceEqual(
            new[] { Path.Combine(_server.StorageRoot, "library", "1", "Undated", "_.._escape.txt") }, StoredFiles());
    }

    [TestMethod]
    public async Task Upload_NoContentType_IsStoredAsBinary()
    {
        var id = Guid.NewGuid();
        using var client = Client();

        using var response = await UploadAsync(client, id, [1], contentType: null);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual("application/octet-stream", _files[(1, id)].ContentType);
    }

    [TestMethod]
    public async Task Upload_ConnectionCutOff_IsContinuedFromWhatArrived()
    {
        _server.UseKestrel(0);
        _server.StartServer();
        var address = _server.ClientOptions.BaseAddress;
        var id = Guid.NewGuid();
        var bytes = RandomNumberGenerator.GetBytes(400_000);
        using (var connection = new TcpClient())
        {
            await connection.ConnectAsync(address.Host, address.Port, TestContext.CancellationToken);
            var head = $"PUT /api/v1/files/{id} HTTP/1.1\r\n"
                + $"Host: {address.Authority}\r\n"
                + $"Authorization: Bearer {TestServer.CreateToken()}\r\n"
                + "Content-Disposition: attachment; filename=a\r\n"
                + $"Content-Digest: {ContentDigest.Format(SHA256.HashData(bytes))}\r\n"
                + $"Content-Length: {bytes.Length}\r\n\r\n";
            await connection.GetStream().WriteAsync(Encoding.ASCII.GetBytes(head), TestContext.CancellationToken);
            await connection.GetStream().WriteAsync(bytes.AsMemory(0, 150_000), TestContext.CancellationToken);
            await WaitUntilAsync(() => StoredFiles().Sum(f => new FileInfo(f).Length) == 150_000);
        }

        using var client = Client();
        Assert.AreEqual(150_000, await OffsetAsync(client, id));
        var status = HttpStatusCode.Conflict;
        // Until the server notices that the first request is gone, it still has the upload.
        await WaitUntilAsync(async () =>
        {
            using var response = await ContinueAsync(client, id, bytes, 150_000);
            status = response.StatusCode;
            return status != HttpStatusCode.Conflict;
        });

        Assert.AreEqual(HttpStatusCode.Created, status);
        Assert.AreSequenceEqual(
            bytes, await client.GetByteArrayAsync($"/api/v1/files/{id}", TestContext.CancellationToken));
        Assert.AreEqual(bytes.Length, await OffsetAsync(client, id));
        Assert.HasCount(1, StoredFiles());
    }

    // A phone that loses Wi-Fi closes nothing, so the server still has the first request open.
    [TestMethod]
    public async Task Upload_ConnectionGoesSilent_IsTakenOverByTheNextAttempt()
    {
        _server.With("Storage:MaxFileBytes", "50000000").With("Storage:MaxUserBytes", "100000000");
        _server.UseKestrel(0);
        _server.StartServer();
        var address = _server.ClientOptions.BaseAddress;
        var id = Guid.NewGuid();
        // Enough arrives that the web server's minimum speed, an average, would allow hours of silence.
        var bytes = RandomNumberGenerator.GetBytes(30_000_000);
        const int sent = 20_000_000;
        using var connection = new TcpClient();
        await connection.ConnectAsync(address.Host, address.Port, TestContext.CancellationToken);
        var head = $"PUT /api/v1/files/{id} HTTP/1.1\r\n"
            + $"Host: {address.Authority}\r\n"
            + $"Authorization: Bearer {TestServer.CreateToken()}\r\n"
            + "Content-Disposition: attachment; filename=a\r\n"
            + $"Content-Digest: {ContentDigest.Format(SHA256.HashData(bytes))}\r\n"
            + $"Content-Length: {bytes.Length}\r\n\r\n";
        await connection.GetStream().WriteAsync(Encoding.ASCII.GetBytes(head), TestContext.CancellationToken);
        await connection.GetStream().WriteAsync(bytes.AsMemory(0, sent), TestContext.CancellationToken);
        await WaitUntilAsync(() => StoredFiles().Sum(f => new FileInfo(f).Length) == sent);
        using var client = Client();

        using var response = await ContinueAsync(client, id, bytes, (int)await OffsetAsync(client, id));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreSequenceEqual(
            bytes, await client.GetByteArrayAsync($"/api/v1/files/{id}", TestContext.CancellationToken));
        Assert.HasCount(1, StoredFiles());
        using var answer = new StreamReader(connection.GetStream());
        Assert.StartsWith(
            "HTTP/1.1 408", await answer.ReadLineAsync(TestContext.CancellationToken) ?? "");
    }

    [TestMethod]
    public async Task Upload_EverythingAlreadyStored_AcceptsAnEmptyRest()
    {
        var id = Guid.NewGuid();
        using var client = Client();
        using var upload = await UploadAsync(client, id, [1, 2, 3]);

        using var response = await ContinueAsync(client, id, [1, 2, 3], 3);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    public async Task Upload_OffsetWithNothingReceived_SaysToStartAtZero()
    {
        var id = Guid.NewGuid();
        using var client = Client();

        using var response = await ContinueAsync(client, id, [1, 2, 3], 2);

        var problem = await AssertRefusedAsync(response, HttpStatusCode.Conflict, "offset_mismatch");
        Assert.AreEqual(0, problem.GetProperty("offsetBytes").GetInt64());
        Assert.AreEqual("0", response.Headers.GetValues("Upload-Offset").Single());
        Assert.AreEqual(0, await OffsetAsync(client, id));
    }

    [TestMethod]
    [DataRow("-1")]
    [DataRow("9223372036854775807")]
    [DataRow("one")]
    public async Task Upload_InvalidOffset_IsRefused(string offset)
    {
        using var client = Client();
        using var request = UploadRequest(Guid.NewGuid(), [1], null, "attachment; filename=a", null);
        request.Headers.TryAddWithoutValidation("Upload-Offset", offset);

        using var response = await client.SendAsync(request, TestContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task GetUploadOffset_WithoutAToken_IsRefused()
    {
        using var client = _server.CreateClient(null);
        using var request = new HttpRequestMessage(HttpMethod.Head, $"/api/v1/files/{Guid.NewGuid()}/upload");

        using var response = await client.SendAsync(request, TestContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    /// <summary>Sends what comes after an offset, described by the headers of the whole file.</summary>
    private async Task<HttpResponseMessage> ContinueAsync(HttpClient client, Guid id, byte[] whole, int offset)
    {
        using var request = UploadRequest(
            id, whole[offset..], ContentDigest.Format(SHA256.HashData(whole)), "attachment; filename=a", null);
        request.Headers.Add("Upload-Offset", offset.ToString(CultureInfo.InvariantCulture));
        return await client.SendAsync(request, TestContext.CancellationToken);
    }

    private async Task<long> OffsetAsync(HttpClient client, Guid id)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, $"/api/v1/files/{id}/upload");
        using var response = await client.SendAsync(request, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
        return long.Parse(response.Headers.GetValues("Upload-Offset").Single(), CultureInfo.InvariantCulture);
    }

    [TestMethod]
    [DataRow(0L, 99L, 0, 100)]
    [DataRow(150L, null, 150, 50)]
    public async Task Download_APart_SendsOnlyThoseBytesWithoutTheChecksum(long from, long? to, int start, int length)
    {
        var bytes = RandomNumberGenerator.GetBytes(200);
        var id = Guid.NewGuid();
        using var client = Client();
        using var upload = await UploadAsync(client, id, bytes);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/files/{id}");
        request.Headers.Range = new RangeHeaderValue(from, to);

        using var response = await client.SendAsync(request, TestContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.AreSequenceEqual(
            bytes.AsSpan(start, length).ToArray(),
            await response.Content.ReadAsByteArrayAsync(TestContext.CancellationToken));
        Assert.AreEqual(bytes.Length, response.Content.Headers.ContentRange?.Length);
        Assert.IsFalse(response.Headers.Concat(response.Content.Headers).Any(h => h.Key == "Content-Digest"));
    }

    [TestMethod]
    public async Task Download_APartPastTheEnd_IsRefused()
    {
        var id = Guid.NewGuid();
        using var client = Client();
        using var upload = await UploadAsync(client, id, [1, 2, 3]);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/files/{id}");
        request.Headers.Range = new RangeHeaderValue(10, null);

        using var response = await client.SendAsync(request, TestContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.RequestedRangeNotSatisfiable, response.StatusCode);
    }

    [TestMethod]
    public async Task Download_AnotherUsersFile_IsNotFound()
    {
        var id = Guid.NewGuid();
        using var owner = Client();
        using var other = Client("subject-2");
        using var upload = await UploadAsync(owner, id, [1, 2, 3]);

        using var response = await other.GetAsync($"/api/v1/files/{id}", TestContext.CancellationToken);
        using var list = await other.GetAsync("/api/v1/files", TestContext.CancellationToken);

        await AssertRefusedAsync(response, HttpStatusCode.NotFound, "file_not_found");
        Assert.AreEqual(0, (await ReadJsonAsync(list)).GetProperty("files").GetArrayLength());
    }

    [TestMethod]
    [DataRow("limit=0")]
    [DataRow("limit=501")]
    [DataRow("after=nonsense")]
    [DataRow("after=6f0d3f0e-0000-4000-8000-000000000000")]
    public async Task List_InvalidPaging_IsRefused(string query)
    {
        using var client = Client();

        using var response = await client.GetAsync($"/api/v1/files?{query}", TestContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    [DataRow(true, HttpStatusCode.ServiceUnavailable)]
    [DataRow(false, HttpStatusCode.InternalServerError)]
    public async Task List_UnexpectedError_HidesTheDetails(bool database, HttpStatusCode expected)
    {
        Exception failure = database
            ? new DataStoreException("secret detail", new TimeoutException())
            : new InvalidOperationException("secret detail");
        _server.Users.Setup(u => u.FindAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        using var client = Client();

        using var response = await client.GetAsync("/api/v1/files", TestContext.CancellationToken);

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.DoesNotContain(
            "secret detail", await response.Content.ReadAsStringAsync(TestContext.CancellationToken));
    }

    private HttpClient Client(string subject = "subject-1") => _server.CreateClient(TestServer.CreateToken(subject));

    private void SetUser(string subject, long id)
    {
        var user = new UserRecord(id, null);
        _server.Users.Setup(u => u.FindAsync(TestServer.Issuer, subject, It.IsAny<CancellationToken>()))
            .ReturnsAsync(user);
        _server.Users.Setup(u => u.GetOrCreateAsync(TestServer.Issuer, subject, It.IsAny<CancellationToken>()))
            .ReturnsAsync(user);
    }

    [TestMethod]
    [DataRow("2026-12-31T23:00:00-05:00", "-05:00", "2026/12")]
    [DataRow("2026-12-31T23:00:00Z", "+00:00", "2026/12")]
    [DataRow(null, null, "Undated")]
    public async Task Upload_WithOrWithoutADate_IsFiledByMonthAndListed(string? takenAt, string? offset, string folder)
    {
        var id = Guid.NewGuid();
        var group = Guid.NewGuid();
        using var client = Client();
        var content = new ByteArrayContent([1, 2, 3]);
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/files/{id}") { Content = content };
        content.Headers.TryAddWithoutValidation("Content-Disposition", "attachment; filename=IMG_1.HEIC");
        request.Headers.Add(ContentDigest.HeaderName, ContentDigest.Format(SHA256.HashData([1, 2, 3])));
        request.Headers.Add("FreeHold-Group", group.ToString());
        if (takenAt is not null)
        {
            request.Headers.Add("FreeHold-Taken-At", takenAt);
        }

        using var upload = await client.SendAsync(request, TestContext.CancellationToken);
        using var list = await client.GetAsync("/api/v1/files", TestContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.Created, upload.StatusCode);
        var listed = (await ReadJsonAsync(list)).GetProperty("files")[0];
        Assert.AreEqual(group, listed.GetProperty("groupId").GetGuid());
        Assert.AreEqual(
            offset is null ? null : $"2026-12-31T23:00:00{offset}", listed.GetProperty("takenAt").GetString());
        Assert.AreSequenceEqual(
            new[] { Path.Combine(_server.StorageRoot, "library", "1", folder, "IMG_1.HEIC") }, StoredFiles());
    }

    [TestMethod]
    [DataRow("FreeHold-Taken-At", "2026-12-31", "invalid_taken_at")]
    [DataRow("FreeHold-Taken-At", "2026-12-31T23:00:00", "invalid_taken_at")]
    [DataRow("FreeHold-Group", "one", "invalid_group")]
    public async Task Upload_BadDateOrGroup_IsRefused(string header, string value, string code)
    {
        using var client = Client();
        using var request = UploadRequest(Guid.NewGuid(), [1], null, "attachment; filename=a.jpg", null);
        request.Headers.Add(header, value);

        using var response = await client.SendAsync(request, TestContext.CancellationToken);

        await AssertRefusedAsync(response, HttpStatusCode.BadRequest, code);
        Assert.IsEmpty(StoredFiles());
    }

    [TestMethod]
    [DataRow("subject-1", true, HttpStatusCode.NoContent)]
    [DataRow("subject-1", false, HttpStatusCode.NotFound)]
    public async Task Delete_ByWhetherTheFileWasThere_AnswersAccordingly(string subject, bool found, HttpStatusCode code)
    {
        var id = Guid.NewGuid();
        if (found)
        {
            _server.Index.Setup(i => i.FindAsync(1, id, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new FileRecord(
                    id, Guid.NewGuid(), "a.txt", "text/plain", 1, [], DateTimeOffset.UnixEpoch));
        }

        using var client = Client(subject);

        using var response = await client.DeleteAsync($"/api/v1/files/{id}", TestContext.CancellationToken);

        Assert.AreEqual(code, response.StatusCode);
    }

    [TestMethod]
    [DataRow("GET", "/deleted", false, HttpStatusCode.OK)]
    [DataRow("GET", "/deleted?after=8a1f0c9e-0000-0000-0000-000000000000", false, HttpStatusCode.BadRequest)]
    [DataRow("POST", "/{id}/restore", true, HttpStatusCode.NoContent)]
    [DataRow("POST", "/{id}/restore", false, HttpStatusCode.NotFound)]
    [DataRow("DELETE", "/deleted/{id}", true, HttpStatusCode.NoContent)]
    [DataRow("DELETE", "/deleted/{id}", false, HttpStatusCode.NotFound)]
    [DataRow("DELETE", "/deleted", false, HttpStatusCode.NoContent)]
    public async Task Bin_EachCall_AnswersAccordingly(string method, string call, bool inBin, HttpStatusCode code)
    {
        var id = Guid.NewGuid();
        if (inBin)
        {
            _server.Index.Setup(i => i.FindAsync(1, id, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new FileRecord(
                    id, Guid.NewGuid(), "a.txt", "text/plain", 1, [], DateTimeOffset.UnixEpoch,
                    DeletedAt: DateTimeOffset.UnixEpoch));
            _server.Index.Setup(i => i.RestoreAsync(1, id, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            _server.Index.Setup(i => i.MarkErasedAsync(
                    1, id, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
        }

        _server.Index.Setup(i => i.ListDeletedAsync(1, null, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        using var client = Client("subject-1");
        var address = $"/api/v1/files{call.Replace("{id}", id.ToString(), StringComparison.Ordinal)}";
        using var request = new HttpRequestMessage(new HttpMethod(method), address);

        using var response = await client.SendAsync(request, TestContext.CancellationToken);

        Assert.AreEqual(code, response.StatusCode);
    }

    [TestMethod]
    public async Task Upload_IntoAFolder_IsKeptThereAndSaysSo()
    {
        using var client = Client();
        using var request = UploadRequest(Guid.NewGuid(), [1], null, "attachment; filename=a.txt", "text/plain");
        request.Headers.Add("FreeHold-Folder", "Family/Zo%C3%AB%20+1");

        using var response = await client.SendAsync(request, TestContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual("Family/Zoë +1", (await ReadJsonAsync(response)).GetProperty("folder").GetString());
        Assert.EndsWith(
            Path.Combine("library", "1", "Family", "Zoë +1", "a.txt"), Assert.ContainsSingle(StoredFiles()));
    }

    [TestMethod]
    [DataRow("..")]
    [DataRow("..%2F..%2Fincoming")]
    [DataRow("%2Fetc")]
    [DataRow("a%5Cb")]
    [DataRow("a%00")]
    [DataRow("caf\u00E9")]
    public async Task Upload_FolderLeadingElsewhere_IsRefused(string folder)
    {
        using var client = Client();
        using var request = UploadRequest(Guid.NewGuid(), [1], null, "attachment; filename=a.txt", "text/plain");
        request.Headers.TryAddWithoutValidation("FreeHold-Folder", folder);

        using var response = await client.SendAsync(request, TestContext.CancellationToken);

        await AssertRefusedAsync(response, HttpStatusCode.BadRequest, "invalid_folder");
        Assert.IsEmpty(StoredFiles());
    }

    [TestMethod]
    public async Task Upload_FolderWithAFileInTheWay_IsRefused()
    {
        using var client = Client();
        using var first = UploadRequest(Guid.NewGuid(), [1], null, "attachment; filename=x", "text/plain");
        first.Headers.Add("FreeHold-Folder", "a");
        using var stored = await client.SendAsync(first, TestContext.CancellationToken);
        using var second = UploadRequest(Guid.NewGuid(), [2], null, "attachment; filename=y", "text/plain");
        second.Headers.Add("FreeHold-Folder", "a/x");

        using var response = await client.SendAsync(second, TestContext.CancellationToken);

        await AssertRefusedAsync(response, HttpStatusCode.Conflict, "folder_unavailable");
        Assert.HasCount(1, StoredFiles());
    }

    [TestMethod]
    public async Task ListFolders_GivesTheCallersFolders()
    {
        _server.Index.Setup(i => i.ListPathsAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(["1/a/b/c.txt"]);
        using var client = Client();

        using var response = await client.GetAsync("/api/v1/files/folders", TestContext.CancellationToken);

        Assert.AreSequenceEqual(
            new[] { "a", "a/b" },
            (await ReadJsonAsync(response)).GetProperty("folders").EnumerateArray().Select(f => f.GetString()));
    }

    private async Task<HttpResponseMessage> UploadAsync(
        HttpClient client,
        Guid id,
        byte[] bytes,
        string name = "a.txt",
        string? contentType = "text/plain",
        string? digest = null)
    {
        var disposition = $"attachment; filename*=UTF-8''{Uri.EscapeDataString(name)}";
        using var request = UploadRequest(id, bytes, digest, disposition, contentType);
        return await client.SendAsync(request, TestContext.CancellationToken);
    }

    private static HttpRequestMessage UploadRequest(
        Guid id, byte[] bytes, string? digest, string disposition, string? contentType)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.TryAddWithoutValidation("Content-Disposition", disposition);
        if (contentType is not null)
        {
            content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }

        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/files/{id}") { Content = content };
        request.Headers.TryAddWithoutValidation(
            "Content-Digest", digest ?? ContentDigest.Format(SHA256.HashData(bytes)));
        return request;
    }

    private async Task<JsonElement> AssertRefusedAsync(
        HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.AreEqual(status, response.StatusCode);
        Assert.AreEqual("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await ReadJsonAsync(response);
        Assert.AreEqual(code, problem.GetProperty("code").GetString());
        return problem;
    }

    private async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.CancellationToken);

    private string[] StoredFiles() =>
        Directory.GetFiles(_server.StorageRoot, "*", SearchOption.AllDirectories);

    private Task WaitUntilAsync(Func<bool> condition) => WaitUntilAsync(() => Task.FromResult(condition()));

    private async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (!await condition())
        {
            await Task.Delay(20, timeout.Token);
        }
    }
}
