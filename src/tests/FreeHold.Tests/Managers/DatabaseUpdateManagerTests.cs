using FreeHold.Core.Accessors;
using FreeHold.Core.Managers;
using Microsoft.Extensions.Logging;
using Moq;

namespace FreeHold.Tests.Managers;

[TestClass]
[TestCategory("Unit")]
public sealed class DatabaseUpdateManagerTests
{
    private static readonly DatabaseUpdate Second = new(2, "002-second", []);
    private static readonly DatabaseUpdate Third = new(3, "003-third", []);

    private readonly Mock<IDatabaseUpdateAccessor> _database = new();
    private readonly Mock<ILogger<DatabaseUpdateManager>> _log = new();

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    [DataRow(null, 2, 3)]
    [DataRow(2, 3, 3)]
    public async Task UpdateAsync_Behind_AppliesWhatIsMissingWithOneCopy(int? recorded, int first, int last)
    {
        _database.Setup(d => d.FindVersionAsync(Token)).ReturnsAsync(recorded);
        _database.Setup(d => d.HasFirstTablesAsync(Token)).ReturnsAsync(true);
        var applied = new List<(int, bool)>();
        _database.Setup(d => d.ApplyAsync(It.IsAny<DatabaseUpdate>(), It.IsAny<bool>(), Token))
            .Callback((DatabaseUpdate update, bool copy, CancellationToken _) => applied.Add((update.Number, copy)));

        await Manager(Second, Third).UpdateAsync(Token);

        Assert.AreSequenceEqual(
            Enumerable.Range(first, last - first + 1).Select(n => (n, n == first)).ToArray(), applied);
    }

    [TestMethod]
    [DataRow(3, true, "newer version")]
    [DataRow(null, false, "earlier version")]
    public async Task UpdateAsync_DatabaseItCannotUse_RefusesAndSaysWhy(int? recorded, bool usable, string why)
    {
        _database.Setup(d => d.FindVersionAsync(Token)).ReturnsAsync(recorded);
        _database.Setup(d => d.HasFirstTablesAsync(Token)).ReturnsAsync(usable);

        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => Manager(Second).UpdateAsync(Token));

        Assert.Contains(why, failure.Message);
        AssertLogged(LogLevel.Critical, why);
        _database.Verify(
            d => d.ApplyAsync(It.IsAny<DatabaseUpdate>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [TestMethod]
    public async Task UpdateAsync_UnreachableWithNothingToApply_LetsTheServerStart()
    {
        _database.Setup(d => d.FindVersionAsync(Token))
            .ThrowsAsync(new DataStoreException("No database.", new TimeoutException()));

        await Manager().UpdateAsync(Token);

        AssertLogged(LogLevel.Warning, "Could not check");
    }

    [TestMethod]
    public async Task UpdateAsync_UnreachableWithUpdates_Stops()
    {
        _database.Setup(d => d.FindVersionAsync(Token))
            .ThrowsAsync(new DataStoreException("No database.", new TimeoutException()));

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Manager(Second).UpdateAsync(Token));

        AssertLogged(LogLevel.Critical, "does not start");
    }

    [TestMethod]
    [DataRow(true, "FreeHoldUpdates")]
    [DataRow(false, "nothing of it was kept")]
    public async Task UpdateAsync_UpdateFails_StopsWithoutTheNextOne(bool denied, string advice)
    {
        _database.Setup(d => d.FindVersionAsync(Token)).ReturnsAsync(1);
        _database.Setup(d => d.ApplyAsync(Second, true, Token)).ThrowsAsync(
            denied
                ? new DatabaseAccessDeniedException(new TimeoutException())
                : new DataStoreException("Failed.", new TimeoutException()));

        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => Manager(Second, Third).UpdateAsync(Token));

        Assert.IsNull(failure.InnerException);

        AssertLogged(LogLevel.Critical, advice);
        _database.Verify(d => d.ApplyAsync(Third, It.IsAny<bool>(), Token), Times.Never);
    }

    [TestMethod]
    public void DatabaseUpdates_NumbersWithAGap_AreRefused() =>
        Assert.ThrowsExactly<InvalidOperationException>(() => new DatabaseUpdates([Third]));

    private DatabaseUpdateManager Manager(params DatabaseUpdate[] updates) =>
        new(_database.Object, new DatabaseUpdates(updates), _log.Object);

    private void AssertLogged(LogLevel level, string text) => _log.Verify(log => log.Log(
        level,
        It.IsAny<EventId>(),
        It.Is<It.IsAnyType>((state, _) => Convert.ToString(state)!.Contains(text)),
        It.IsAny<Exception?>(),
        It.IsAny<Func<It.IsAnyType, Exception?, string>>()));
}
