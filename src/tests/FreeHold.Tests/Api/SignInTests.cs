using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using Moq;

namespace FreeHold.Tests.Api;

[TestClass]
[TestCategory("Integration")]
public sealed class SignInTests
{
    private const string KeycloakVariable = "FREEHOLD_TEST_KEYCLOAK";

    public required TestContext TestContext { get; set; }

    [TestMethod]
    public async Task Files_ValidToken_IdentifiesTheCallerByIssuerAndSubject()
    {
        using var server = new TestServer();

        Assert.AreEqual(HttpStatusCode.OK, await ListAsync(server, TestServer.CreateToken("someone")));
        server.Users.Verify(u => u.FindAsync(TestServer.Issuer, "someone", It.IsAny<CancellationToken>()));
    }

    [TestMethod]
    public async Task Files_NoToken_IsRejected() => await AssertRejectedAsync(null);

    [TestMethod]
    public async Task Files_NotAToken_IsRejected() => await AssertRejectedAsync("nonsense");

    [TestMethod]
    public async Task Files_ExpiredToken_IsRejected() =>
        await AssertRejectedAsync(TestServer.CreateToken(expired: true));

    [TestMethod]
    public async Task Files_TokenFromAnotherIssuer_IsRejected() =>
        await AssertRejectedAsync(TestServer.CreateToken(issuer: "https://other.test"));

    [TestMethod]
    public async Task Files_TokenForAnotherAudience_IsRejected() =>
        await AssertRejectedAsync(TestServer.CreateToken(audience: "other-api"));

    [TestMethod]
    public async Task Files_TokenSignedWithAnotherKey_IsRejected()
    {
        using var rsa = RSA.Create(2048);
        await AssertRejectedAsync(TestServer.CreateToken(key: new RsaSecurityKey(rsa) { KeyId = "test" }));
    }

    [TestMethod]
    public async Task Files_TokenWithoutSubject_IsForbidden() =>
        await AssertRejectedAsync(TestServer.CreateToken(subject: null), HttpStatusCode.Forbidden);

    [TestMethod]
    [DataRow("freehold-app", HttpStatusCode.OK)]
    [DataRow("other-app", HttpStatusCode.Unauthorized)]
    public async Task Files_KeycloakToken_IsAcceptedOnlyForThisServer(string clientId, HttpStatusCode expected)
    {
        if (Environment.GetEnvironmentVariable(KeycloakVariable) is not { Length: > 0 } keycloak)
        {
            Assert.Inconclusive($"{KeycloakVariable} is not set. Start compose.test.yaml first.");
            return;
        }

        var realm = $"{keycloak}/realms/freehold";
        using var server = new TestServer { Environment = "Development", Authority = realm };

        var token = await GetKeycloakTokenAsync(realm, clientId);

        Assert.AreEqual(expected, await ListAsync(server, token));
    }

    private async Task AssertRejectedAsync(
        string? token, HttpStatusCode expected = HttpStatusCode.Unauthorized)
    {
        using var server = new TestServer();

        Assert.AreEqual(expected, await ListAsync(server, token));
        // Only the clean-up, which belongs to no request, has asked about users.
        server.Users.Verify(u => u.ListAsync(It.IsAny<CancellationToken>()), Times.AtMostOnce);
        server.Users.VerifyNoOtherCalls();
    }

    private async Task<HttpStatusCode> ListAsync(TestServer server, string? token)
    {
        using var client = server.CreateClient(token);
        using var response = await client.GetAsync("/api/v1/files", TestContext.CancellationToken);
        return response.StatusCode;
    }

    private async Task<string> GetKeycloakTokenAsync(string realm, string clientId)
    {
        using var client = new HttpClient();
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["client_id"] = clientId,
            ["username"] = "test-user",
            ["password"] = "local-test-only",
        });
        using var response = await client.PostAsync(
            $"{realm}/protocol/openid-connect/token", form, TestContext.CancellationToken);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.CancellationToken);
        return body.GetProperty("access_token").GetString()!;
    }
}
