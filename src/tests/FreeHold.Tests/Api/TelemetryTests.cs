using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FreeHold.Api.Http;
using FreeHold.Core.Accessors;
using FreeHold.Core.Managers;
using FreeHold.Core.Telemetry;
using FreeHold.Tests.Accessors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Moq;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace FreeHold.Tests.Api;

[TestClass]
[TestCategory("Integration")]
public sealed partial class TelemetryTests
{
    // Nothing listens there, so nothing leaves this computer.
    private const string Collector = "http://127.0.0.1:1";
    private const string Key = "age18lzveln5tpcw9sxenaclxrlsv4kgmmw5rnqa057nw6cdhe59utestrjymj";

    // What must never be seen outside the database and the file storage.
    private const string Marker = "zzmarker";

    private readonly TelemetryCapture _sent = new();

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public void Telemetry_NotTurnedOn_SetsNothingUp()
    {
        using var server = new TestServer().With("OTEL_EXPORTER_OTLP_ENDPOINT", Collector);

        Assert.IsNull(server.Services.GetService<TracerProvider>());
        Assert.IsNull(server.Services.GetService<MeterProvider>());
        Assert.IsNull(server.Services.GetService<LoggerProvider>());
    }

    [TestMethod]
    public void Telemetry_TurnedOnWithNowhereToSendIt_StopsTheServer()
    {
        using var server = new TestServer().With("Telemetry:Enabled", "true");

        var failure = Assert.ThrowsExactly<InvalidOperationException>(() => server.CreateClient());

        Assert.Contains("OTEL_EXPORTER_OTLP_ENDPOINT", failure.Message);
    }

    [TestMethod]
    public async Task Use_WithTelemetry_SendsSignalsAndNothingPrivate()
    {
        var database = TestDatabase.ConnectionString;
        var subject = $"{Marker}-subject-{Guid.NewGuid():N}";
        using var server = Server(new TestServer { DatabaseConnection = database })
            .With("Database:Provider", TestDatabase.Provider.ToString())
            .With("Storage:MaxFileBytes", "500000");
        var token = TestServer.CreateToken(
            subject, email: $"{Marker}@example.test", name: $"{Marker} Person");
        using var client = server.CreateClient(token);
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"{Marker}-agent/1.0");
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.77");
        client.DefaultRequestHeaders.Add("tracestate", $"{Marker}=1");
        client.DefaultRequestHeaders.Add("baggage", $"{Marker}=1");
        var content = Encoding.UTF8.GetBytes($"{Marker}-file-content");
        var file = Guid.NewGuid();
        var contact = Guid.NewGuid();

        await SendAsync(client.GetAsync($"/api/v1/account?q={Marker}", Token), HttpStatusCode.OK);
        await SendAsync(UploadAsync(client, file, content), HttpStatusCode.Created);
        await SendAsync(UploadAsync(client, file, content), HttpStatusCode.OK);
        await SendAsync(client.GetAsync($"/api/v1/files/{file}", Token), HttpStatusCode.OK);
        await SendAsync(
            client.PutAsJsonAsync(
                $"/api/v1/sync/contacts/{contact}",
                new { content = Encoding.UTF8.GetBytes($"{Marker}-contact"), editedAt = "2030-01-01T00:00:00Z" },
                Token),
            HttpStatusCode.OK);

        // The stored file is damaged, so that encrypting it fails and says so.
        var stored = Directory.EnumerateFiles(server.StorageRoot, "*", SearchOption.AllDirectories)
            .Single(path => path.Contains($"{Marker}-folder", StringComparison.Ordinal));
        await File.WriteAllTextAsync(stored, $"{Marker}-damaged", Token);
        await SendAsync(
            client.PutAsJsonAsync(
                "/api/v1/files/content-tags",
                new { publicKey = Key, tags = new[] { new { id = file, contentTag = new string('e', 64) } } },
                Token),
            HttpStatusCode.NoContent);
        await SendAsync(
            client.PutAsJsonAsync("/api/v1/account/key", new { publicKey = Key }, Token), HttpStatusCode.Accepted);
        using (var scope = server.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IEncryptionManager>().ProcessPendingAsync(Token);
        }

        await SendAsync(
            client.PostAsJsonAsync("/api/v1/account/key/replacement", new { publicKey = Key }, Token),
            HttpStatusCode.Conflict);
        server.Services.GetRequiredService<MeterProvider>().ForceFlush();

