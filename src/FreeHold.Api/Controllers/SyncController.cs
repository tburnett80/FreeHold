using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using FreeHold.Api.Http;
using FreeHold.Core.Managers;
using Microsoft.AspNetCore.Mvc;

namespace FreeHold.Api.Controllers;

/// <param name="Content">The record as base64, encrypted by the client if the account is.</param>
/// <param name="EditedAt">When the user made the change.</param>
/// <param name="BaseVersion">The version this change started from. Null for a new record.</param>
/// <param name="Key">The age recipient the content is encrypted to, on an encrypted account.</param>
/// <param name="Code">64 lowercase hex characters that the client checks the content by, on an encrypted account.
/// </param>
/// <param name="ContentSha256">The SHA-256 of the content, as 64 lowercase hex characters. When given, content that
/// arrived different is refused.</param>
public sealed record RecordBody(
    byte[] Content,
    DateTimeOffset? EditedAt,
    long? BaseVersion = null,
    string? Key = null,
    string? Code = null,
    string? ContentSha256 = null);

/// <summary>Contacts and calendar entries, kept the same on all of a user's devices.</summary>
[ApiController]
[Route("api/v1/sync/{kind:regex(^(contacts|events)$)}")]
[RequireAccess]
public sealed class SyncController(ISyncManager sync, SyncLimits limits) : ControllerBase
{
    private const string KeyHeader = "FreeHold-Key";
    private const string CodeHeader = "FreeHold-Code";

    /// <summary>
    /// What changed since a version, deletes included. Start with no "list" and "after" 0, then send back the answer's
    /// list and "next". 409 with "list_reset" means: forget what you have and start again.
    /// </summary>
    /// <param name="kind">"contacts" or "events".</param>
    /// <param name="list">The "list" of an earlier answer.</param>
    /// <param name="after">The "next" value of the last answer, or 0 for everything.</param>
    /// <param name="limit">The most records to return.</param>
    [HttpGet]
    [LargeContent]
    [ProducesResponseType<ChangePage>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ListAsync(
        string kind,
        string? list = null,
        [Range(0, long.MaxValue)] long after = 0,
        [Range(1, 500)] int limit = 100,
        CancellationToken cancellationToken = default)
    {
        var result = await sync.ListChangesAsync(
            User.GetUserIdentity(), kind, list, after, limit, cancellationToken);
        if (result.ListReset)
        {
            return Refuse(StatusCodes.Status409Conflict, "list_reset", "Ask for the whole list again.");
        }

        return result.Value is { } page ? Ok(page) : RefuseWhileEncrypting();
    }

    /// <summary>
    /// Adds or changes a record, or brings back a deleted one. The last change to arrive wins, and a version it
    /// replaces that the device had not seen is kept.
    /// </summary>
    [HttpPut("{id:guid}")]
    [LargeContent]
    [ProducesResponseType<SyncRecord>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status507InsufficientStorage)]
    public async Task<IActionResult> PutAsync(
        string kind, Guid id, RecordBody body, CancellationToken cancellationToken = default)
    {
        if (body.Content is not { Length: > 0 })
        {
            return Refuse(StatusCodes.Status400BadRequest, "empty_record", "The record is empty.");
        }

        if (body.EditedAt is not { } editedAt)
        {
            return Refuse(StatusCodes.Status400BadRequest, "missing_edit_time", "editedAt is required.");
        }

        if (body.Content.Length > limits.MaxContentBytes)
        {
            return Refuse(StatusCodes.Status413PayloadTooLarge, "record_too_large", "The record is too large.");
        }

        if (body.Code is not null && !Hex.Is32Bytes(body.Code))
        {
            return RefuseCode();
        }

        if (body.ContentSha256 is { } stated)
        {
            if (!Hex.Is32Bytes(stated))
            {
                return Refuse(
                    StatusCodes.Status400BadRequest,
                    "invalid_digest",
                    "contentSha256 must be 64 lowercase hex characters.");
            }

            // Against the very bytes that are about to be stored.
            if (Convert.ToHexStringLower(SHA256.HashData(body.Content)) != stated)
            {
                return Refuse(
                    StatusCodes.Status400BadRequest,
                    "content_mismatch",
                    "The content received does not match its stated checksum.");
            }
        }

        return Answer(await sync.WriteAsync(
            new RecordWrite(
                User.GetUserIdentity(), kind, id, body.Content, editedAt, body.BaseVersion, body.Key, body.Code),
            cancellationToken));
    }

