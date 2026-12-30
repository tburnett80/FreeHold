using FreeHold.Core.Accessors;

namespace FreeHold.Core.Engines;

public sealed class ReplacedCopyEngine(
    IFileIndexAccessor index,
    IFileContentAccessor contents,
    IThumbnailAccessor thumbnails,
    IRecordAccessor records,
    IRecordContentAccessor recordContents) : IReplacedCopyEngine
{
    public async Task RemoveAsync(long userId, FileRecord file, CancellationToken cancellationToken = default)
    {
        if (file.ReplacedPath is null && file.ReplacedThumbnailId is null)
        {
            return;
        }

        if (file.ReplacedPath is { } path && path != file.Path)
        {
            await contents.RemoveAsync(path, cancellationToken);
        }

        if (file.ReplacedThumbnailId is { } thumbnail && thumbnail != file.Thumbnail?.Id)
        {
            await thumbnails.DeleteAsync(thumbnail, cancellationToken);
        }

        await index.ClearReplacedAsync(userId, file.PublicId, cancellationToken);
    }

    public async Task RemoveAsync(
        long userId, string kind, Guid recordId, CancellationToken cancellationToken = default)
    {
        if (await records.FindAsync(userId, kind, recordId, cancellationToken) is { ReplacedContentId: { } old })
        {
            await RemoveContentAsync(userId, kind, old, cancellationToken);
        }
    }

    public async Task RemoveAllAsync(long userId, CancellationToken cancellationToken = default)
    {
        foreach (var file in await index.ListAllAsync(userId, cancellationToken))
        {
            await RemoveAsync(userId, file, cancellationToken);
        }

        foreach (var record in await records.ListAllAsync(userId, cancellationToken))
        {
            if (record.ReplacedContentId is { } old)
            {
                await RemoveContentAsync(userId, record.Kind, old, cancellationToken);
            }
        }

        foreach (var version in await records.ListVersionsAsync(userId, cancellationToken))
        {
            if (version.ReplacedContentId is { } old)
            {
                await RemoveContentAsync(userId, version.Kind, old, cancellationToken);
            }
        }
    }

    // An old copy may have been encrypted or not.
    private async Task RemoveContentAsync(
        long userId, string kind, Guid contentId, CancellationToken cancellationToken)
    {
        await recordContents.DeleteAsync(userId, kind, contentId, encrypted: false, cancellationToken);
        await recordContents.DeleteAsync(userId, kind, contentId, encrypted: true, cancellationToken);
        await records.ClearReplacedAsync(userId, contentId, cancellationToken);
    }
}