        AssertNothingPrivate(token);
        var id = _sent.Spans.Where(s => s.Tags.ContainsKey(FreeHoldSignals.UserIdTag))
            .Select(s => s.Tags[FreeHoldSignals.UserIdTag]).First();
        Assert.IsTrue(Guid.TryParse(id, out _));
        Assert.Contains(s => s.Name.EndsWith("api/v1/files/{id:guid}", StringComparison.Ordinal), _sent.Spans);
        Assert.Contains(s => s.Tags.GetValueOrDefault(FreeHoldSignals.OperationTag) == "files.Add", _sent.Spans);
        Assert.Contains(s => s.Name == "encryption.account", _sent.Spans);
        Assert.Contains(
            l => l.Body == "Could not encrypt {Type} {Id}: it is {Reason}."
                && l.Values.GetValueOrDefault("Id") == file.ToString()
                && l.Values.ContainsKey(FreeHoldSignals.UserIdTag),
            _sent.Logs);
        AssertPoint("freehold.uploads", FreeHoldSignals.OutcomeTag, "Created");
        AssertPoint("freehold.uploads", FreeHoldSignals.OutcomeTag, "AlreadyStored");
        AssertPoint("freehold.upload.bytes", FreeHoldSignals.OutcomeTag, "Created");
        AssertPoint("freehold.db.duration", FreeHoldSignals.OperationTag, "users.Find");
        AssertPoint("freehold.encryption.failures", FreeHoldSignals.ReasonTag, "corrupt");
        AssertPoint("http.server.request.duration", "http.route", "api/v1/files/{id:guid}");
    }

    [TestMethod]
    public async Task KeyReplacement_WithTelemetry_SendsNothingPrivate()
    {
        const string newKey = "age1ql3z7hjy54pw3hyww5ayyfg7zqgvc7w3j2elw8zmrj2kg5sfn9aqmcac8p";
        using var server = Server(new TestServer { DatabaseConnection = TestDatabase.ConnectionString })
            .With("Database:Provider", TestDatabase.Provider.ToString());
        using var client = server.CreateClient(TestServer.CreateToken($"{Marker}-{Guid.NewGuid():N}"));
        var file = Guid.NewGuid();
        await SendAsync(UploadAsync(client, file, Encoding.UTF8.GetBytes($"{Marker}-content")), HttpStatusCode.Created);
        await SendAsync(
            client.PutAsJsonAsync(
                "/api/v1/files/content-tags",
                new { publicKey = Key, tags = new[] { new { id = file, contentTag = new string('e', 64) } } },
                Token),
            HttpStatusCode.NoContent);
        await SendAsync(
            client.PutAsJsonAsync("/api/v1/account/key", new { publicKey = Key }, Token), HttpStatusCode.Accepted);
        using var scope = server.Services.CreateScope();
        var encryption = scope.ServiceProvider.GetRequiredService<IEncryptionManager>();
        await encryption.ProcessPendingAsync(Token);

        await SendAsync(
            client.PostAsJsonAsync("/api/v1/account/key/replacement", new { publicKey = newKey }, Token),
            HttpStatusCode.Accepted);
        await SendAsync(client.GetAsync("/api/v1/account/key/replacement/items", Token), HttpStatusCode.OK);
        server.Services.GetRequiredService<MeterProvider>().ForceFlush();

        AssertNothingPrivate(Marker);
        Assert.Contains(p => p.Instrument == "freehold.encryption.items", _sent.Points);
        AssertPoint("http.server.request.duration", "http.route", "api/v1/account/key/replacement/items");
    }

    [TestMethod]
    public async Task Failures_OfDatabaseAndDisk_SayNothingPrivate()
    {
        using var server = Server(new TestServer());
        var driver = new FakeDatabaseException($"duplicate key ({Marker}@example.test)");
        server.Users.Setup(u => u.FindAsync(It.IsAny<string>(), "database", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DataStoreException("The database call failed.", driver));
        server.Users.Setup(u => u.FindAsync(It.IsAny<string>(), "disk", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException($"Could not read '/data/users/1/{Marker}-folder/{Marker}.jpg'."));
        using var database = server.CreateClient(TestServer.CreateToken("database"));
        using var disk = server.CreateClient(TestServer.CreateToken("disk"));

        await SendAsync(database.GetAsync("/api/v1/files", Token), HttpStatusCode.ServiceUnavailable);
        await SendAsync(disk.GetAsync("/api/v1/files", Token), HttpStatusCode.InternalServerError);

        AssertNothingPrivate(Marker);
        Assert.Contains(l => l.Text.Contains("Exception", StringComparison.Ordinal), _sent.Logs);
        Assert.Contains(line => line.Contains(nameof(FakeDatabaseException), StringComparison.Ordinal), _sent.Console);
        Assert.Contains(line => line.Contains("System.IO.IOException (code 0x", StringComparison.Ordinal), _sent.Console);
    }

    [TestMethod]
    public async Task Upload_DiskFull_IsCountedAndCarriesTheUsersId()
    {
        using var server = Server(new TestServer { DatabaseConnection = TestDatabase.ConnectionString })
            .With("Database:Provider", TestDatabase.Provider.ToString())
            .With("Storage:MinFreeBytes", long.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var client = server.CreateClient(TestServer.CreateToken($"{Marker}-{Guid.NewGuid():N}"));

        await SendAsync(UploadAsync(client, Guid.NewGuid(), [1, 2, 3]), HttpStatusCode.InsufficientStorage);
        server.Services.GetRequiredService<MeterProvider>().ForceFlush();

        AssertNothingPrivate(Marker);
        AssertPoint("freehold.disk.failures", FreeHoldSignals.ErrorTag, "storage_full");
        AssertPoint("freehold.uploads", FreeHoldSignals.OutcomeTag, "ServerStorageFull");
        Assert.Contains(
            l => l.Body == "Upload refused: the file storage is full."
                && l.Values.ContainsKey(FreeHoldSignals.UserIdTag),
            _sent.Logs);
    }

    [TestMethod]
    public async Task SignIn_Refused_IsCountedByReason()
    {
        using var server = Server(new TestServer());
        var otherKey = new RsaSecurityKey(RSA.Create(2048)) { KeyId = "test" };
        string[] tokens =
        [
            TestServer.CreateToken(expired: true),
            TestServer.CreateToken(issuer: $"https://{Marker}.test"),
            TestServer.CreateToken(audience: Marker),
            TestServer.CreateToken(key: otherKey),
        ];

        foreach (var token in tokens)
        {
            using var client = server.CreateClient(token);
            await SendAsync(client.GetAsync("/api/v1/account", Token), HttpStatusCode.Unauthorized);
        }

        server.Services.GetRequiredService<MeterProvider>().ForceFlush();

        AssertNothingPrivate(Marker);
        AssertPoint("freehold.signin.failures", FreeHoldSignals.ReasonTag, "expired");
        AssertPoint("freehold.signin.failures", FreeHoldSignals.ReasonTag, "wrong_issuer");
        AssertPoint("freehold.signin.failures", FreeHoldSignals.ReasonTag, "wrong_audience");
        AssertPoint("freehold.signin.failures", FreeHoldSignals.ReasonTag, "bad_signature");
    }

    [TestMethod]
    public async Task SignIn_ProviderUnreachable_IsCountedAsThat()
    {
        using var server = Server(new TestServer { Authority = $"{Collector}/realms/freehold", Environment = "Development" });
        using var client = server.CreateClient(TestServer.CreateToken(issuer: $"{Collector}/realms/freehold"));

        using var response = await client.GetAsync("/api/v1/account", Token);
        server.Services.GetRequiredService<MeterProvider>().ForceFlush();

        Assert.IsFalse(response.IsSuccessStatusCode);
        AssertPoint("freehold.signin.failures", FreeHoldSignals.ReasonTag, "provider_unreachable");
    }

    [TestMethod]
    public async Task Access_Pending_IsCounted()
    {
        using var server = Server(new TestServer())
            .With("Access:RequireApproval", "true")
            .With("Admin:Subjects:0", "admin");
        var user = new UserRecord(7, null, Guid.NewGuid(), UserStatus.Pending);
        server.Users.Setup(u => u.FindAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(user);
        using var client = server.CreateClient(TestServer.CreateToken());

        await SendAsync(client.GetAsync("/api/v1/files", Token), HttpStatusCode.Forbidden);
        server.Services.GetRequiredService<MeterProvider>().ForceFlush();

        AssertPoint("freehold.access.refusals", FreeHoldSignals.ReasonTag, "approval_pending");
    }

    [TestMethod]
    public async Task BackgroundWork_AndHealth_AreMeasured()
    {
        using var server = Server(new TestServer());
        server.Index.Setup(i => i.HasCurrentTablesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        using var client = server.CreateClient();
        var meters = server.Services.GetRequiredService<MeterProvider>();
        await FreeHoldSignals.RunJobAsync("test_job", () => Task.CompletedTask);
        await Assert.ThrowsExactlyAsync<IOException>(
            () => FreeHoldSignals.RunJobAsync("test_job", () => throw new IOException()));

        // The first look at the database and the disk is taken as the server starts.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!_sent.Points.Any(p => p.Instrument == "freehold.db.reachable") && DateTime.UtcNow < deadline)
        {
            await Task.Yield();
            meters.ForceFlush();
        }

        Assert.Contains(p => p.Instrument == "freehold.db.reachable", _sent.Points);
        Assert.Contains(p => p.Instrument == "freehold.disk.free", _sent.Points);
        AssertPoint("freehold.job.duration", FreeHoldSignals.JobTag, "test_job");
        AssertPoint("freehold.job.failures", FreeHoldSignals.JobTag, "test_job");
        AssertPoint("freehold.job.since_success", FreeHoldSignals.JobTag, "test_job");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void LogMessages_InTheCode_UseOnlyPlaceholdersOnTheAllowList()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "FreeHold.slnx")))
        {
            root = root.Parent!;
        }

        var found = new List<string>();
        foreach (var project in new[] { "FreeHold.Api", "FreeHold.Core", "FreeHold.ServiceDefaults" })
        {
            foreach (var path in Directory.EnumerateFiles(
                Path.Combine(root.FullName, project), "*.cs", SearchOption.AllDirectories))
            {
                var source = File.ReadAllText(path);

                // Both would send values past the messages read here.
                Assert.DoesNotContain("BeginScope(\"", source, path);
                Assert.DoesNotContain("[LoggerMessage", source, path);
                foreach (System.Text.RegularExpressions.Match call in LogCall().Matches(source))
                {
                    Assert.DoesNotContain("$\"", call.Value, $"A message built from values, in {path}");
                    found.AddRange(Placeholder().Matches(call.Value).Select(m => m.Groups[1].Value));
                }
            }
        }

        Assert.Contains("FileId", found);
        Assert.AreSequenceEqual(
            Array.Empty<string>(), found.Where(name => !TelemetryAllowList.LogPlaceholders.Contains(name)).ToArray());
    }

    [GeneratedRegex(@"\.Log(Trace|Debug|Information|Warning|Error|Critical)?\(.*?\);", RegexOptions.Singleline)]
    private static partial Regex LogCall();

    [GeneratedRegex(@"\{([A-Za-z_]\w*)[^{}]*\}")]
    private static partial Regex Placeholder();

    private TestServer Server(TestServer server)
    {
        server.With("Telemetry:Enabled", "true").With("OTEL_EXPORTER_OTLP_ENDPOINT", Collector);
        server.Registrations = _sent.AddTo;
        return server;
    }

    // Nothing of the marker values, and no field that is not on the list.
    private void AssertNothingPrivate(string secret)
    {
        var everything = _sent.Everything();
        foreach (var value in new[] { Marker, secret, "203.0.113.77" })
        {
            var at = everything.IndexOf(value, StringComparison.OrdinalIgnoreCase);
            Assert.IsLessThan(
                0, at, at < 0 ? "" : everything[Math.Max(0, at - 300)..Math.Min(everything.Length, at + 100)]);
        }

        AssertOnlyListed(_sent.Spans.SelectMany(s => s.Tags.Keys), TelemetryAllowList.SpanAttributes);
        AssertOnlyListed(_sent.Points.SelectMany(p => p.Tags.Keys), TelemetryAllowList.MetricTags);
        AssertOnlyListed(
            _sent.Logs.SelectMany(l => l.Values.Keys),
            [.. TelemetryAllowList.LogPlaceholders, FreeHoldSignals.UserIdTag]);
        AssertOnlyListed(
            _sent.Resource.Keys,
            ["service.name", "service.instance.id", "telemetry.sdk.name", "telemetry.sdk.language", "telemetry.sdk.version"]);
    }

    private static void AssertOnlyListed(IEnumerable<string> fields, IEnumerable<string> allowed) =>
        Assert.AreSequenceEqual(Array.Empty<string>(), fields.Distinct().Except(allowed).ToArray());

    private void AssertPoint(string instrument, string tag, string value) =>
        Assert.Contains(p => p.Instrument == instrument && p.Tags.GetValueOrDefault(tag) == value, _sent.Points);

    private async Task SendAsync(Task<HttpResponseMessage> call, HttpStatusCode expected)
    {
        using var response = await call;
        Assert.AreEqual(expected, response.StatusCode, await response.Content.ReadAsStringAsync(Token));
    }

    private Task<HttpResponseMessage> UploadAsync(HttpClient client, Guid id, byte[] bytes)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/files/{id}")
        {
            Content = new ByteArrayContent(bytes),
        };
        request.Headers.Add("Content-Digest", ContentDigest.Format(SHA256.HashData(bytes)));
        request.Headers.Add("FreeHold-Folder", $"{Marker}-folder");
        request.Content.Headers.ContentDisposition =
            new ContentDispositionHeaderValue("attachment") { FileName = $"{Marker}.jpg" };
        return client.SendAsync(request, Token);
    }

    private sealed class FakeDatabaseException(string message) : System.Data.Common.DbException(message)
    {
        public override string SqlState => "23505";
    }
}
