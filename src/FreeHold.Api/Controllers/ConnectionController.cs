using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace FreeHold.Api.Controllers;

/// <summary>What an app needs to know before it can sign in.</summary>
/// <param name="Authority">The address of the OpenID Connect provider.</param>
/// <param name="ClientId">The client the app signs in as.</param>
public sealed record ConnectionDetails(string Authority, string ClientId);

/// <summary>Where the web app signs in.</summary>
public sealed record WebSignInDetails(string Authority, string ClientId);

[ApiController]
[Route("api/v1/web/sign-in")]
public sealed class WebSignInController(WebSignInDetails signIn) : ControllerBase
{
    /// <summary>Open, because the web app has no token yet.</summary>
    [HttpGet]
    [AllowAnonymous]
    public WebSignInDetails Get() => signIn;
}

[ApiController]
[Route("api/v1/connection")]
public sealed class ConnectionController(ConnectionDetails connection) : ControllerBase
{
    /// <summary>Tells an app where to sign in. It is open, because the app has no token yet.</summary>
    [HttpGet]
    [AllowAnonymous]
    public ConnectionDetails Get() => connection;
}
