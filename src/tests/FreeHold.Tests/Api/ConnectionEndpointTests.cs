using System.Net;
using System.Text.Json;

namespace FreeHold.Tests.Api;

[TestClass]
[TestCategory("Integration")]
public sealed class ConnectionEndpointTests
{
    public required TestContext TestContext { get; set; }

    [TestMethod]
    public async Task Connection_WithoutSignIn_ReturnsOnlyWhereToSignIn()
    {
        using var server = new TestServer();
        using var client = server.CreateClient();

        using var response = await client.GetAsync("/api/v1/connection", TestContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(TestContext.CancellationToken));
        // The mobile apps read these exact names.
        Assert.AreEqual(TestServer.Issuer, body.RootElement.GetProperty("authority").GetString());
        Assert.AreEqual(TestServer.ClientId, body.RootElement.GetProperty("clientId").GetString());
        Assert.HasCount(2, body.RootElement.EnumerateObject().ToList());
    }
}
