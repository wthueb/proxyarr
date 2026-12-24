using System.Data.Common;
using Proxyarr.Configuration;
using Proxyarr.Logging;

namespace Proxyarr.Clients.Sabnzbd;

internal sealed class SabnzbdReleaseDirectoryCleanup(
    ProxyConfig config,
    SabnzbdStagingService staging,
    ILogger<SabnzbdReleaseDirectoryCleanup> logger
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.ResolvedClients.Any(instance => instance.Type == "sabnzbd"))
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await staging.RetryReleaseDirectoriesAsync(stoppingToken);
            }
            catch (DbException ex)
            {
                logger.LogWarning(
                    "SABnzbd release directory cleanup sweep failed",
                    ("Reason", ex.Message)
                );
            }
        }
    }
}
