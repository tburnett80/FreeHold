using FreeHold.Api.Http;
using FreeHold.Core.Managers;
using Microsoft.AspNetCore.Mvc;

namespace FreeHold.Api.Controllers;

/// <param name="Path">The folder of an unencrypted account.</param>
/// <param name="Key">The age recipient "info" is encrypted to.</param>
/// <param name="Info">The encrypted details of an encrypted account's folder.</param>
public sealed record FolderBody(string? Path = null, string? Key = null, byte[]? Info = null);

/// <summary>Folders a user created, which stay while empty.</summary>
[ApiController]
[Route("api/v1/folders")]
[RequireAccess]
public sealed class FoldersController(IFolderManager folders) : ControllerBase
{
    private const int MaxInfoBytes = 12 * 1024;

    [HttpGet]
    [ProducesResponseType<StoredFolders>(StatusCodes.Status200OK)]
    public async Task<StoredFolders> ListAsync(CancellationToken cancellationToken = default) =>
        await folders.ListAsync(User.GetUserIdentity(), cancellationToken);

    /// <summary>Creates a folder, or renames or moves the one with this id.</summary>
    [HttpPut("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status507InsufficientStorage)]
    public async Task<IActionResult> SaveAsync(
        Guid id, FolderBody body, CancellationToken cancellationToken = default)
    {
        if (body.Info is { Length: > MaxInfoBytes })
        {
            return Refuse(
                StatusCodes.Status400BadRequest, "invalid_info", $"info is at most {MaxInfoBytes} bytes.");
        }

        var result = await folders.SaveAsync(
            new FolderChange(User.GetUserIdentity(), id, body.Path, body.Key, body.Info), cancellationToken);
        switch (result.Outcome)
        {
            case FolderOutcome.Stored:
                return NoContent();
            case FolderOutcome.InvalidFolder:
                return Refuse(
                    StatusCodes.Status400BadRequest, "invalid_folder", "path does not name a usable folder.");
            case FolderOutcome.EncryptionRequired:
                return Refuse(
                    StatusCodes.Status409Conflict,
                    "encryption_required",
                    "The account is encrypted. Send the encrypted details.");
            case FolderOutcome.WrongKey:
                var wrong = Refuse(StatusCodes.Status409Conflict, "wrong_key", "The account takes another key.");
                ((ProblemDetails)wrong.Value!).Extensions["currentKey"] = result.CurrentKey;
                return wrong;
            case FolderOutcome.NotEncrypted:
                return Refuse(StatusCodes.Status400BadRequest, "not_encrypted", "The details must be an age file.");
            case FolderOutcome.DetailsNotAllowed:
                return Refuse(
                    StatusCodes.Status400BadRequest,
                    "details_not_allowed",
                    "An encrypted folder's path goes in info only.");
            case FolderOutcome.EncryptionInProgress:
                return Refuse(
                    StatusCodes.Status409Conflict,
                    "encryption_in_progress",
                    "The account is being encrypted. Try later.");
            case FolderOutcome.TooMany:
                return Refuse(
                    StatusCodes.Status409Conflict, "too_many_folders", "You cannot create more folders.");
            default:
                return Refuse(
                    StatusCodes.Status507InsufficientStorage, "server_storage_full", "The server's storage is full.");
        }
    }

    /// <summary>Removes the stored folder, never a file.</summary>
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
        await folders.DeleteAsync(User.GetUserIdentity(), id, cancellationToken)
            ? NoContent()
            : Refuse(StatusCodes.Status404NotFound, "folder_not_found", "You have no folder with this id.");

    private ObjectResult Refuse(int status, string code, string detail) =>
        Problem(detail, statusCode: status, extensions: new Dictionary<string, object?> { ["code"] = code });
}
