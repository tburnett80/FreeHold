using System.ComponentModel.DataAnnotations;
using FreeHold.Api.Http;
using FreeHold.Core.Accessors;
using FreeHold.Core.Managers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace FreeHold.Api.Controllers;

/// <param name="StorageLimitBytes">Null for the default, -1 for no limit.</param>
/// <param name="FileLimitBytes">As <paramref name="StorageLimitBytes"/>, for one file.</param>
public sealed record LimitsBody(
    [Range(-1, long.MaxValue)] long? StorageLimitBytes,
    [Range(-1, long.MaxValue)] long? FileLimitBytes);

/// <summary>Running the server. Only admins are answered.</summary>
[ApiController]
[Route("api/v1/admin")]
[RequireAdmin]
public sealed class AdminController(IAdminManager admin) : ControllerBase
{
    /// <summary>Storage use and server health.</summary>
    [HttpGet("overview")]
    [ProducesResponseType<ServerOverview>(StatusCodes.Status200OK)]
    public async Task<ServerOverview> GetOverviewAsync(CancellationToken cancellationToken = default) =>
        await admin.GetOverviewAsync(cancellationToken);

    /// <summary>Everyone who has signed in, with what they use. No files or names of files.</summary>
    [HttpGet("users")]
    [ProducesResponseType<IReadOnlyList<AdminUser>>(StatusCodes.Status200OK)]
    public async Task<IReadOnlyList<AdminUser>> ListUsersAsync(CancellationToken cancellationToken = default) =>
        await admin.ListUsersAsync(cancellationToken);

    /// <summary>Lets a user in, also one declined or removed before.</summary>
    [HttpPost("users/{id:guid}/approve")]
    public Task<IActionResult> ApproveAsync(Guid id, CancellationToken cancellationToken = default) =>
        SetStatusAsync(id, UserStatus.Approved, cancellationToken);

    /// <summary>Turns a request for access down.</summary>
    [HttpPost("users/{id:guid}/decline")]
    public Task<IActionResult> DeclineAsync(Guid id, CancellationToken cancellationToken = default) =>
        SetStatusAsync(id, UserStatus.Declined, cancellationToken);

    /// <summary>Blocks a user at once. Their data is erased later, unless they are approved again first.</summary>
    [HttpPost("users/{id:guid}/remove")]
    public Task<IActionResult> RemoveAsync(Guid id, CancellationToken cancellationToken = default) =>
        SetStatusAsync(id, UserStatus.Removed, cancellationToken);

    /// <summary>Sets one user's limits.</summary>
    [HttpPut("users/{id:guid}/limits")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SetUserLimitsAsync(
        Guid id, LimitsBody limits, CancellationToken cancellationToken = default) =>
        Answer(await admin.SetUserLimitsAsync(
            id, new ServerLimits(limits.StorageLimitBytes, limits.FileLimitBytes), cancellationToken));

    /// <summary>Sets the limits of everyone without their own.</summary>
    [HttpPut("limits")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> SetServerLimitsAsync(
        LimitsBody limits, CancellationToken cancellationToken = default)
    {
        await admin.SetServerLimitsAsync(
            new ServerLimits(limits.StorageLimitBytes, limits.FileLimitBytes), cancellationToken);
        return NoContent();
    }

    private async Task<IActionResult> SetStatusAsync(
        Guid id, UserStatus status, CancellationToken cancellationToken) =>
        Answer(await admin.SetStatusAsync(id, status, cancellationToken));

    private IActionResult Answer(AdminOutcome outcome) => outcome switch
    {
        AdminOutcome.Done => NoContent(),
        AdminOutcome.UserNotFound => Problem(
            "There is no such user.",
            statusCode: StatusCodes.Status404NotFound,
            extensions: new Dictionary<string, object?> { ["code"] = "user_not_found" }),
        _ => Problem(
            "Admins are named in the server's settings.",
            statusCode: StatusCodes.Status409Conflict,
            extensions: new Dictionary<string, object?> { ["code"] = "is_admin" }),
    };
}

/// <summary>Where the web app signs in from its Admin page.</summary>
public sealed record AdminSignInDetails(string Authority, string ClientId);

[ApiController]
[Route("api/v1/admin/sign-in")]
public sealed class AdminSignInController(AdminSignInDetails signIn) : ControllerBase
{
    /// <summary>Open, because the page has no token yet.</summary>
    [HttpGet]
    [AllowAnonymous]
    public AdminSignInDetails Get() => signIn;
}
