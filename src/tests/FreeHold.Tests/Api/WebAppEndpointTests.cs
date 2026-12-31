using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace FreeHold.Tests.Api;

[TestClass]
[TestCategory("Integration")]
public sealed class WebAppEndpointTests
{
    public required TestContext TestContext { get; set; }

    [TestMethod]
    [DataRow(null, "freehold-admin")]
    [DataRow("freehold-web", "freehold-web")]
    public async Task SignInDetails_WithoutSignIn_NameTheWebClientOrTheAdminClient(string? webClient, string expected)
    {
        using var server = new TestServer().With("Admin:ClientId", "freehold-admin");
        if (webClient is not null)
        {
            server.With("Web:ClientId", webClient);
        }

        using var client = server.CreateClient();

        using var response = await client.GetAsync("/api/v1/web/sign-in", TestContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(TestContext.CancellationToken));
        Assert.AreEqual(TestServer.Issuer, body.RootElement.GetProperty("authority").GetString());
        Assert.AreEqual(expected, body.RootElement.GetProperty("clientId").GetString());
        Assert.HasCount(2, body.RootElement.EnumerateObject().ToList());
    }

    [TestMethod]
    [DataRow("GET")]
    [DataRow("HEAD")]
    public async Task Root_Visited_RedirectsToTheWebApp(string method)
    {
        using var server = new TestServer();
        using var client = server.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(new HttpMethod(method), "/");

        using var response = await client.SendAsync(request, TestContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode);
        Assert.AreEqual("app/", response.Headers.Location?.OriginalString);
    }

    [TestMethod]
    [DataRow("/admin/", "../app/#admin")]
    [DataRow("/admin", "app/#admin")]
    [DataRow("/admin/?code=c%2B1&state=s", "../app/?code=c%2B1&state=s#admin")]
    public async Task OldAdminAddress_Visited_LeadsToTheWebAppsAdminPage(string address, string expected)
    {
        using var server = new TestServer();
        using var client = server.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync(address, TestContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode);
        Assert.AreEqual(expected, response.Headers.Location?.OriginalString);
    }

    // The app's files are only in a built image, so these look at what is sent with them.
    [TestMethod]
    [DataRow("/app/", "media-src 'self' blob:", false)]
    [DataRow("/app/sw.js", "img-src 'self' blob: data:", false)]
    [DataRow("/app/heic-worker.js", "script-src 'self' 'wasm-unsafe-eval'", true)]
    public async Task Page_Served_AllowsOnlyWhatItNeeds(string path, string expected, bool webAssembly)
    {
        using var server = new TestServer();
        using var client = server.CreateClient();

        using var response = await client.GetAsync(path, TestContext.CancellationToken);

        var policy = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains(expected, policy);
        Assert.AreEqual(webAssembly, policy.Contains("wasm", StringComparison.Ordinal));
        Assert.DoesNotContain("unsafe-inline", policy);
        Assert.AreEqual("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
    }
}
