using System.Security.Cryptography;
using FreeHold.Core.Accessors;
using FreeHold.Core.Engines;
using Microsoft.Extensions.Logging;

namespace FreeHold.Core.Managers;

public sealed class SyncManager(
    IUserAccessor users,
    IRecordAccessor records,
    IRecordContentAccessor contents,
    IPreviousCopyAccessor previous,
    IAgeEngine age,
    IReplacedCopyEngine replaced,
    ILimitEngine limits,
    SyncLimits syncLimits,
    BinRetention retention,
    TimeProvider timeProvider,
    ILogger<SyncManager> logger) : ISyncManager
{
    private const int Attempts = 5;

    public async Task<SyncResult<ChangePage>> ListChangesAsync(
        UserIdentity user,
        string kind,
        string? list,
        long after,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var account = await users.GetOrCreateAsync(user.Issuer, user.Subject, cancellationToken);
        if (IsBeingEncrypted(account))
        {
            return new(null);
        }

        var current = await records.GetListAsync(account.Id, cancellationToken);
        var known = list is null ? after == 0 : list == current.ListId && after <= current.LastVersion;
        if (!known)
        {
            return new(null, ListReset: true);
        }

        // One row past the limit shows whether there is another page.
        var rows = await records.ListChangesAsync(account.Id, kind, after, limit + 1, cancellationToken);
        var page = new List<SyncRecord>();
        var bytes = 0L;
        foreach (var row in rows.Take(limit))
        {
            bytes += row.SizeBytes;
            if (page.Count > 0 && bytes > syncLimits.MaxPageBytes)
            {
                break;
            }

            page.Add(await ToRecordAsync(account.Id, row, cancellationToken));
        }

        var next = page.Count > 0 ? page[^1].Version : after;
        return new(new ChangePage(current.ListId, page, next, page.Count < rows.Count));
    }

    public async Task<RecordWriteResult> WriteAsync(
        RecordWrite write, CancellationToken cancellationToken = default)
    {
        var account = await users.GetOrCreateAsync(write.User.Issuer, write.User.Subject, cancellationToken);
        if (IsBeingEncrypted(account))
        {
            return new RecordWriteResult(RecordWriteOutcome.EncryptionInProgress);
        }

        if (write.Key != account.PublicKey || (write.Key is not null && write.Code is null))
        {
            return new RecordWriteResult(RecordWriteOutcome.WrongKey, CurrentKey: account.PublicKey);
        }

        // Kept with the record, so that what is sent later can be told from what arrived.
        var payload = write is { Content: { } plain, Key: null } ? SHA256.HashData(plain) : null;
        if (write is { Content: { } content, Key: not null })
        {
            using var stream = new MemoryStream(content, writable: false);
            if (await age.ReadHeaderAsync(stream, cancellationToken) is null)
            {
                return new RecordWriteResult(RecordWriteOutcome.NotEncrypted);
            }

            payload = await SHA256.HashDataAsync(stream, cancellationToken);
        }

        var limit = (await limits.GetAsync(account, cancellationToken)).MaxUserBytes;
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var existing = await records.FindAsync(account.Id, write.Kind, write.Id, cancellationToken);
            if (existing?.ReplacedContentId is not null)
            {
                await replaced.RemoveAsync(account.Id, write.Kind, write.Id, cancellationToken);
                continue;
            }

            var result = write.Content is null
                ? await DeleteAsync(account, write, existing, limit, cancellationToken)
                : await StoreAsync(account, write, payload, existing, limit, cancellationToken);
            if (result is not null)
            {
                return result;
            }
        }

        return new RecordWriteResult(RecordWriteOutcome.Busy);
    }

    public async Task<SyncResult<ReplacedPage>> ListReplacedAsync(
        UserIdentity user, string kind, Guid? after, int limit, CancellationToken cancellationToken = default)
    {
        var account = await users.FindAsync(user.Issuer, user.Subject, cancellationToken);
        if (account is null)
        {
            return new(new ReplacedPage([], null));
        }

        if (IsBeingEncrypted(account))
        {
            return new(null);
        }

        var kept = (await records.ListVersionsAsync(account.Id, cancellationToken))
            .Where(version => version.Kind == kind)
            .ToList();
        var start = after is null ? 0 : kept.FindIndex(version => version.EntryId == after) + 1;
        var found = kept.Skip(start).Where(version => version.ErasedAt is null).ToList();

        var page = new List<ReplacedRecord>();
        var bytes = 0L;
        foreach (var version in found.Take(limit))
        {
            bytes += version.SizeBytes;
            if (page.Count > 0 && bytes > syncLimits.MaxPageBytes)
            {
                break;
            }

            var kindOfKey = version.EncryptionKey is not null;
            var content = await ReadContentAsync(
                account.Id, version.RecordId, kind, version.ContentId, kindOfKey, cancellationToken);
            page.Add(new ReplacedRecord(
                version.EntryId,
                version.RecordId,
                version.EditedAt,
                version.ReplacedAt,
                version.ReplacedAt
                    + (account.DeletedRetentionDays is { } days ? TimeSpan.FromDays(days) : retention.Period),
                content,
                version.EncryptionKey,
                version.Code,
                ContentHash(version.EncryptionKey, version.PayloadSha256),
                content is null));
        }

        return new(new ReplacedPage(page, page.Count < found.Count ? page[^1].EntryId : null));
    }

    public async Task<bool> EraseReplacedAsync(
        UserIdentity user, string kind, Guid entryId, CancellationToken cancellationToken = default)
    {
        var account = await users.FindAsync(user.Issuer, user.Subject, cancellationToken);
        if (account is null
            || !await records.EraseVersionAsync(
                account.Id, kind, entryId, timeProvider.GetUtcNow(), cancellationToken))
        {
            return false;
        }

        await replaced.RemoveAllAsync(account.Id, CancellationToken.None);
        return true;
    }

    public async Task<bool> EraseDeletedAsync(
        UserIdentity user, string kind, Guid id, CancellationToken cancellationToken = default)
    {
        var account = await users.FindAsync(user.Issuer, user.Subject, cancellationToken);
        if (account is null
            || !await records.EraseAsync(account.Id, kind, id, timeProvider.GetUtcNow(), cancellationToken))
        {
            return false;
        }

        await replaced.RemoveAllAsync(account.Id, CancellationToken.None);
        return true;
    }

    private static bool IsBeingEncrypted(UserRecord account) =>
        account.Encryption is EncryptionState.Converting or EncryptionState.Signing;

    // Null when the record changed meanwhile and the change is to be worked out again.
    private async Task<RecordWriteResult?> DeleteAsync(
        UserRecord account, RecordWrite write, RecordRow? existing, long limit, CancellationToken cancellationToken)
    {
        if (existing is null || existing.ErasedAt is not null)
        {
            return new RecordWriteResult(RecordWriteOutcome.NotFound);
        }

        if (existing.DeletedAt is not null)
        {
            return new RecordWriteResult(
                RecordWriteOutcome.Stored, await ToRecordAsync(account.Id, existing, cancellationToken));
        }

        // Noted first, so that a cancelled key replacement can take back a delete its old key has no code for.
        if (account.Encryption == EncryptionState.Replacing)
        {
            await previous.SaveAsync(
                account.Id, $"deleted-{write.Kind}-{write.Id:N}", ReadOnlyMemory<byte>.Empty, cancellationToken);
        }

        var row = existing with
        {
            DeletedAt = timeProvider.GetUtcNow(), EditedAt = write.EditedAt, DeleteCode = write.Code,
        };
        return await SaveAsync(account, row, existing.Version, null, limit, cancellationToken);
    }

    private async Task<RecordWriteResult?> StoreAsync(
        UserRecord account,
        RecordWrite write,
        byte[]? payload,
        RecordRow? existing,
        long limit,
        CancellationToken cancellationToken)
    {
        var content = write.Content!;
        var encrypted = write.Key is not null;

        // Sending the same change again changes nothing.
        if (existing is { ErasedAt: null, DeletedAt: null } && existing.EncryptionKey == write.Key
            && existing.SizeBytes == content.Length)
        {
            var stored = await contents.ReadAsync(
                account.Id, write.Kind, existing.ContentId, encrypted, cancellationToken);
            if (stored is not null && stored.AsSpan().SequenceEqual(content))
            {
                return new RecordWriteResult(RecordWriteOutcome.Stored, ToRecord(existing, content));
            }
        }

        var contentId = Guid.NewGuid();
        var saved = false;
        try
        {
            // Noted first, so that the file is found should the server stop before a row points to it.
            await contents.NotePendingAsync(account.Id, write.Kind, contentId, encrypted, cancellationToken);
            await contents.SaveAsync(account.Id, write.Kind, contentId, encrypted, content, cancellationToken);
            var row = new RecordRow(
                write.Kind, write.Id, 0, write.EditedAt, write.EditedAt, contentId, content.Length, write.Key,
                encrypted ? write.Code : null, PayloadSha256: payload);

            // A version the device did not start from is kept, so that neither device's change is lost.
            var keep = existing is { ErasedAt: null } && existing.Version != write.BaseVersion
                ? new RecordVersionRow(
                    Guid.NewGuid(), write.Kind, write.Id, existing.ContentEditedAt, timeProvider.GetUtcNow(),
                    existing.ContentId, existing.SizeBytes, existing.EncryptionKey, existing.Code,
                    existing.PayloadSha256)
                : null;
            var result = await SaveAsync(account, row, existing?.Version, keep, limit, cancellationToken, content);
            saved = result?.Outcome == RecordWriteOutcome.Stored;
            return result;
        }
        catch (StorageFullException)
        {
            logger.LogError("Record refused: the file storage is full.");
            return new RecordWriteResult(RecordWriteOutcome.ServerStorageFull);
        }
        finally
        {
            if (!saved)
            {
                await contents.DeleteAsync(account.Id, write.Kind, contentId, encrypted, CancellationToken.None);
            }

            await contents.ClearPendingAsync(account.Id, write.Kind, contentId, encrypted, CancellationToken.None);
        }
    }

    private async Task<RecordWriteResult?> SaveAsync(
        UserRecord account,
        RecordRow row,
        long? expectedVersion,
        RecordVersionRow? keep,
        long limit,
        CancellationToken cancellationToken,
        byte[]? content = null)
    {
        var result = await records.SaveAsync(account.Id, row, expectedVersion, keep, limit, cancellationToken);
        switch (result.Outcome)
        {
            case RecordSaveOutcome.Saved:
                await replaced.RemoveAsync(account.Id, row.Kind, row.Id, CancellationToken.None);
                var stored = row with { Version = result.Version };
                return new RecordWriteResult(
                    RecordWriteOutcome.Stored,
                    content is null
                        ? await ToRecordAsync(account.Id, stored, CancellationToken.None)
                        : ToRecord(stored, content));
            case RecordSaveOutcome.LimitReached:
                return new RecordWriteResult(RecordWriteOutcome.LimitReached, LimitBytes: limit);
            case RecordSaveOutcome.WrongKey:
                return new RecordWriteResult(RecordWriteOutcome.WrongKey);
            default:
                return null;
        }
    }

    private async Task<SyncRecord> ToRecordAsync(long userId, RecordRow row, CancellationToken cancellationToken) =>
        ToRecord(
            row,
            row.ErasedAt is not null
                ? []
                : await ReadContentAsync(
                    userId, row.Id, row.Kind, row.ContentId, row.EncryptionKey is not null, cancellationToken));

    // Null when the file is gone, which must not pass for empty content.
    private async Task<byte[]?> ReadContentAsync(
        long userId, Guid recordId, string kind, Guid contentId, bool encrypted, CancellationToken cancellationToken)
    {
        var found = await contents.ReadAsync(userId, kind, contentId, encrypted, cancellationToken);
        if (found is null)
        {
            logger.LogError("The content of record {RecordId} is missing.", recordId);
        }

        return found;
    }

    private static SyncRecord ToRecord(RecordRow row, byte[]? content) =>
        new(
            row.Id, row.Version, row.EditedAt.ToUniversalTime(), row.ContentEditedAt.ToUniversalTime(), content,
            row.DeletedAt?.ToUniversalTime(), row.EncryptionKey, row.Code,
            row.DeletedAt is null ? null : row.DeleteCode,
            row.ErasedAt is null ? ContentHash(row.EncryptionKey, row.PayloadSha256) : null,
            content is null);

    // Of an encrypted record only the hash without its header is kept, and its code covers it.
    private static string? ContentHash(string? key, byte[]? hash) =>
        key is null && hash is not null ? Convert.ToHexStringLower(hash) : null;
}
