namespace FreeHold.Core.Managers;

/// <summary>Stores a user's files and gives them back. A user only ever reaches their own files.</summary>
public interface IFileManager
{
    Task<UploadResult> UploadAsync(UploadRequest request, CancellationToken cancellationToken = default);

    /// <summary>Lists files oldest first. Returns null when <paramref name="after"/> is not one of the user's files.</summary>
    Task<FilePage?> ListAsync(UserIdentity user, Guid? after, int limit, CancellationToken cancellationToken = default);

    /// <summary>Returns null when the user has no such file. The caller disposes the content stream.</summary>
    Task<FileDownload?> DownloadAsync(UserIdentity user, Guid fileId, CancellationToken cancellationToken = default);
}
