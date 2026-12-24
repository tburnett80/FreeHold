using System.ComponentModel.DataAnnotations;
using System.Net.Mime;
using FreeHold.Api.Http;
using FreeHold.Core.Managers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace FreeHold.Api.Controllers;

[ApiController]
[Route("api/v1/files")]
public sealed class FilesController(IFileManager files) : ControllerBase
{
    private const int MaxNameLength = 1024;
    private const int MaxContentTypeLength = 255;

    /// <summary>Stores a file. Sending the same file again with the same id is safe.</summary>
    /// <param name="id">A new random id chosen by the client.</param>
    /// <param name="contentDigest">The content's SHA-256, as "sha-256=:base64:" (RFC 9530).</param>
    /// <param name="contentDisposition">The file's name, as "attachment; filename*=UTF-8''name" (RFC 6266).</param>
    [HttpPut("{id:guid}")]
    [RawBody]
    [DisableRequestSizeLimit] // The size limits are checked by the manager.
    [ProducesResponseType<StoredFile>(StatusCodes.Status201Created)]
    [ProducesResponseType<StoredFile>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status411LengthRequired)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status507InsufficientStorage)]
    public async Task<IActionResult> UploadAsync(
        Guid id,
        [FromHeader(Name = ContentDigest.HeaderName), Required] string contentDigest,
        [FromHeader(Name = "Content-Disposition"), Required] string contentDisposition,
        CancellationToken cancellationToken = default)
    {
        if (Request.ContentLength is not { } length)
        {
            return Refuse(StatusCodes.Status411LengthRequired, "length_required", "Content-Length is required.");
        }

        if (ContentDigest.ParseSha256(contentDigest) is not { } sha256)
        {
            return Refuse(
                StatusCodes.Status400BadRequest, "invalid_digest", "Content-Digest must have a sha-256 value.");
        }

        if (ReadName(contentDisposition) is not { } name)
        {
            return Refuse(
                StatusCodes.Status400BadRequest,
                "invalid_name",
                $"Content-Disposition must have a file name of 1 to {MaxNameLength} characters.");
        }

        if (ReadContentType() is not { } contentType)
        {
            return Refuse(StatusCodes.Status400BadRequest, "invalid_content_type", "Content-Type is not valid.");
        }

        var result = await files.UploadAsync(
            new UploadRequest(User.GetUserIdentity(), id, name, contentType, length, sha256, Request.Body),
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
            _ => throw new InvalidOperationException($"Unknown upload outcome: {result.Outcome}."),
        };
    }

    /// <summary>Lists the caller's files, oldest first.</summary>
    /// <param name="after">The "next" value of the previous page.</param>
    /// <param name="limit">The most files to return.</param>
    [HttpGet]
    [ProducesResponseType<FilePage>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ListAsync(
        Guid? after = null,
        [Range(1, 500)] int limit = 100,
        CancellationToken cancellationToken = default)
    {
        var page = await files.ListAsync(User.GetUserIdentity(), after, limit, cancellationToken);
        return page is null
            ? Refuse(StatusCodes.Status400BadRequest, "invalid_after", "\"after\" is not one of your files.")
            : Ok(page);
    }

    /// <summary>Downloads a file's content.</summary>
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

        Response.Headers[ContentDigest.HeaderName] = ContentDigest.Format(download.File.Sha256);
        Response.Headers.XContentTypeOptions = "nosniff";
        return File(download.Content, download.File.ContentType, download.File.Name);
    }

    private static string? ReadName(string contentDisposition)
    {
        if (!ContentDispositionHeaderValue.TryParse(contentDisposition, out var header))
        {
            return null;
        }

        var name = header.FileNameStar.HasValue
            ? header.FileNameStar.Value
            : HeaderUtilities.RemoveQuotes(header.FileName).Value;
        return string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength || name.Any(char.IsControl)
            ? null
            : name;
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
