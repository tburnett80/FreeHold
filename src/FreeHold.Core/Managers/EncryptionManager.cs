using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FreeHold.Core.Accessors;
using FreeHold.Core.Engines;
using FreeHold.Core.Telemetry;
using Microsoft.Extensions.Logging;

namespace FreeHold.Core.Managers;

/// <remarks>
/// Every change of stored bytes writes a new copy, under a name worked out from the item and the key, then points the
/// row at it, then deletes the old one. So work that stopped halfway is simply done again.
/// </remarks>
public sealed class EncryptionManager(
    IUserAccessor users,
    IFileIndexAccessor index,
    IFileContentAccessor contents,
    IThumbnailAccessor thumbnails,
    IRecordAccessor records,
    IRecordContentAccessor recordContents,
    IPreviousCopyAccessor previous,
    IAgeEngine age,
    ILibraryPathEngine paths,
    IReplacedCopyEngine replaced,
    IFolderAccessor folders,
    EncryptionProblems problems,
    ILogger<EncryptionManager> logger) : IEncryptionManager
{
    private const string BinaryType = "application/octet-stream";
    private const string TakenAtFormat = "yyyy-MM-dd'T'HH:mm:sszzz";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public bool IsKey(string? key) => key is not null && age.IsRecipient(key);

    public async Task<EncryptionStatus> GetStatusAsync(
        UserIdentity user, CancellationToken cancellationToken = default)
    {
        var account = await users.FindAsync(user.Issuer, user.Subject, cancellationToken);
        if (account is null)
        {
            return new EncryptionStatus("off", null, 0, 0, 0, null, []);
        }

        var (files, thumbs, recordCount, folderCount) = await CountAsync(account, cancellationToken);
        return new EncryptionStatus(
            account.Encryption.ToString().ToLowerInvariant(),
            account.PreviousKey,
            files,
            thumbs,
            recordCount,
            problems.Error(account.Id),
            await StillFailedAsync(account, cancellationToken),
            folderCount);
    }

    public async Task SetContentTagsAsync(
        UserIdentity user,
        string publicKey,
        IReadOnlyList<FileContentTag> tags,
        CancellationToken cancellationToken = default)
    {
        var account = await users.GetOrCreateAsync(user.Issuer, user.Subject, cancellationToken);
        foreach (var tag in tags)
        {
            await index.SetContentTagAsync(account.Id, tag.Id, tag.ContentTag, publicKey, cancellationToken);
        }
    }

    public async Task<EncryptionResult> TurnOnAsync(
        UserIdentity user, string publicKey, CancellationToken cancellationToken = default)
    {
        var account = await users.GetOrCreateAsync(user.Issuer, user.Subject, cancellationToken);
        var result = await users.TurnOnEncryptionAsync(account.Id, publicKey, cancellationToken);
        switch (result.Outcome)
        {
            case TurnOnOutcome.KeyExists:
                return new EncryptionResult(EncryptionOutcome.KeyExists);
            case TurnOnOutcome.TagsMissing:
                return new EncryptionResult(EncryptionOutcome.TagsMissing, result.Missing);
            default:
                if (account.PublicKey is null)
                {
                    // What is still arriving was not encrypted.
                    await contents.DiscardUploadsAsync(account.Id, cancellationToken);
                }

                // Folder names are few and short, so they are encrypted at once.
                await SealFoldersAsync(account.Id, publicKey, cancellationToken);

                var now = await users.FindAsync(user.Issuer, user.Subject, cancellationToken);
                return new EncryptionResult(
                    now?.Encryption == EncryptionState.On ? EncryptionOutcome.Done : EncryptionOutcome.Started);
        }
    }

    public async Task<UnsignedPage> ListUnsignedAsync(
        UserIdentity user, string? after, int limit, CancellationToken cancellationToken = default)
    {
        var account = await users.FindAsync(user.Issuer, user.Subject, cancellationToken);
        var thumbs = new List<UnsignedThumbnail>();
        var found = new List<UnsignedRecord>();
        var kept = new List<UnsignedVersion>();
        if (account?.Encryption != EncryptionState.Signing)
        {
            return new UnsignedPage(thumbs, found, kept, null);
        }

        var next = await PageAsync(account.Id, after, limit, NeedsCode, cancellationToken, item =>
        {
            switch (item)
            {
                case { File: { Thumbnail: { } thumbnail } file, IsThumbnail: true }:
                    thumbs.Add(new UnsignedThumbnail(file.PublicId, Hex(thumbnail.PayloadSha256)));
                    break;
                case { Record: { } record }:
                    found.Add(new UnsignedRecord(
                        record.Kind, record.Id, record.EditedAt.ToUniversalTime(),
                        record.ContentEditedAt.ToUniversalTime(), record.DeletedAt is not null,
                        Hex(record.PayloadSha256)));
                    break;
                case { Version: { } version }:
                    kept.Add(new UnsignedVersion(
                        version.EntryId, version.Kind, version.RecordId, version.EditedAt.ToUniversalTime(),
                        version.EditedAt.ToUniversalTime(), Hex(version.PayloadSha256)));
                    break;
            }

            return Task.CompletedTask;
        });

        return new UnsignedPage(thumbs, found, kept, next);
    }

    public async Task<IReadOnlyList<SkippedItem>?> SetCodesAsync(
        UserIdentity user, CodeSet codes, CancellationToken cancellationToken = default)
    {
        var account = await users.FindAsync(user.Issuer, user.Subject, cancellationToken);
        if (account?.Encryption != EncryptionState.Signing || codes.Key != account.PublicKey)
        {
            return null;
        }

        var skipped = new List<SkippedItem>();
        foreach (var code in codes.Thumbnails ?? [])
        {
            if (!await index.SetThumbnailCodeAsync(
                account.Id, code.FileId, Convert.FromHexString(code.PayloadSha256), code.Code, cancellationToken))
            {
                skipped.Add(new SkippedItem("thumbnail", code.FileId));
            }
        }

        foreach (var code in codes.Records ?? [])
        {
            var row = await records.FindAsync(account.Id, code.Kind, code.Id, cancellationToken);
            if (row is not { ErasedAt: null }
                || Hex(row.PayloadSha256) != code.PayloadSha256
                || !await records.UpdateAsync(
                    account.Id,
                    row with { Code = code.Code, DeleteCode = row.DeletedAt is null ? null : code.DeleteCode },
                    row.ContentId,
                    cancellationToken))
            {
                skipped.Add(new SkippedItem("record", code.Id));
            }
        }

        var versions = codes.Replaced is { Count: > 0 }
            ? await records.ListVersionsAsync(account.Id, cancellationToken)
            : [];
        foreach (var code in codes.Replaced ?? [])
        {
            var version = versions.FirstOrDefault(v => v.EntryId == code.EntryId && v.ErasedAt is null);
            if (version is null
                || Hex(version.PayloadSha256) != code.PayloadSha256
                || !await records.UpdateVersionAsync(
                    account.Id, version with { Code = code.Code }, version.ContentId, cancellationToken))
            {
                skipped.Add(new SkippedItem("replaced", code.EntryId));
            }
        }

        await FinishSigningAsync(account, cancellationToken);
        return skipped;
    }

    public async Task<EncryptionResult> StartReplacementAsync(
        UserIdentity user,
        string publicKey,
        bool movesFolders = false,
        CancellationToken cancellationToken = default)
    {
        var account = await users.GetOrCreateAsync(user.Issuer, user.Subject, cancellationToken);
        if (account.Encryption == EncryptionState.Replacing && account.PublicKey == publicKey)
        {
            return new EncryptionResult(EncryptionOutcome.Started);
        }

        if (account.Encryption is EncryptionState.Replacing or EncryptionState.Cancelling)
        {
            return new EncryptionResult(EncryptionOutcome.ReplacementInProgress);
        }

        if (account.Encryption != EncryptionState.On || account.PublicKey is not { } current)
        {
            return new EncryptionResult(EncryptionOutcome.NotOn);
        }

        if (current == publicKey)
        {
            return new EncryptionResult(EncryptionOutcome.Done);
        }

        var items = await ItemsAsync(account.Id, cancellationToken);
        if (!movesFolders && items.Any(item => item.Folder is not null && item.Key == current))
        {
            return new EncryptionResult(EncryptionOutcome.AppUpdateNeeded);
        }

        var any = items.Any(item => item.Key == current);
        if (!await users.SetEncryptionAsync(
            account.Id,
            EncryptionState.On,
            any ? EncryptionState.Replacing : EncryptionState.On,
            publicKey,
            any ? current : null,
            cancellationToken))
        {
            return new EncryptionResult(EncryptionOutcome.ReplacementInProgress);
        }

        await previous.DeleteAllAsync(account.Id, cancellationToken);
        await contents.DiscardUploadsAsync(account.Id, cancellationToken);
        return new EncryptionResult(any ? EncryptionOutcome.Started : EncryptionOutcome.Done);
    }

    public async Task<EncryptionResult> CancelReplacementAsync(
        UserIdentity user, CancellationToken cancellationToken = default)
    {
        var account = await users.GetOrCreateAsync(user.Issuer, user.Subject, cancellationToken);
        if (account.Encryption == EncryptionState.Cancelling)
        {
            return new EncryptionResult(EncryptionOutcome.Started);
        }

        // The keys change places: the old one is current again, and the new one is what is being given up.
        if (account.Encryption != EncryptionState.Replacing
            || !await users.SetEncryptionAsync(
                account.Id,
                EncryptionState.Replacing,
                EncryptionState.Cancelling,
                account.PreviousKey,
                account.PublicKey,
                cancellationToken))
        {
            return new EncryptionResult(EncryptionOutcome.NotReplacing);
        }

        await contents.DiscardUploadsAsync(account.Id, cancellationToken);
        return new EncryptionResult(EncryptionOutcome.Started);
    }

    public async Task<ReplacementPage?> ListReplacementItemsAsync(
        UserIdentity user, string? after, int limit, CancellationToken cancellationToken = default)
    {
        var account = await users.FindAsync(user.Issuer, user.Subject, cancellationToken);
        if (account?.Encryption != EncryptionState.Replacing)
        {
            return null;
        }

        var files = new List<FileHeader>();
        var thumbs = new List<ThumbnailHeader>();
        var found = new List<RecordHeader>();
        var kept = new List<VersionHeader>();
        var sealedFolders = new List<FolderHeader>();
        var old = account.PreviousKey;
        var next = await PageAsync(account.Id, after, limit, item => item.Key == old, cancellationToken, async item =>
        {
            var listed = files.Count + thumbs.Count + found.Count + kept.Count + sealedFolders.Count;
            try
            {
                await ListItemAsync(item);
            }
            catch (IOException)
            {
                logger.LogError("An item to be rewritten for a new key could not be read.");
            }

            if (files.Count + thumbs.Count + found.Count + kept.Count + sealedFolders.Count == listed)
            {
                var (type, id, kind) = Describe(item);
                problems.Fail(account.Id, new FailedItem(type, id, kind, "missing"));
            }
        });

        return new ReplacementPage(files, thumbs, found, kept, next, sealedFolders);

        async Task ListItemAsync(Item item)
        {
            switch (item)
            {
                case { File: { Thumbnail: { } thumbnail } file, IsThumbnail: true }:
                    if (await ReadThumbnailAsync(thumbnail.Id, cancellationToken) is { } picture
                        && HeaderOf(picture) is { } pictureHeader)
                    {
                        thumbs.Add(new ThumbnailHeader(
                            file.PublicId, pictureHeader, Hex(thumbnail.PayloadSha256), thumbnail.Code));
                    }

                    break;
                case { File: { Path: { } path } file }:
                    await using (var content = await contents.OpenAsync(file.StorageKey, path, cancellationToken))
                    {
                        if (await age.ReadHeaderAsync(content, cancellationToken) is { } header
                            && await contents.ReadInfoAsync(path, cancellationToken) is { } info)
                        {
                            files.Add(new FileHeader(
                                file.PublicId, Hex(file.Sha256), header, info, file.ContentTag));
                        }
                    }

                    break;
                case { Record: { } record }:
                    if (await recordContents.ReadAsync(
                            account.Id, record.Kind, record.ContentId, true, cancellationToken) is { } bytes
                        && HeaderOf(bytes) is { } recordHeader)
                    {
                        found.Add(new RecordHeader(
                            record.Kind, record.Id, record.EditedAt.ToUniversalTime(),
                            record.ContentEditedAt.ToUniversalTime(), record.DeletedAt is not null, recordHeader,
                            Hex(record.PayloadSha256), record.Code,
                            record.DeletedAt is null ? null : record.DeleteCode));
                    }

                    break;
                case { Folder: { Info: { } info } folder }:
                    sealedFolders.Add(new FolderHeader(folder.Id, info, Hex(SHA256.HashData(info))));
                    break;
                case { Version: { } version }:
                    if (await recordContents.ReadAsync(
                            account.Id, version.Kind, version.ContentId, true, cancellationToken) is { } earlier
                        && HeaderOf(earlier) is { } versionHeader)
                    {
                        kept.Add(new VersionHeader(
                            version.EntryId, version.Kind, version.RecordId, version.EditedAt.ToUniversalTime(),
                            version.EditedAt.ToUniversalTime(), versionHeader, Hex(version.PayloadSha256),
                            version.Code));
                    }

                    break;
            }
        }
    }

    public async Task<ReplacementProgress?> ReplaceHeadersAsync(
        UserIdentity user, HeaderSet headers, CancellationToken cancellationToken = default)
    {
        var account = await users.FindAsync(user.Issuer, user.Subject, cancellationToken);
        if (account?.Encryption != EncryptionState.Replacing
            || headers.Key != account.PublicKey
            || account.PreviousKey is not { } old)
        {
            return null;
        }

        var skipped = new List<SkippedItem>();
        await replaced.RemoveAllAsync(account.Id, cancellationToken);

        foreach (var file in headers.Files ?? [])
        {
            if (!await ReplaceFileAsync(account.Id, old, headers.Key, file, cancellationToken))
            {
                skipped.Add(new SkippedItem("file", file.Id));
            }
        }

        foreach (var thumbnail in headers.Thumbnails ?? [])
        {
            var file = await index.FindAsync(account.Id, thumbnail.FileId, cancellationToken);
            if (file is not { ErasedAt: null, Thumbnail: { } current }
                || current.Key != old
                || Hex(current.PayloadSha256) != thumbnail.PayloadSha256
                || await ReadThumbnailAsync(current.Id, cancellationToken) is not { } bytes
                || Swap(bytes, thumbnail.Header, thumbnail.HeaderSha256) is not var (swapped, header))
            {
                skipped.Add(new SkippedItem("thumbnail", thumbnail.FileId));
                continue;
            }

            await KeepAsync(
                account.Id, $"p-{thumbnail.PayloadSha256}", new PreviousCopy(header, current.Code), cancellationToken);
            await SetThumbnailAsync(
                account.Id, file, headers.Key, thumbnail.Code, swapped, current.PayloadSha256, cancellationToken);
        }

        foreach (var item in headers.Records ?? [])
        {
            var row = await records.FindAsync(account.Id, item.Kind, item.Id, cancellationToken);
            if (row is not { ErasedAt: null }
                || row.EncryptionKey != old
                || Hex(row.PayloadSha256) != item.PayloadSha256
                || await recordContents.ReadAsync(account.Id, row.Kind, row.ContentId, true, cancellationToken)
                    is not { } bytes
                || Swap(bytes, item.Header, item.HeaderSha256) is not var (swapped, header))
            {
                skipped.Add(new SkippedItem("record", item.Id));
                continue;
            }

            await KeepAsync(
                account.Id,
                $"p-{item.PayloadSha256}",
                new PreviousCopy(header, row.Code, row.DeleteCode),
                cancellationToken);
            var id = await SaveRecordAsync(account.Id, row.Kind, row.ContentId, headers.Key, swapped, cancellationToken);
            var updated = await records.UpdateAsync(
                account.Id,
                row with
                {
                    ContentId = id,
                    SizeBytes = swapped.Length,
                    EncryptionKey = headers.Key,
                    Code = item.Code,
                    DeleteCode = row.DeletedAt is null ? null : item.DeleteCode,
                },
                row.ContentId,
                cancellationToken);
            if (!updated)
            {
                skipped.Add(new SkippedItem("record", item.Id));
                await recordContents.DeleteAsync(account.Id, row.Kind, id, true, cancellationToken);
            }
        }

        var versions = headers.Replaced is { Count: > 0 }
            ? await records.ListVersionsAsync(account.Id, cancellationToken)
            : [];
        foreach (var item in headers.Replaced ?? [])
        {
            var version = versions.FirstOrDefault(v => v.EntryId == item.EntryId && v.ErasedAt is null);
            if (version is null
                || version.EncryptionKey != old
                || Hex(version.PayloadSha256) != item.PayloadSha256
                || await recordContents.ReadAsync(
                    account.Id, version.Kind, version.ContentId, true, cancellationToken) is not { } bytes
                || Swap(bytes, item.Header, item.HeaderSha256) is not var (swapped, header))
            {
                skipped.Add(new SkippedItem("replaced", item.EntryId));
                continue;
            }

            await KeepAsync(
                account.Id, $"p-{item.PayloadSha256}", new PreviousCopy(header, version.Code), cancellationToken);
            var id = await SaveRecordAsync(
                account.Id, version.Kind, version.ContentId, headers.Key, swapped, cancellationToken);
            var updated = await records.UpdateVersionAsync(
                account.Id,
                version with
                {
                    ContentId = id, SizeBytes = swapped.Length, EncryptionKey = headers.Key, Code = item.Code,
                },
                version.ContentId,
                cancellationToken);
            if (!updated)
            {
                skipped.Add(new SkippedItem("replaced", item.EntryId));
                await recordContents.DeleteAsync(account.Id, version.Kind, id, true, cancellationToken);
            }
        }

        var stored = headers.Folders is { Count: > 0 }
            ? await folders.ListAsync(account.Id, cancellationToken)
            : [];
        foreach (var item in headers.Folders ?? [])
        {
            var folder = stored.FirstOrDefault(f => f.Id == item.Id);
            if (folder is not { Info: { } info }
                || folder.Key != old
                || Hex(SHA256.HashData(info)) != item.Sha256
                || HeaderOf(item.Info) is null)
            {
                skipped.Add(new SkippedItem("folder", item.Id));
                continue;
            }

            await KeepAsync(
                account.Id, $"folder-{item.Id:N}", new PreviousCopy([], null, null, info), cancellationToken);
            await folders.SaveAsync(
                account.Id, folder with { Key = headers.Key, Info = item.Info }, cancellationToken);
        }

        FreeHoldSignals.EncryptionItemsDone(
            (headers.Files?.Count ?? 0) + (headers.Thumbnails?.Count ?? 0) + (headers.Records?.Count ?? 0)
            + (headers.Replaced?.Count ?? 0) + (headers.Folders?.Count ?? 0) - skipped.Count);
        await replaced.RemoveAllAsync(account.Id, cancellationToken);
        await FinishReplacementAsync(account, cancellationToken);
        var (filesLeft, thumbnailsLeft, recordsLeft, foldersLeft) = await CountAsync(account, cancellationToken);
        return new ReplacementProgress(filesLeft, thumbnailsLeft, recordsLeft, skipped, foldersLeft);
    }

    public async Task<OtherKeyItems> ListOtherKeyItemsAsync(
        UserIdentity user, CancellationToken cancellationToken = default)
    {
        var account = await users.FindAsync(user.Issuer, user.Subject, cancellationToken);
        if (account?.PublicKey is not { } current)
        {
            return new OtherKeyItems([], [], [], []);
        }

        var others = (await ItemsAsync(account.Id, cancellationToken))
            .Where(item => item.Key is not null && item.Key != current)
            .ToList();
        return new OtherKeyItems(
            [.. others.Where(i => i.File is not null)
                .GroupBy(i => i.File!.PublicId)
                .Select(g => new OtherKeyFile(g.Key, g.First().Key!))],
            [.. others.Where(i => i.Record is not null)
                .Select(i => new OtherKeyRecord(i.Record!.Kind, i.Record.Id, i.Key!))],
            [.. others.Where(i => i.Version is not null)
                .Select(i => new OtherKeyVersion(
                    i.Version!.EntryId, i.Version.Kind, i.Version.RecordId, i.Key!))],
            [.. others.Where(i => i.Folder is not null)
                .Select(i => new OtherKeyFolder(i.Folder!.Id, i.Key!))]);
    }

    public async Task ProcessPendingAsync(CancellationToken cancellationToken = default)
    {
        var accounts = await users.ListAsync(cancellationToken);
        FreeHoldSignals.EncryptionPass(
            accounts.Count(a => a.Encryption is EncryptionState.Converting or EncryptionState.Signing
                or EncryptionState.Replacing or EncryptionState.Cancelling));
        foreach (var account in accounts)
        {
            // A trace only for an account that has work waiting.
            using var activity = account.Encryption is EncryptionState.Off or EncryptionState.On
                ? null
                : FreeHoldSignals.Source.StartActivity("encryption.account");
            activity?.SetTag(FreeHoldSignals.UserIdTag, account.PublicId);
            try
            {
                switch (account.Encryption)
                {
                    case EncryptionState.Converting:
                        await ConvertAsync(account, cancellationToken);
                        break;
                    case EncryptionState.Signing:
                        await FinishSigningAsync(account, cancellationToken);
                        break;
                    case EncryptionState.Replacing:
                        await FinishReplacementAsync(account, cancellationToken);
                        break;
                    case EncryptionState.Cancelling:
                        await CancelAsync(account, cancellationToken);
                        break;
                    case EncryptionState.On when account.PublicKey is { } key:
                        // Should the server have stopped while encryption was turned on.
                        await SealFoldersAsync(account.Id, key, cancellationToken);
                        break;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // One account's trouble does not hold up the others. Only the kind of error is logged, as a message
                // from the system can hold a user's file and folder names.
                logger.LogError("Could not carry on with an account's encryption ({Error}).", exception.GetType().Name);
            }
        }
    }

    // Everything of a user's that has a key, or ought to get one. Erased items are not among them.
    private async Task<List<Item>> ItemsAsync(long userId, CancellationToken cancellationToken)
    {
        var files = (await index.ListAllAsync(userId, cancellationToken)).Where(f => f.ErasedAt is null).ToList();
        List<Item> items =
        [
            .. files.Select(f => new Item($"0-{f.PublicId:N}", f.EncryptionKey, File: f)),
            .. files.Where(f => f.Thumbnail is not null)
                .Select(f => new Item($"1-{f.PublicId:N}", f.Thumbnail!.Key, File: f, IsThumbnail: true)),
            .. (await records.ListAllAsync(userId, cancellationToken)).Where(r => r.ErasedAt is null)
                .Select(r => new Item($"2-{r.Kind}-{r.Id:N}", r.EncryptionKey, Record: r)),
            .. (await records.ListVersionsAsync(userId, cancellationToken)).Where(v => v.ErasedAt is null)
                .Select(v => new Item($"3-{v.EntryId:N}", v.EncryptionKey, Version: v)),
            .. (await folders.ListAsync(userId, cancellationToken))
                .Select(f => new Item($"4-{f.Id:N}", f.Key, Folder: f)),
        ];
        return items;
    }

    // "after" names an item among all of them, so that items finished since do not move the place.
    private async Task<string?> PageAsync(
        long userId,
        string? after,
        int limit,
        Func<Item, bool> wanted,
        CancellationToken cancellationToken,
        Func<Item, Task> take)
    {
        var all = await ItemsAsync(userId, cancellationToken);
        var start = after is null ? 0 : all.FindIndex(item => item.Name == after) + 1;
        var found = all.Skip(start).Where(wanted).ToList();
        foreach (var item in found.Take(limit))
        {
            await take(item);
        }

        return found.Count > limit ? found[limit - 1].Name : null;
    }

    // What has been deleted for good since, or stored anew with the current key, is no longer a problem.
    private async Task<IReadOnlyList<FailedItem>> StillFailedAsync(
        UserRecord account, CancellationToken cancellationToken)
    {
        var failed = problems.Failed(account.Id);
        if (failed.Count == 0)
        {
            return failed;
        }

        var waiting = (await ItemsAsync(account.Id, cancellationToken))
            .Where(item => item.Key != account.PublicKey)
            .Select(item => Describe(item))
            .Select(item => (item.Type, item.Id))
            .ToHashSet();
        return [.. failed.Where(item => waiting.Contains((item.Type, item.Id)))];
    }

    private static (string Type, Guid Id, string? Kind) Describe(Item item) => item switch
    {
        { IsThumbnail: true } => ("thumbnail", item.File!.PublicId, null),
        { File: { } file } => ("file", file.PublicId, null),
        { Record: { } record } => ("record", record.Id, record.Kind),
        { Folder: { } folder } => ("folder", folder.Id, null),
        _ => ("replaced", item.Version!.EntryId, item.Version.Kind),
    };

    private static bool NeedsCode(Item item) => item switch
    {
        { IsThumbnail: true } => item.File!.Thumbnail is { Key: not null, Code: null },
        { Record: { } record } => record.EncryptionKey is not null
            && (record.Code is null || (record.DeletedAt is not null && record.DeleteCode is null)),
        { Version: { } version } => version.EncryptionKey is not null && version.Code is null,
        _ => false,
    };

    private async Task<(long Files, long Thumbnails, long Records, long Folders)> CountAsync(
        UserRecord account, CancellationToken cancellationToken)
    {
        // The account may have moved on since it was read.
        var now = (await users.ListAsync(cancellationToken)).FirstOrDefault(u => u.Id == account.Id) ?? account;
        Func<Item, bool>? waiting = now.Encryption switch
        {
            EncryptionState.Converting => item => item.Key is null,
            EncryptionState.Signing => NeedsCode,
            EncryptionState.Replacing or EncryptionState.Cancelling => item => item.Key == now.PreviousKey,
            _ => null,
        };
        if (waiting is null)
        {
            return (0, 0, 0, 0);
        }

        var items = (await ItemsAsync(account.Id, cancellationToken)).Where(waiting).ToList();
        return (
            items.Count(i => i.File is not null && !i.IsThumbnail),
            items.Count(i => i.IsThumbnail),
            items.Count(i => i.Record is not null || i.Version is not null),
            items.Count(i => i.Folder is not null));
    }

    private async Task SealFoldersAsync(long userId, string key, CancellationToken cancellationToken)
    {
        foreach (var folder in await folders.ListAsync(userId, cancellationToken))
        {
            if (folder is { Key: null, Path: { } path })
            {
                var details = JsonSerializer.SerializeToUtf8Bytes(new { path }, Json);
                await folders.SaveAsync(
                    userId,
                    new FolderEntry(folder.Id, Key: key, Info: await EncryptAsync(details, key, cancellationToken)),
                    cancellationToken);
            }
        }
    }

    private async Task FinishSigningAsync(UserRecord account, CancellationToken cancellationToken)
    {
        if (!(await ItemsAsync(account.Id, cancellationToken)).Any(NeedsCode))
        {
            await users.SetEncryptionAsync(
                account.Id, EncryptionState.Signing, EncryptionState.On, account.PublicKey, null, cancellationToken);
        }
    }

    private async Task FinishReplacementAsync(UserRecord account, CancellationToken cancellationToken)
    {
        if (!(await ItemsAsync(account.Id, cancellationToken)).Any(item => item.Key == account.PreviousKey)
            && await users.SetEncryptionAsync(
                account.Id, EncryptionState.Replacing, EncryptionState.On, account.PublicKey, null, cancellationToken))
        {
            await previous.DeleteAllAsync(account.Id, cancellationToken);
        }
    }

    private async Task ConvertAsync(UserRecord account, CancellationToken cancellationToken)
    {
        if (account.PublicKey is not { } key)
        {
            return;
        }

        try
        {
            // What is due to be erased goes first, and rows of erased files lose their old details.
            await replaced.RemoveAllAsync(account.Id, cancellationToken);
            foreach (var file in (await index.ListAllAsync(account.Id, cancellationToken))
                .Where(f => f is { ErasedAt: not null, EncryptionKey: null, Path: not null }))
            {
                await EraseAsync(file, cancellationToken);
            }

            await index.ScrubErasedAsync(account.Id, cancellationToken);

            await SealFoldersAsync(account.Id, key, cancellationToken);

            var remaining = false;
            foreach (var item in (await ItemsAsync(account.Id, cancellationToken)).Where(i => i.Key is null))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (type, id, kind) = Describe(item);
                if (problems.HasFailed(account.Id, type, id))
                {
                    remaining = true;
                    continue;
                }

                try
                {
                    switch (item)
                    {
                        case { IsThumbnail: true }:
                            await ConvertThumbnailAsync(account.Id, item.File!.PublicId, key, cancellationToken);
                            break;
                        case { File: { } file }:
                            await ConvertFileAsync(account.Id, file.PublicId, key, cancellationToken);
                            break;
                        case { Record: { } record }:
                            await ConvertRecordAsync(account.Id, record, key, cancellationToken);
                            break;
                        case { Folder: not null }:
                            // Sealed above. One that appeared since is taken on the next pass.
                            break;
                        default:
                            await ConvertVersionAsync(account.Id, item.Version!, key, cancellationToken);
                            break;
                    }

                    if (item.Folder is null)
                    {
                        FreeHoldSignals.EncryptionItemsDone(1);
                    }
                }
                catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException
                    or InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    var reason = exception is InvalidDataException ? "corrupt" : "missing";
                    logger.LogError("Could not encrypt {Type} {Id}: it is {Reason}.", type, id, reason);
                    problems.Fail(account.Id, new FailedItem(type, id, kind, reason));
                    remaining = true;
                }
            }

            problems.SetError(account.Id, null);

            // A change made meanwhile is picked up on the next pass.
            if (!remaining && !(await ItemsAsync(account.Id, cancellationToken)).Any(i => i.Key is null))
            {
                await replaced.RemoveAllAsync(account.Id, cancellationToken);
                await contents.DiscardUploadsAsync(account.Id, cancellationToken);
                var unsigned = (await ItemsAsync(account.Id, cancellationToken)).Any(NeedsCode);
                await users.SetEncryptionAsync(
                    account.Id,
                    EncryptionState.Converting,
                    unsigned ? EncryptionState.Signing : EncryptionState.On,
                    key,
                    null,
                    cancellationToken);
            }
        }
        catch (StorageFullException)
        {
            logger.LogError("Encryption is waiting: the file storage is full.");
            problems.SetError(account.Id, "server_storage_full");
        }
    }

    private async Task EraseAsync(FileRecord file, CancellationToken cancellationToken)
    {
        if (file.Thumbnail is { } thumbnail)
        {
            await thumbnails.DeleteAsync(thumbnail.Id, cancellationToken);
        }

        await contents.EraseAsync(file.StorageKey, file.Path, cancellationToken);
    }

    private async Task ConvertFileAsync(long userId, Guid fileId, string key, CancellationToken cancellationToken)
    {
        if (await index.FindAsync(userId, fileId, cancellationToken)
            is not { ErasedAt: null, EncryptionKey: null, Path: { } oldPath } file)
        {
            return;
        }

        var place = paths.PlaceEncrypted(userId, Derive(file.StorageKey, key, "file"));
        var path = $"{place.Folder}/{place.FileName}";
        var written = await contents.CreateAsync(
            path,
            async (output, cancel) =>
            {
                await using var input = await contents.OpenAsync(file.StorageKey, oldPath, cancel);
                using var hash = SHA256.Create();
                await using (var hashed = new CryptoStream(input, hash, CryptoStreamMode.Read, leaveOpen: true))
                {
                    await age.EncryptAsync(hashed, output, key, cancel);
                }

                if (!hash.Hash.AsSpan().SequenceEqual(file.Sha256))
                {
                    throw new InvalidDataException("The stored content does not have its checksum.");
                }
            },
            cancellationToken);

        var details = JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                name = file.Name,
                contentType = file.ContentType,
                takenAt = file.TakenAt?.ToString(TakenAtFormat, CultureInfo.InvariantCulture),
                folder = paths.ChosenFolder(oldPath, file.TakenAt),
                sha256 = Hex(file.Sha256),
                sizeBytes = file.SizeBytes,
                editOf = file.EditOf,
            },
            Json);
        await contents.WriteInfoAsync(path, await EncryptAsync(details, key, cancellationToken), cancellationToken);

        var switched = await index.SwitchContentAsync(
            userId,
            file with
            {
                Name = "",
                ContentType = BinaryType,
                SizeBytes = written.Length,
                Sha256 = written.Sha256,
                TakenAt = null,
                Path = path,
                ContentTagKey = key,
                EncryptionKey = key,
            },
            oldPath,
            cancellationToken);
        if (!switched)
        {
            // Erased meanwhile.
            await contents.RemoveAsync(path, cancellationToken);
            return;
        }

        await RemoveReplacedAsync(userId, fileId, cancellationToken);
    }

    private async Task ConvertThumbnailAsync(long userId, Guid fileId, string key, CancellationToken cancellationToken)
    {
        if (await index.FindAsync(userId, fileId, cancellationToken)
            is not { ErasedAt: null, Thumbnail: { Key: null } thumbnail } file)
        {
            return;
        }

        var picture = await ReadThumbnailAsync(thumbnail.Id, cancellationToken)
            ?? throw new FileNotFoundException("A thumbnail is missing.");
        var encrypted = await EncryptAsync(picture, key, cancellationToken);
        await SetThumbnailAsync(userId, file, key, null, encrypted, PayloadHash(encrypted), cancellationToken);
    }

    private async Task ConvertRecordAsync(
        long userId, RecordRow record, string key, CancellationToken cancellationToken)
    {
        var bytes = await recordContents.ReadAsync(
            userId, record.Kind, record.ContentId, false, cancellationToken)
            ?? throw new FileNotFoundException("A record is missing.");
        var encrypted = await EncryptAsync(bytes, key, cancellationToken);
        var id = await SaveRecordAsync(userId, record.Kind, record.ContentId, key, encrypted, cancellationToken);
        var updated = await records.UpdateAsync(
            userId,
            record with
            {
                ContentId = id,
                SizeBytes = encrypted.Length,
                EncryptionKey = key,
                PayloadSha256 = PayloadHash(encrypted),
            },
            record.ContentId,
            cancellationToken);
        if (updated)
        {
            await replaced.RemoveAsync(userId, record.Kind, record.Id, cancellationToken);
        }
        else
        {
            await recordContents.DeleteAsync(userId, record.Kind, id, true, cancellationToken);
        }
    }

    private async Task ConvertVersionAsync(
        long userId, RecordVersionRow version, string key, CancellationToken cancellationToken)
    {
        var bytes = await recordContents.ReadAsync(
            userId, version.Kind, version.ContentId, false, cancellationToken)
            ?? throw new FileNotFoundException("A kept version is missing.");
        var encrypted = await EncryptAsync(bytes, key, cancellationToken);
        var id = await SaveRecordAsync(userId, version.Kind, version.ContentId, key, encrypted, cancellationToken);
        var updated = await records.UpdateVersionAsync(
            userId,
            version with
            {
                ContentId = id,
                SizeBytes = encrypted.Length,
                EncryptionKey = key,
                PayloadSha256 = PayloadHash(encrypted),
            },
            version.ContentId,
            cancellationToken);
        if (updated)
        {
            await replaced.RemoveAllAsync(userId, cancellationToken);
        }
        else
        {
            await recordContents.DeleteAsync(userId, version.Kind, id, true, cancellationToken);
        }
    }

    // Puts back what the replacement changed, from what was kept. What it cannot put back stays on the new key.
    private async Task CancelAsync(UserRecord account, CancellationToken cancellationToken)
    {
        if (account.PublicKey is not { } old || account.PreviousKey is not { } given)
        {
            return;
        }

        var userId = account.Id;
        try
        {
            await replaced.RemoveAllAsync(userId, cancellationToken);
            foreach (var item in (await ItemsAsync(userId, cancellationToken)).Where(i => i.Key == given))
            {
                switch (item)
                {
                    case { IsThumbnail: true, File: { Thumbnail: { } thumbnail } file }:
                        if (await KeptAsync(userId, $"p-{Hex(thumbnail.PayloadSha256)}", cancellationToken) is { } was
                            && await ReadThumbnailAsync(thumbnail.Id, cancellationToken) is { } picture
                            && Swap(picture, was.Header, null) is var (restored, _))
                        {
                            await SetThumbnailAsync(
                                userId, file, old, was.Code, restored, thumbnail.PayloadSha256, cancellationToken);
                        }

                        break;
                    case { File: { } file }:
                        await CancelFileAsync(userId, file.PublicId, old, cancellationToken);
                        break;
                    case { Folder: { } folder }:
                        if (await KeptAsync(userId, $"folder-{folder.Id:N}", cancellationToken)
                            is { Info: { } names })
                        {
                            await folders.SaveAsync(
                                userId, folder with { Key = old, Info = names }, cancellationToken);
                        }

                        break;
                    case { Record: { } record }:
                        if (await KeptAsync(userId, $"p-{Hex(record.PayloadSha256)}", cancellationToken) is { } before
                            && await recordContents.ReadAsync(
                                userId, record.Kind, record.ContentId, true, cancellationToken) is { } bytes
                            && Swap(bytes, before.Header, null) is var (earlier, _))
                        {
                            var id = await SaveRecordAsync(
                                userId, record.Kind, record.ContentId, old, earlier, cancellationToken);
                            await records.UpdateAsync(
                                userId,
                                record with
                                {
                                    ContentId = id, SizeBytes = earlier.Length, EncryptionKey = old, Code = before.Code,
                                    DeleteCode = record.DeletedAt is null ? null : before.DeleteCode,
                                },
                                record.ContentId,
                                cancellationToken);
                            await replaced.RemoveAsync(userId, record.Kind, record.Id, cancellationToken);
                        }

                        break;
                    case { Version: { } version }:
                        if (await KeptAsync(userId, $"p-{Hex(version.PayloadSha256)}", cancellationToken) is { } prior
                            && await recordContents.ReadAsync(
                                userId, version.Kind, version.ContentId, true, cancellationToken) is { } held
                            && Swap(held, prior.Header, null) is var (again, _))
                        {
                            var id = await SaveRecordAsync(
                                userId, version.Kind, version.ContentId, old, again, cancellationToken);
                            await records.UpdateVersionAsync(
                                userId,
                                version with
                                {
                                    ContentId = id, SizeBytes = again.Length, EncryptionKey = old, Code = prior.Code,
                                },
                                version.ContentId,
                                cancellationToken);
                            await replaced.RemoveAllAsync(userId, cancellationToken);
                        }

                        break;
                }
            }

            await UndeleteAsync(userId, old, cancellationToken);
            if (await users.SetEncryptionAsync(
                userId, EncryptionState.Cancelling, EncryptionState.On, old, null, cancellationToken))
            {
                await previous.DeleteAllAsync(userId, cancellationToken);
            }

            problems.SetError(userId, null);
        }
        catch (StorageFullException)
        {
            logger.LogError("A cancelled key replacement is waiting: the file storage is full.");
            problems.SetError(userId, "server_storage_full");
        }
    }

    private async Task CancelFileAsync(long userId, Guid fileId, string old, CancellationToken cancellationToken)
    {
        if (await index.FindAsync(userId, fileId, cancellationToken)
            is not { ErasedAt: null, Path: { } path } file
            || await KeptAsync(userId, $"file-{file.StorageKey:N}", cancellationToken)
                is not { Info: { } info, ContentTag: var tag } was)
        {
            return;
        }

        await SwitchFileAsync(userId, file, path, old, was.Header, info, tag, cancellationToken);
    }

    // A record deleted during the replacement has no delete code for the old key, so it comes back.
    private async Task UndeleteAsync(long userId, string old, CancellationToken cancellationToken)
    {
        foreach (var record in (await records.ListAllAsync(userId, cancellationToken))
            .Where(r => r is { ErasedAt: null, DeletedAt: not null } && r.EncryptionKey == old))
        {
            if (await previous.ReadAsync(userId, $"deleted-{record.Kind}-{record.Id:N}", cancellationToken) is not null)
            {
                await records.SaveAsync(
                    userId,
                    record with { DeletedAt = null, DeleteCode = null, EditedAt = record.ContentEditedAt },
                    record.Version,
                    null,
                    long.MaxValue,
                    cancellationToken);
            }
        }
    }

    private async Task<bool> ReplaceFileAsync(
        long userId, string old, string key, NewFileHeader item, CancellationToken cancellationToken)
    {
        if (await index.FindAsync(userId, item.Id, cancellationToken)
            is not { ErasedAt: null, Path: { } path } file
            || file.EncryptionKey != old
            || Hex(file.Sha256) != item.Sha256
            || !age.IsHeader(item.Header)
            || HeaderOf(item.Info) is null)
        {
            return false;
        }

        byte[]? header;
        await using (var content = await contents.OpenAsync(file.StorageKey, path, cancellationToken))
        {
            header = await age.ReadHeaderAsync(content, cancellationToken);
        }

        if (header is null || await contents.ReadInfoAsync(path, cancellationToken) is not { } info)
        {
            return false;
        }

        await KeepAsync(
            userId,
            $"file-{file.StorageKey:N}",
            new PreviousCopy(header, null, null, info, file.ContentTag),
            cancellationToken);
        return await SwitchFileAsync(
            userId, file, path, key, item.Header, item.Info, item.ContentTag, cancellationToken);
    }

    // A new copy of the file with another header, its payload as it is.
    private async Task<bool> SwitchFileAsync(
        long userId,
        FileRecord file,
        string oldPath,
        string key,
        byte[] header,
        byte[] info,
        string? contentTag,
        CancellationToken cancellationToken)
    {
        var place = paths.PlaceEncrypted(userId, Derive(file.StorageKey, key, "file"));
        var path = $"{place.Folder}/{place.FileName}";
        var written = await contents.CreateAsync(
            path,
            async (output, cancel) =>
            {
                await using var input = await contents.OpenAsync(file.StorageKey, oldPath, cancel);
                if (await age.ReadHeaderAsync(input, cancel) is null)
                {
                    throw new InvalidDataException("The stored content is not an age file.");
                }

                await output.WriteAsync(header, cancel);
                await input.CopyToAsync(output, cancel);
            },
            cancellationToken);
        await contents.WriteInfoAsync(path, info, cancellationToken);

        var switched = await index.SwitchContentAsync(
            userId,
            file with
            {
                SizeBytes = written.Length,
                Sha256 = written.Sha256,
                Path = path,
                ContentTag = contentTag,
                ContentTagKey = contentTag is null ? null : key,
                EncryptionKey = key,
            },
            oldPath,
            cancellationToken);
        if (!switched)
        {
            await contents.RemoveAsync(path, cancellationToken);
            return false;
        }

        await RemoveReplacedAsync(userId, file.PublicId, cancellationToken);
        return true;
    }

    private async Task SetThumbnailAsync(
        long userId,
        FileRecord file,
        string key,
        string? code,
        byte[] encrypted,
        byte[]? payload,
        CancellationToken cancellationToken)
    {
        var id = Derive(file.StorageKey, key, "thumbnail");
        using (var stream = new MemoryStream(encrypted, writable: false))
        {
            await thumbnails.SaveAsync(
                id, stream, encrypted.Length, SHA256.HashData(encrypted), cancellationToken);
        }

        if (!await index.SetThumbnailAsync(
            userId, file.PublicId, new ThumbnailDetails(id, key, code, payload), file.Thumbnail?.Id, cancellationToken))
        {
            await thumbnails.DeleteAsync(id, cancellationToken);
            return;
        }

        await RemoveReplacedAsync(userId, file.PublicId, cancellationToken);
    }

    private async Task<Guid> SaveRecordAsync(
        long userId, string kind, Guid oldContentId, string key, byte[] content, CancellationToken cancellationToken)
    {
        var id = Derive(oldContentId, key, "record");
        await recordContents.SaveAsync(userId, kind, id, true, content, cancellationToken);
        return id;
    }

    private async Task RemoveReplacedAsync(long userId, Guid fileId, CancellationToken cancellationToken)
    {
        if (await index.FindAsync(userId, fileId, cancellationToken) is { } file)
        {
            await replaced.RemoveAsync(userId, file, cancellationToken);
        }
    }

    private async Task<byte[]?> ReadThumbnailAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var content = await thumbnails.OpenAsync(id, cancellationToken);
        if (content is null)
        {
            return null;
        }

        using var bytes = new MemoryStream();
        await content.CopyToAsync(bytes, cancellationToken);
        return bytes.ToArray();
    }

    private async Task<byte[]> EncryptAsync(byte[] content, string key, CancellationToken cancellationToken)
    {
        using var plaintext = new MemoryStream(content, writable: false);
        using var ciphertext = new MemoryStream();
        await age.EncryptAsync(plaintext, ciphertext, key, cancellationToken);
        return ciphertext.ToArray();
    }

    // The header ends with the first line that starts "--- ".
    private byte[]? HeaderOf(byte[] file)
    {
        var start = file.AsSpan().IndexOf("\n--- "u8);
        if (start < 0)
        {
            return null;
        }

        var length = file.AsSpan(start + 1).IndexOf((byte)'\n');
        if (length < 0)
        {
            return null;
        }

        var header = file[..(start + 1 + length + 1)];
        return age.IsHeader(header) ? header : null;
    }

    private byte[]? PayloadHash(byte[] file) =>
        HeaderOf(file) is { } header ? SHA256.HashData(file.AsSpan(header.Length)) : null;

    // The same payload behind another header, and the header it had. Null when either header is not what it should be.
    private (byte[] Swapped, byte[] Old)? Swap(byte[] file, byte[] header, string? expectedHeaderSha256)
    {
        if (HeaderOf(file) is not { } old
            || !age.IsHeader(header)
            || (expectedHeaderSha256 is not null && Hex(SHA256.HashData(old)) != expectedHeaderSha256))
        {
            return null;
        }

        return ([.. header, .. file.AsSpan(old.Length)], old);
    }

    private async Task KeepAsync(long userId, string item, PreviousCopy copy, CancellationToken cancellationToken) =>
        await previous.SaveAsync(
            userId, item, JsonSerializer.SerializeToUtf8Bytes(copy, Json), cancellationToken);

    private async Task<PreviousCopy?> KeptAsync(long userId, string item, CancellationToken cancellationToken) =>
        await previous.ReadAsync(userId, item, cancellationToken) is { Length: > 0 } data
            ? JsonSerializer.Deserialize<PreviousCopy>(data, Json)
            : null;

    private static Guid Derive(Guid seed, string key, string purpose) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"{seed:N}|{key}|{purpose}")).AsSpan(0, 16));

    private static string Hex(byte[]? hash) => hash is null ? "" : Convert.ToHexStringLower(hash);

    private sealed record PreviousCopy(
        byte[] Header, string? Code, string? DeleteCode = null, byte[]? Info = null, string? ContentTag = null);

    private sealed record Item(
        string Name,
        string? Key,
        FileRecord? File = null,
        bool IsThumbnail = false,
        RecordRow? Record = null,
        RecordVersionRow? Version = null,
        FolderEntry? Folder = null);
}
