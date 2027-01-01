using FreeHold.Core.Managers;

namespace FreeHold.Api.Setup;

/// <summary>Brings the database's tables up to date before the server answers requests.</summary>
internal sealed class DatabaseUpdateStartup(IDatabaseUpdateManager updates) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => updates.UpdateAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
