using System.ComponentModel.DataAnnotations;
using FreeHold.Api.Http;
using FreeHold.Core.Accessors;
using FreeHold.Core.Managers;
using Microsoft.AspNetCore.Mvc;

namespace FreeHold.Api.Controllers;

/// <param name="PublicKey">An age X25519 recipient, "age1..." of 62 characters.</param>
public sealed record PublicKeyBody(string PublicKey);

/// <param name="Skipped">Items that had changed since they were listed.</param>
public sealed record SkippedItems(IReadOnlyList<SkippedItem> Skipped);

/// <param name="DeletedRetentionDays">How long to keep deleted items. Null for the server's setting.</param>
public sealed record AccountSettingsBody([Range(1, 3650)] int? DeletedRetentionDays);

/// <param name="Folders">True from an app that re-locks stored folders. Without it, a key replacement that would
/// lose their names is refused.</param>
public sealed record ReplaceKeyBody(string PublicKey, bool Folders = false);

/// <summary>A user's own account. Open to people still waiting for approval, so that an app can say so.</summary>
[ApiController]
[Route("api/v1/account")]
public sealed class AccountController(IAccessManager access, IEncryptionManager encryption) : ControllerBase
{
    /// <summary>The caller's account. A caller not seen before becomes a request for access.</summary>
    [HttpGet]
    [ProducesResponseType<Account>(StatusCodes.Status200OK)]
    public async Task<Account> GetAsync(CancellationToken cancellationToken = default)
    {
        var account = await access.GetAccountAsync(User.GetSignInProfile(), cancellationToken);
        return account with
        {
            Encryption = await encryption.GetStatusAsync(User.GetUserIdentity(), cancellationToken),
        };
    }

    /// <summary>Changes what users set for themselves.</summary>
    [HttpPut("settings")]
    [RequireAccess]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> SetSettingsAsync(
        AccountSettingsBody settings, CancellationToken cancellationToken = default)
    {
        await access.SetDeletedRetentionAsync(
            User.GetUserIdentity(), settings.DeletedRetentionDays, cancellationToken);
        return NoContent();
    }

