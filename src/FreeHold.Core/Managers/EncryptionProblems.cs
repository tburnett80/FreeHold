using System.Collections.Concurrent;
using FreeHold.Core.Telemetry;

namespace FreeHold.Core.Managers;

/// <summary>
/// What a conversion could not do, kept until the server restarts, when it is tried again. Register it as a
/// singleton.
/// </summary>
public sealed class EncryptionProblems
{
    private readonly ConcurrentDictionary<(long UserId, FailedItem Item), bool> _failed = new();
    private readonly ConcurrentDictionary<long, string> _errors = new();

    public void Fail(long userId, FailedItem item)
    {
        // Counted once, however often it is found again.
        if (_failed.TryAdd((userId, item), true))
        {
            FreeHoldSignals.EncryptionItemFailed(item.Reason);
        }
    }

    public bool HasFailed(long userId, string type, Guid id) =>
        _failed.Keys.Any(key => key.UserId == userId && key.Item.Type == type && key.Item.Id == id);

    public IReadOnlyList<FailedItem> Failed(long userId) =>
        [.. _failed.Keys.Where(key => key.UserId == userId).Select(key => key.Item)];

    public void SetError(long userId, string? error)
    {
        if (error is null)
        {
            _errors.TryRemove(userId, out _);
        }
        else
        {
            _errors[userId] = error;
        }
    }

    public string? Error(long userId) => _errors.GetValueOrDefault(userId);
}
