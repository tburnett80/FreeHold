using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net.Mime;
using FreeHold.Api.Http;
using FreeHold.Core.Managers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace FreeHold.Api.Controllers;

/// <param name="PublicKey">The key encryption is about to be turned on with.</param>
public sealed record ContentTagsBody(string PublicKey, IReadOnlyList<FileContentTag> Tags);

/// <param name="Name">The new name of an unencrypted file. Null leaves it.</param>
/// <param name="Folder">Its new folder, or "/" for the top. Null leaves it.</param>
/// <param name="Key">The age recipient "info" is encrypted to.</param>
/// <param name="Info">The whole new details file of an encrypted file.</param>
public sealed record DetailsBody(string? Name = null, string? Folder = null, string? Key = null, byte[]? Info = null);

[ApiController]
[Route("api/v1/files")]
[RequireAccess]
public sealed class FilesController(
    IFileManager files,
    IThumbnailManager thumbnails,
    ThumbnailLimits thumbnailLimits,
    IEncryptionManager encryption) : ControllerBase
{
    private const int MaxTags = 500;

    private const int MaxNameLength = 1024;
    private const int MaxContentTypeLength = 255;
    private const string TakenAtHeader = "FreeHold-Taken-At";
    private const string GroupHeader = "FreeHold-Group";
    private const string OffsetHeader = "Upload-Offset";
    private const string LengthHeader = "Upload-Length";
    private const string FolderHeader = "FreeHold-Folder";
    private const string ContentTagHeader = "FreeHold-Content-Tag";
    private const string KeyHeader = "FreeHold-Key";
    private const string CodeHeader = "FreeHold-Code";
    private const string InfoHeader = "FreeHold-Info";
    private const string EditOfHeader = "FreeHold-Edit-Of";
    private const int MaxInfoBytes = 12 * 1024;

    private static readonly string[] TakenAtFormats = ["yyyy-MM-dd'T'HH:mm:sszzz", "yyyy-MM-dd'T'HH:mm:ss'Z'"];

    /// <summary>
    /// Stores the content tags of files before encryption is turned on, so that an app can still recognise them
    /// once the server has encrypted them.
    /// </summary>
    [HttpPut("content-tags")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SetContentTagsAsync(
        ContentTagsBody body, CancellationToken cancellationToken = default)
    {
        if (!encryption.IsKey(body.PublicKey))
        {
            return Refuse(StatusCodes.Status400BadRequest, "invalid_key", "That is not an age public key.");
        }

        if (body.Tags.Count > MaxTags || body.Tags.Any(tag => tag is null || !Hex.Is32Bytes(tag.ContentTag)))
        {
            return Refuse(
                StatusCodes.Status400BadRequest,
                "invalid_content_tag",
                $"Send at most {MaxTags} tags, each 64 lowercase hex characters.");
        }

        await encryption.SetContentTagsAsync(User.GetUserIdentity(), body.PublicKey, body.Tags, cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// Stores a file. Sending the same file again with the same id is safe. An interrupted upload can be continued:
    /// ask how much arrived, then send the rest with that offset. The other headers describe the whole file.
    /// </summary>
    /// <param name="id">A new random id chosen by the client.</param>
    /// <param name="contentDigest">The content's SHA-256, as "sha-256=:base64:" (RFC 9530).</param>
    /// <param name="contentDisposition">The file's name, as "attachment; filename*=UTF-8''name" (RFC 6266).</param>
    /// <param name="takenAt">When a photo or video was taken, in the time where it was taken, such as
    /// "2026-12-29T18:20:00-05:00". The file is kept in the folder for that month.</param>
    /// <param name="group">A random id shared by files that make up one item, such as a Live Photo.</param>
    /// <param name="offset">How much of the file the server already has. The body is what comes after it.</param>
    /// <param name="folder">Where to keep the file instead, relative to the user's own folder, such as
    /// "Family/Scans". Percent-encoded UTF-8.</param>
    /// <param name="contentTag">64 lowercase hex characters that mean something only to the client, so that it can
    /// recognise content it sent before. Kept with the file. Required for an encrypted file.</param>
    /// <param name="key">The age recipient the file is encrypted to. Required on an encrypted account.</param>
    /// <param name="info">The encrypted details file, as base64. Required with "FreeHold-Key".</param>
    /// <param name="editOf">The id of the file this is the edited version of.</param>
    /// <param name="wholeLength">The size of the whole file, when it is sent in pieces. The body is then the piece
    /// at the offset, and 204 says how much the server has until the last one.</param>
    [HttpPut("{id:guid}")]
    [RawBody]
    [DisableRequestSizeLimit] // The size limits are checked by the manager.
    [ProducesResponseType<StoredFile>(StatusCodes.Status201Created)]
    [ProducesResponseType<StoredFile>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status408RequestTimeout)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status411LengthRequired)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status507InsufficientStorage)]
    public async Task<IActionResult> UploadAsync(
        Guid id,
        [FromHeader(Name = ContentDigest.HeaderName), Required] string contentDigest,
        [FromHeader(Name = "Content-Disposition")] string? contentDisposition = null,
        [FromHeader(Name = TakenAtHeader)] string? takenAt = null,
        [FromHeader(Name = GroupHeader)] string? group = null,
        [FromHeader(Name = OffsetHeader)] long offset = 0,
        [FromHeader(Name = FolderHeader)] string? folder = null,
        [FromHeader(Name = ContentTagHeader)] string? contentTag = null,
        [FromHeader(Name = KeyHeader)] string? key = null,
        [FromHeader(Name = InfoHeader)] string? info = null,
        [FromHeader(Name = EditOfHeader)] string? editOf = null,
        [FromHeader(Name = LengthHeader)] long? wholeLength = null,
        CancellationToken cancellationToken = default)
    {
        if (Request.ContentLength is not { } length)
        {
            return Refuse(StatusCodes.Status411LengthRequired, "length_required", "Content-Length is required.");
        }

        if (offset < 0 || offset > long.MaxValue - length)
        {
            return Refuse(StatusCodes.Status400BadRequest, "invalid_offset", $"{OffsetHeader} is not valid.");
        }

        if (wholeLength < offset + length)
        {
            return Refuse(
                StatusCodes.Status400BadRequest, "invalid_offset", $"The piece goes past {LengthHeader}.");
        }

        if (ContentDigest.ParseSha256(contentDigest) is not { } sha256)
        {
            return Refuse(
                StatusCodes.Status400BadRequest, "invalid_digest", "Content-Digest must have a sha-256 value.");
        }

        var encrypted = key is not null;
        if (encrypted && (contentDisposition is not null || takenAt is not null || folder is not null))
        {
            return Refuse(
                StatusCodes.Status400BadRequest,
                "details_not_allowed",
                "An encrypted file's name, time and folder go in FreeHold-Info only.");
        }

        var name = encrypted ? "" : ReadName(contentDisposition);
        if (name is null)
        {
            return Refuse(
                StatusCodes.Status400BadRequest,
                "invalid_name",
                $"Content-Disposition must have a file name of 1 to {MaxNameLength} characters.");
        }

        if (ReadContentType() is not { } contentType
            || (encrypted && contentType != MediaTypeNames.Application.Octet))
        {
            return Refuse(StatusCodes.Status400BadRequest, "invalid_content_type", "Content-Type is not valid.");
        }

        DateTimeOffset? taken = null;
        if (takenAt is not null)
        {
            if (!DateTimeOffset.TryParseExact(
                takenAt,
                TakenAtFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var parsed))
            {
                return Refuse(
                    StatusCodes.Status400BadRequest,
                    "invalid_taken_at",
                    $"{TakenAtHeader} must be a time with its offset, such as 2026-12-29T18:20:00-05:00.");
            }

            taken = parsed;
        }

        Guid? groupId = null;
        if (group is not null)
        {
            if (!Guid.TryParseExact(group, "D", out var parsed))
            {
                return Refuse(StatusCodes.Status400BadRequest, "invalid_group", $"{GroupHeader} must be a GUID.");
            }

            groupId = parsed;
        }

        // Headers carry ASCII. Anything else in one has not been encoded, and could be read more than one way.
        if (folder is not null && !folder.All(char.IsAscii))
        {
            return RefuseFolder();
        }

        if (contentTag is not null && (contentTag.Length != 64 || !contentTag.All(char.IsAsciiHexDigitLower)))
        {
            return Refuse(
                StatusCodes.Status400BadRequest,
                "invalid_content_tag",
                $"{ContentTagHeader} must be 64 lowercase hex characters.");
        }

        byte[]? details = null;
        if (encrypted)
        {
            if (contentTag is null)
            {
                return Refuse(
                    StatusCodes.Status400BadRequest,
                    "invalid_content_tag",
                    $"{ContentTagHeader} is required for an encrypted file.");
            }

            var buffer = new byte[MaxInfoBytes];
            if (info is null || !Convert.TryFromBase64String(info, buffer, out var written))
            {
                return Refuse(
                    StatusCodes.Status400BadRequest,
                    "invalid_info",
                    $"{InfoHeader} must be base64 of at most {MaxInfoBytes} bytes.");
            }

            details = buffer[..written];
        }

        Guid? original = null;
        if (editOf is not null)
        {
            if (!Guid.TryParseExact(editOf, "D", out var parsed) || parsed == id)
            {
                return Refuse(
                    StatusCodes.Status400BadRequest, "unknown_original", $"{EditOfHeader} must be another file's id.");
            }

            original = parsed;
        }

        var result = await files.UploadAsync(
            new UploadRequest(
                User.GetUserIdentity(),
                id,
                name,
                contentType,
                wholeLength ?? offset + length,
                sha256,
                Request.Body,
                taken,
                groupId,
                offset,
                folder is null ? null : Uri.UnescapeDataString(folder),
                contentTag,
                key,
                details,
                original,
                wholeLength is not null),
            cancellationToken);

        return result.Outcome switch
        {
            UploadOutcome.Created => Created((string?)null, result.File),
            UploadOutcome.AlreadyStored => Ok(result.File),
            UploadOutcome.Conflict => Refuse(
                StatusCodes.Status409Conflict, "id_in_use", "This id already belongs to a different file."),
            UploadOutcome.ContentMismatch => Refuse(
                StatusCodes.Status400BadRequest,
                "content_mismatch",
                "The content received does not match its stated size or checksum."),
            UploadOutcome.FileTooLarge => Refuse(
                StatusCodes.Status413PayloadTooLarge,
                "file_too_large",
                "The file is larger than this server accepts.",
                result.LimitBytes),
            UploadOutcome.UserLimitReached => Refuse(
                StatusCodes.Status507InsufficientStorage,
                "user_limit_reached",
                "The file does not fit in your storage limit.",
                result.LimitBytes),
            UploadOutcome.ServerStorageFull => Refuse(
                StatusCodes.Status507InsufficientStorage, "server_storage_full", "The server's storage is full."),
            UploadOutcome.UploadInProgress => Refuse(
                StatusCodes.Status409Conflict, "upload_in_progress", "This file is still being received. Try again."),
            UploadOutcome.Stalled => Refuse(
                StatusCodes.Status408RequestTimeout,
                "upload_stalled",
                "The upload stopped arriving. Ask how much arrived and continue."),
            UploadOutcome.InvalidFolder => RefuseFolder(),
            UploadOutcome.EncryptionRequired => Refuse(
                StatusCodes.Status409Conflict,
                "encryption_required",
                "The account is encrypted. Encrypt the file and send it again."),
            UploadOutcome.WrongKey => RefuseKey(result.CurrentKey),
            UploadOutcome.NotEncrypted => Refuse(
                StatusCodes.Status400BadRequest,
                "not_encrypted",
                "The file and its details must each be an age file for one X25519 recipient."),
            UploadOutcome.UnknownOriginal => Refuse(
                StatusCodes.Status400BadRequest, "unknown_original", "You have no file with the id it is an edit of."),
            UploadOutcome.FolderUnavailable => Refuse(
                StatusCodes.Status409Conflict,
                "folder_unavailable",
                "A file has the name of this folder, or it is a link. Choose another."),
            UploadOutcome.OffsetMismatch => RefuseOffset(result.OffsetBytes.GetValueOrDefault()),
            UploadOutcome.Incomplete => Stored(result.OffsetBytes.GetValueOrDefault()),
            _ => throw new InvalidOperationException($"Unknown upload outcome: {result.Outcome}."),
        };
    }

    /// <summary>
    /// Renames a file or moves it to another folder. For an encrypted file, send the new details file and the key it
    /// is encrypted to.
    /// </summary>
    [HttpPut("{id:guid}/details")]
    [ProducesResponseType<StoredFile>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status507InsufficientStorage)]
    public async Task<IActionResult> ChangeDetailsAsync(
        Guid id, DetailsBody body, CancellationToken cancellationToken = default)
    {
        if (body.Name is { } name && !IsName(name))
        {
            return Refuse(
                StatusCodes.Status400BadRequest,
                "invalid_name",
                $"A file name has 1 to {MaxNameLength} characters.");
        }

        if (body.Info is { Length: > MaxInfoBytes })
        {
            return Refuse(
                StatusCodes.Status400BadRequest, "invalid_info", $"info is at most {MaxInfoBytes} bytes.");
        }

        var result = await files.ChangeDetailsAsync(
            new FileDetailsChange(User.GetUserIdentity(), id, body.Name, body.Folder, body.Key, body.Info),
            cancellationToken);
        return result.Outcome switch
        {
            FileDetailsOutcome.Changed => Ok(result.File),
            FileDetailsOutcome.FileNotFound => Refuse(
                StatusCodes.Status404NotFound, "file_not_found", "You have no file with this id."),
            FileDetailsOutcome.InvalidFolder => Refuse(
                StatusCodes.Status400BadRequest, "invalid_folder", "folder does not name a usable folder."),
            FileDetailsOutcome.FolderUnavailable => Refuse(
                StatusCodes.Status409Conflict,
                "folder_unavailable",
                "A file has the name of this folder, or it is a link. Choose another."),
            FileDetailsOutcome.EncryptionRequired => Refuse(
                StatusCodes.Status409Conflict,
                "encryption_required",
                "The account is encrypted. Send the encrypted details."),
            FileDetailsOutcome.WrongKey => RefuseKey(result.CurrentKey),
            FileDetailsOutcome.NotEncrypted => Refuse(
                StatusCodes.Status400BadRequest, "not_encrypted", "The details must be an age file."),
            FileDetailsOutcome.DetailsNotAllowed => Refuse(
                StatusCodes.Status400BadRequest,
                "details_not_allowed",
                "An encrypted file's name and folder go in info only."),
            FileDetailsOutcome.EncryptionInProgress => Refuse(
                StatusCodes.Status409Conflict, "encryption_in_progress", "The account is being encrypted. Try later."),
            FileDetailsOutcome.ServerStorageFull => Refuse(
                StatusCodes.Status507InsufficientStorage, "server_storage_full", "The server's storage is full."),
            FileDetailsOutcome.Busy => Refuse(
                StatusCodes.Status409Conflict, "busy", "The file changed meanwhile. Try again."),
            _ => throw new InvalidOperationException($"Unknown outcome: {result.Outcome}."),
        };
    }

    /// <summary>
    /// Says in "Upload-Offset" how much of a file the server has: the offset to continue an upload from.
    /// </summary>
    [HttpHead("{id:guid}/upload")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> GetUploadOffsetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var offset = await files.GetUploadOffsetAsync(User.GetUserIdentity(), id, cancellationToken);
        Response.Headers[OffsetHeader] = offset.ToString(CultureInfo.InvariantCulture);
        Response.Headers.CacheControl = "no-store";
        return NoContent();
    }

    /// <summary>Lists the caller's files, oldest first.</summary>
    /// <param name="after">The "next" value of the previous page.</param>
    /// <param name="limit">The most files to return.</param>
    /// <param name="folder">Only the files directly in this folder, spelled as the folder list gives it.</param>
    [HttpGet]
    [ProducesResponseType<FilePage>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ListAsync(
        Guid? after = null,
        [Range(1, 500)] int limit = 100,
        string? folder = null,
        CancellationToken cancellationToken = default)
    {
        var page = await files.ListAsync(User.GetUserIdentity(), after, limit, folder, cancellationToken);
        return page is null
            ? Refuse(StatusCodes.Status400BadRequest, "invalid_after", "\"after\" is not one of your files.")
            : Ok(page);
    }

    /// <summary>
    /// Lists what changed among the caller's files, those in the bin and erased too. Ask first with no list and
    /// "after" 0, then send back the answer's list and "next". 409 with "list_reset" means: forget what you have and
    /// ask as the first time.
    /// </summary>
    /// <param name="list">The "list" of an earlier answer.</param>
    /// <param name="after">The "next" of an earlier answer.</param>
    /// <param name="limit">The most files to return.</param>
    [HttpGet("changes")]
    [ProducesResponseType<FileChangePage>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ListChangesAsync(
        string? list = null,
        [Range(0, long.MaxValue)] long after = 0,
        [Range(1, 500)] int limit = 500,
        CancellationToken cancellationToken = default)
    {
        var page = await files.ListChangesAsync(User.GetUserIdentity(), list, after, limit, cancellationToken);
        return page is null
            ? Refuse(StatusCodes.Status409Conflict, "list_reset", "Ask for the whole list again.")
            : Ok(page);
    }

    /// <summary>Lists the folders that hold the caller's files, and the folders above those.</summary>
    [HttpGet("folders")]
    [ProducesResponseType<FolderList>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListFoldersAsync(CancellationToken cancellationToken = default) =>
        Ok(new FolderList(await files.ListFoldersAsync(User.GetUserIdentity(), cancellationToken)));

    /// <summary>Downloads a file's content, or the part a "Range" header asks for.</summary>
    [HttpGet("{id:guid}")]
    [ProducesResponseType<FileStreamResult>(StatusCodes.Status200OK, MediaTypeNames.Application.Octet)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DownloadAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var download = await files.DownloadAsync(User.GetUserIdentity(), id, cancellationToken);
        if (download is null)
        {
            return Refuse(StatusCodes.Status404NotFound, "file_not_found", "You have no file with this id.");
        }

        // It is the checksum of what is sent, so it cannot go with a part.
        if (!Request.Headers.ContainsKey(HeaderNames.Range))
        {
            Response.Headers[ContentDigest.HeaderName] = ContentDigest.Format(download.File.Sha256);
        }

        Response.Headers.XContentTypeOptions = "nosniff";
        if (download.File.Key is { } key)
        {
            Response.Headers[KeyHeader] = key;
        }

        // Parts let the web app play a video while it downloads, and jump around in it.
        return File(
            download.Content, download.File.ContentType ?? MediaTypeNames.Application.Octet, download.File.Name,
            enableRangeProcessing: true);
    }

    /// <summary>
    /// Stores the thumbnail the client made of a file, replacing any there is. The server keeps the bytes as they are.
    /// </summary>
    /// <param name="id">The file's id. The file must be stored already.</param>
    /// <param name="contentDigest">The thumbnail's SHA-256, as "sha-256=:base64:" (RFC 9530).</param>
    /// <param name="key">The age recipient it is encrypted to, for an encrypted file.</param>
    /// <param name="code">64 lowercase hex characters that the client checks it by, for an encrypted file.</param>
    [HttpPut("{id:guid}/thumbnail")]
    [RawBody]
    [DisableRequestSizeLimit] // The size limit is checked by the manager.
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status411LengthRequired)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status507InsufficientStorage)]
    public async Task<IActionResult> UploadThumbnailAsync(
        Guid id,
        [FromHeader(Name = ContentDigest.HeaderName), Required] string contentDigest,
        [FromHeader(Name = KeyHeader)] string? key = null,
        [FromHeader(Name = CodeHeader)] string? code = null,
        CancellationToken cancellationToken = default)
    {
        if (Request.ContentLength is not { } length)
        {
            return Refuse(StatusCodes.Status411LengthRequired, "length_required", "Content-Length is required.");
        }

        if (code is not null && !Hex.Is32Bytes(code))
        {
            return Refuse(
                StatusCodes.Status400BadRequest, "invalid_code", $"{CodeHeader} must be 64 lowercase hex characters.");
        }

        if (length == 0)
        {
            return Refuse(StatusCodes.Status400BadRequest, "empty_thumbnail", "The thumbnail is empty.");
        }

        if (ContentDigest.ParseSha256(contentDigest) is not { } sha256)
        {
            return Refuse(
                StatusCodes.Status400BadRequest, "invalid_digest", "Content-Digest must have a sha-256 value.");
        }

        var outcome = await thumbnails.SaveAsync(
            new ThumbnailUpload(User.GetUserIdentity(), id, length, sha256, Request.Body, key, code),
            cancellationToken);

        return outcome switch
        {
            ThumbnailOutcome.Stored => NoContent(),
            ThumbnailOutcome.FileNotFound => Refuse(
                StatusCodes.Status404NotFound, "file_not_found", "You have no file with this id."),
            ThumbnailOutcome.TooLarge => Refuse(
                StatusCodes.Status413PayloadTooLarge,
                "thumbnail_too_large",
                "The thumbnail is larger than this server accepts.",
                thumbnailLimits.MaxBytes),
            ThumbnailOutcome.ContentMismatch => Refuse(
                StatusCodes.Status400BadRequest,
                "content_mismatch",
                "The content received does not match its stated size or checksum."),
            ThumbnailOutcome.ServerStorageFull => Refuse(
                StatusCodes.Status507InsufficientStorage, "server_storage_full", "The server's storage is full."),
            ThumbnailOutcome.WrongKey => Refuse(
                StatusCodes.Status409Conflict,
                "wrong_key",
                "An encrypted file's thumbnail needs the current key and a code."),
            ThumbnailOutcome.NotEncrypted => Refuse(
                StatusCodes.Status400BadRequest, "not_encrypted", "The thumbnail must be an age file."),
            ThumbnailOutcome.EncryptionInProgress => Refuse(
                StatusCodes.Status409Conflict, "encryption_in_progress", "This file is not encrypted yet. Try later."),
            _ => throw new InvalidOperationException($"Unknown thumbnail outcome: {outcome}."),
        };
    }

    /// <summary>Removes a file's thumbnail and keeps the file. Another can be uploaded afterwards.</summary>
    [HttpDelete("{id:guid}/thumbnail")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteThumbnailAsync(Guid id, CancellationToken cancellationToken = default) =>
        await thumbnails.DeleteAsync(User.GetUserIdentity(), id, cancellationToken)
            ? NoContent()
            : Refuse(StatusCodes.Status404NotFound, "thumbnail_not_found", "There is no thumbnail for this id.");

    /// <summary>Downloads a file's thumbnail, also while the file is in the bin.</summary>
    [HttpGet("{id:guid}/thumbnail")]
    [ProducesResponseType<FileStreamResult>(StatusCodes.Status200OK, MediaTypeNames.Application.Octet)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DownloadThumbnailAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var thumbnail = await thumbnails.OpenAsync(User.GetUserIdentity(), id, cancellationToken);
        if (thumbnail is null)
        {
            return Refuse(StatusCodes.Status404NotFound, "thumbnail_not_found", "There is no thumbnail for this id.");
        }

        // What the bytes are is for the client to know: it may have encrypted them.
        Response.Headers.XContentTypeOptions = "nosniff";
        if (thumbnail.Key is { } key)
        {
            Response.Headers[KeyHeader] = key;
        }

        if (thumbnail.Code is { } code)
        {
            Response.Headers[CodeHeader] = code;
        }

        return File(thumbnail.Content, MediaTypeNames.Application.Octet);
    }

    /// <summary>Moves a file to the bin. It can be restored until the server erases it.</summary>
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
        await files.DeleteAsync(User.GetUserIdentity(), id, cancellationToken)
            ? NoContent()
            : Refuse(StatusCodes.Status404NotFound, "file_not_found", "You have no file with this id.");

    /// <summary>Lists the files in the caller's bin, oldest first.</summary>
    /// <param name="after">The "next" value of the previous page.</param>
    /// <param name="limit">The most files to return.</param>
    [HttpGet("deleted")]
    [ProducesResponseType<FilePage>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ListDeletedAsync(
        Guid? after = null,
        [Range(1, 500)] int limit = 100,
        CancellationToken cancellationToken = default)
    {
        var page = await files.ListDeletedAsync(User.GetUserIdentity(), after, limit, cancellationToken);
        return page is null
            ? Refuse(StatusCodes.Status400BadRequest, "invalid_after", "\"after\" is not one of your files.")
            : Ok(page);
    }

    /// <summary>Takes a file out of the bin.</summary>
    [HttpPost("{id:guid}/restore")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RestoreAsync(Guid id, CancellationToken cancellationToken = default) =>
        await files.RestoreAsync(User.GetUserIdentity(), id, cancellationToken)
            ? NoContent()
            : Refuse(StatusCodes.Status404NotFound, "file_not_found", "You have no file with this id.");

    /// <summary>Erases a file in the bin for good.</summary>
    [HttpDelete("deleted/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> EraseAsync(Guid id, CancellationToken cancellationToken = default) =>
        await files.EraseAsync(User.GetUserIdentity(), id, cancellationToken)
            ? NoContent()
            : Refuse(StatusCodes.Status404NotFound, "file_not_found", "Your bin has no file with this id.");

    /// <summary>Erases everything in the bin for good.</summary>
    [HttpDelete("deleted")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> EmptyBinAsync(CancellationToken cancellationToken = default)
    {
        await files.EmptyBinAsync(User.GetUserIdentity(), cancellationToken);
        return NoContent();
    }

    private NoContentResult Stored(long offset)
    {
        Response.Headers[OffsetHeader] = offset.ToString(CultureInfo.InvariantCulture);
        return NoContent();
    }

    private static bool IsName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= MaxNameLength && !name.Any(char.IsControl);

    private ObjectResult RefuseKey(string? current)
    {
        var refusal = Refuse(StatusCodes.Status409Conflict, "wrong_key", "The account takes another key.");
        ((ProblemDetails)refusal.Value!).Extensions["currentKey"] = current;
        return refusal;
    }

    private ObjectResult RefuseFolder() =>
        Refuse(StatusCodes.Status400BadRequest, "invalid_folder", $"{FolderHeader} does not name a usable folder.");

    private ObjectResult RefuseOffset(long offset)
    {
        Response.Headers[OffsetHeader] = offset.ToString(CultureInfo.InvariantCulture);
        var refusal = Refuse(
            StatusCodes.Status409Conflict, "offset_mismatch", "The upload does not continue from that offset.");
        ((ProblemDetails)refusal.Value!).Extensions["offsetBytes"] = offset;
        return refusal;
    }

    private static string? ReadName(string? contentDisposition)
    {
        if (!ContentDispositionHeaderValue.TryParse(contentDisposition, out var header))
        {
            return null;
        }

        var name = header.FileNameStar.HasValue
            ? header.FileNameStar.Value
            : HeaderUtilities.RemoveQuotes(header.FileName).Value;
        return name is not null && IsName(name) ? name : null;
    }

    private string? ReadContentType()
    {
        if (string.IsNullOrEmpty(Request.ContentType))
        {
            return MediaTypeNames.Application.Octet;
        }

        return Request.ContentType.Length <= MaxContentTypeLength
            && MediaTypeHeaderValue.TryParse(Request.ContentType, out _)
                ? Request.ContentType
                : null;
    }

    // "code" lets apps tell refusals apart without reading the text.
    private ObjectResult Refuse(int status, string code, string detail, long? limitBytes = null)
    {
        var extensions = new Dictionary<string, object?> { ["code"] = code };
        if (limitBytes is not null)
        {
            extensions["limitBytes"] = limitBytes;
        }

        return Problem(detail, statusCode: status, extensions: extensions);
    }
}
