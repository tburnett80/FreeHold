using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace FreeHold.Tests.Api;

[TestClass]
[TestCategory("Integration")]
public sealed class HealthEndpointTests
{
    public required TestContext TestContext { get; set; }

    [TestMethod]
    [DataRow("Production")]
    [DataRow("Development")]
    public async Task Health_WithoutSignIn_ReturnsOnlyStatus(string environment)
    {
        using var response = await GetAsync(environment, "/health");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.CancellationToken);
        Assert.AreEqual("Healthy", body);
    }

    [TestMethod]
    [DataRow("Production", HttpStatusCode.NotFound)]
    [DataRow("Development", HttpStatusCode.OK)]
    public async Task Alive_ByEnvironment_IsDevelopmentOnly(string environment, HttpStatusCode expected)
    {
        using var response = await GetAsync(environment, "/alive");

        Assert.AreEqual(expected, response.StatusCode);
    }

    private async Task<HttpResponseMessage> GetAsync(string environment, string path)
    {
        using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(host => host.UseEnvironment(environment));
        using var client = factory.CreateClient();

        return await client.GetAsync(path, TestContext.CancellationToken);
    }
}