    /// <summary>Deletes a record. It can be brought back until the server erases it.</summary>
    /// <param name="key">The age recipient the delete's code was made with, on an encrypted account.</param>
    /// <param name="code">The delete's code, on an encrypted account.</param>
    [HttpDelete("{id:guid}")]
    [LargeContent]
    [ProducesResponseType<SyncRecord>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteAsync(
        string kind,
        Guid id,
        [Required] DateTimeOffset? editedAt,
        long? baseVersion = null,
        [FromHeader(Name = KeyHeader)] string? key = null,
        [FromHeader(Name = CodeHeader)] string? code = null,
        CancellationToken cancellationToken = default) =>
        code is not null && !Hex.Is32Bytes(code)
            ? RefuseCode()
            : Answer(await sync.WriteAsync(
                new RecordWrite(User.GetUserIdentity(), kind, id, null, editedAt!.Value, baseVersion, key, code),
                cancellationToken));

    /// <summary>The versions that were kept when two devices changed a record.</summary>
    [HttpGet("replaced")]
    [LargeContent]
    [ProducesResponseType<ReplacedPage>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ListReplacedAsync(
        string kind,
        Guid? after = null,
        [Range(1, 500)] int limit = 100,
        CancellationToken cancellationToken = default) =>
        (await sync.ListReplacedAsync(User.GetUserIdentity(), kind, after, limit, cancellationToken)).Value
            is { } page
            ? Ok(page)
            : RefuseWhileEncrypting();

    /// <summary>Erases a kept version for good.</summary>
    [HttpDelete("replaced/{entryId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> EraseReplacedAsync(
        string kind, Guid entryId, CancellationToken cancellationToken = default) =>
        await sync.EraseReplacedAsync(User.GetUserIdentity(), kind, entryId, cancellationToken)
            ? NoContent()
            : RefuseNotFound();

    /// <summary>Erases a deleted record for good.</summary>
    [HttpDelete("deleted/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> EraseDeletedAsync(
        string kind, Guid id, CancellationToken cancellationToken = default) =>
        await sync.EraseDeletedAsync(User.GetUserIdentity(), kind, id, cancellationToken)
            ? NoContent()
            : RefuseNotFound();

    private IActionResult Answer(RecordWriteResult result)
    {
        switch (result.Outcome)
        {
            case RecordWriteOutcome.Stored:
                return Ok(result.Record);
            case RecordWriteOutcome.LimitReached:
                var full = Refuse(
                    StatusCodes.Status507InsufficientStorage,
                    "user_limit_reached",
                    "The record does not fit in your storage limit.");
                ((ProblemDetails)full.Value!).Extensions["limitBytes"] = result.LimitBytes;
                return full;
            case RecordWriteOutcome.ServerStorageFull:
                return Refuse(
                    StatusCodes.Status507InsufficientStorage, "server_storage_full", "The server's storage is full.");
            case RecordWriteOutcome.WrongKey:
                var wrong = Refuse(
                    StatusCodes.Status409Conflict,
                    "wrong_key",
                    "An encrypted account needs the current key and a code.");
                ((ProblemDetails)wrong.Value!).Extensions["currentKey"] = result.CurrentKey;
                return wrong;
            case RecordWriteOutcome.NotEncrypted:
                return Refuse(StatusCodes.Status400BadRequest, "not_encrypted", "The content must be an age file.");
            case RecordWriteOutcome.EncryptionInProgress:
                return RefuseWhileEncrypting();
            case RecordWriteOutcome.Busy:
                return Refuse(StatusCodes.Status409Conflict, "busy", "The record kept changing. Try again.");
            default:
                return RefuseNotFound();
        }
    }

    private ObjectResult RefuseNotFound() =>
        Refuse(StatusCodes.Status404NotFound, "record_not_found", "You have no record with this id.");

    private ObjectResult RefuseCode() =>
        Refuse(StatusCodes.Status400BadRequest, "invalid_code", "A code is 64 lowercase hex characters.");

    private ObjectResult RefuseWhileEncrypting() =>
        Refuse(
            StatusCodes.Status409Conflict,
            "encryption_in_progress",
            "The account is being encrypted. Try again later.");

    private ObjectResult Refuse(int status, string code, string detail) =>
        Problem(detail, statusCode: status, extensions: new Dictionary<string, object?> { ["code"] = code });
}