    /// <summary>The public key the caller's files are encrypted to. An app checks it against its private key.</summary>
    [HttpGet("key")]
    [RequireAccess]
    [ProducesResponseType<PublicKeyBody>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetKeyAsync(CancellationToken cancellationToken = default) =>
        await access.GetPublicKeyAsync(User.GetUserIdentity(), cancellationToken) is { } key
            ? Ok(new PublicKeyBody(key))
            : Refuse(StatusCodes.Status404NotFound, "no_key", "The account has no public key.");

    /// <summary>
    /// Turns encryption on by storing the public key. 204 when there was nothing to encrypt, 202 when the server
    /// has begun encrypting what is stored. The private key is never sent.
    /// </summary>
    [HttpPut("key")]
    [RequireAccess]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SetKeyAsync(PublicKeyBody body, CancellationToken cancellationToken = default) =>
        encryption.IsKey(body.PublicKey)
            ? Answer(await encryption.TurnOnAsync(User.GetUserIdentity(), body.PublicKey, cancellationToken))
            : RefuseKey();

    /// <summary>Starts replacing the key. The device then rewrites the header of each item.</summary>
    [HttpPost("key/replacement")]
    [RequireAccess]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ReplaceKeyAsync(
        ReplaceKeyBody body, CancellationToken cancellationToken = default) =>
        encryption.IsKey(body.PublicKey)
            ? Answer(await encryption.StartReplacementAsync(
                User.GetUserIdentity(), body.PublicKey, body.Folders, cancellationToken))
            : RefuseKey();

    /// <summary>Gives up a replacement, and goes back to the old key.</summary>
    [HttpDelete("key/replacement")]
    [RequireAccess]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CancelReplacementAsync(CancellationToken cancellationToken = default) =>
        Answer(await encryption.CancelReplacementAsync(User.GetUserIdentity(), cancellationToken));

    /// <summary>What is still on the old key, with the headers to rewrite.</summary>
    [HttpGet("key/replacement/items")]
    [LargeContent]
    [RequireAccess]
    [ProducesResponseType<ReplacementPage>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ListReplacementItemsAsync(
        string? after = null,
        [Range(1, 500)] int limit = 100,
        CancellationToken cancellationToken = default) =>
        await encryption.ListReplacementItemsAsync(User.GetUserIdentity(), after, limit, cancellationToken)
            is { } page
            ? Ok(page)
            : RefuseNotReplacing();

    /// <summary>Stores the headers the device rewrote for the new key.</summary>
    [HttpPut("key/replacement/items")]
    [LargeContent]
    [RequireAccess]
    [ProducesResponseType<ReplacementProgress>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ReplaceHeadersAsync(
        HeaderSet body, CancellationToken cancellationToken = default)
    {
        string?[] codes =
        [
            .. (body.Files ?? []).Select(f => f.ContentTag),
            .. (body.Thumbnails ?? []).Select(t => t.Code),
            .. (body.Records ?? []).Select(r => r.Code),
            .. (body.Records ?? []).Where(r => r.DeleteCode is not null).Select(r => r.DeleteCode),
            .. (body.Replaced ?? []).Select(v => v.Code),
            .. (body.Folders ?? []).Select(f => f.Sha256),
        ];
        if (!codes.All(Hex.Is32Bytes))
        {
            return RefuseCode();
        }

        return await encryption.ReplaceHeadersAsync(User.GetUserIdentity(), body, cancellationToken) is { } progress
            ? Ok(progress)
            : RefuseNotReplacing();
    }

    /// <summary>Items that are not on the current key, which a cancelled replacement can leave.</summary>
    [HttpGet("key/others")]
    [RequireAccess]
    [ProducesResponseType<OtherKeyItems>(StatusCodes.Status200OK)]
    public async Task<OtherKeyItems> ListOtherKeyItemsAsync(CancellationToken cancellationToken = default) =>
        await encryption.ListOtherKeyItemsAsync(User.GetUserIdentity(), cancellationToken);

    /// <summary>What the server encrypted and the device has still to make codes for.</summary>
    [HttpGet("encryption/unsigned")]
    [RequireAccess]
    [ProducesResponseType<UnsignedPage>(StatusCodes.Status200OK)]
    public async Task<UnsignedPage> ListUnsignedAsync(
        string? after = null,
        [Range(1, 500)] int limit = 100,
        CancellationToken cancellationToken = default) =>
        await encryption.ListUnsignedAsync(User.GetUserIdentity(), after, limit, cancellationToken);

    /// <summary>Stores the codes the device made.</summary>
    [HttpPut("encryption/codes")]
    [RequireAccess]
    [ProducesResponseType<SkippedItems>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SetCodesAsync(CodeSet body, CancellationToken cancellationToken = default)
    {
        string?[] hashes =
        [
            .. (body.Thumbnails ?? []).SelectMany(t => new[] { t.PayloadSha256, t.Code }),
            .. (body.Records ?? []).SelectMany(r => new[] { r.PayloadSha256, r.Code, r.DeleteCode ?? r.Code }),
            .. (body.Replaced ?? []).SelectMany(v => new[] { v.PayloadSha256, v.Code }),
        ];
        if (!hashes.All(Hex.Is32Bytes))
        {
            return RefuseCode();
        }

        return await encryption.SetCodesAsync(User.GetUserIdentity(), body, cancellationToken) is { } skipped
            ? Ok(new SkippedItems(skipped))
            : Refuse(
                StatusCodes.Status409Conflict,
                "not_signing",
                "The account is not waiting for codes made with this key.");
    }

    private IActionResult Answer(EncryptionResult result)
    {
        switch (result.Outcome)
        {
            case EncryptionOutcome.Done:
                return NoContent();
            case EncryptionOutcome.Started:
                return Accepted();
            case EncryptionOutcome.KeyExists:
                return Refuse(
                    StatusCodes.Status409Conflict, "key_exists", "The account already has a different key.");
            case EncryptionOutcome.TagsMissing:
                var refusal = Refuse(
                    StatusCodes.Status409Conflict, "content_tags_missing", "Some files have no content tag yet.");
                ((ProblemDetails)refusal.Value!).Extensions["missing"] = result.Missing;
                return refusal;
            case EncryptionOutcome.ReplacementInProgress:
                return Refuse(
                    StatusCodes.Status409Conflict,
                    "replacement_in_progress",
                    "A key replacement is under way.");
            case EncryptionOutcome.AppUpdateNeeded:
                return Refuse(
                    StatusCodes.Status409Conflict,
                    "app_update_needed",
                    "Update the app before changing the key: this one would lose the names of your folders.");
            case EncryptionOutcome.NotOn:
                return Refuse(
                    StatusCodes.Status409Conflict, "encryption_not_on", "Encryption is not fully on.");
            default:
                return RefuseNotReplacing();
        }
    }

    private ObjectResult RefuseKey() =>
        Refuse(StatusCodes.Status400BadRequest, "invalid_key", "That is not an age public key.");

    private ObjectResult RefuseCode() =>
        Refuse(
            StatusCodes.Status400BadRequest,
            "invalid_code",
            "Codes, tags and hashes are 64 lowercase hex characters.");

    private ObjectResult RefuseNotReplacing() =>
        Refuse(StatusCodes.Status409Conflict, "not_replacing", "No key replacement is under way.");

    private ObjectResult Refuse(int status, string code, string detail) =>
        Problem(detail, statusCode: status, extensions: new Dictionary<string, object?> { ["code"] = code });
}
