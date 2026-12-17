using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Proxyarr.Dedupe.Db;

namespace Proxyarr.Tests;

public sealed class StagingMigrationTests
{
    [Fact]
    public async Task Upgrade_preserves_existing_jobs_claims_and_categories()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var options = new DbContextOptionsBuilder<ProxyarrDbContext>()
            .UseSqlite(connection)
            .Options;
        await using (var legacy = new ProxyarrDbContext(options))
        {
            await legacy.GetService<IMigrator>().MigrateAsync("20260710152016_InitialCreate", ct);
            await legacy.Database.ExecuteSqlRawAsync(
                "INSERT INTO Jobs (Id,GroupKey,ContentKey,NzoId,CreatedAt,LastSeenAt) VALUES (1,'sabnzbd|group:shared','content','nzo-1','2020-01-01','2020-01-01'); INSERT INTO Claims (JobId,Instance,Category,CreatedAt) VALUES (1,'sonarr','tv','2020-01-01'),(1,'sonarr4k','tv-4k','2020-01-01');",
                ct
            );
        }

        await using var current = new ProxyarrDbContext(options);
        await current.Database.MigrateAsync(ct);
        var migrations = (await current.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        Assert.Equal(2, migrations.Length);
        Assert.EndsWith("_SabnzbdStaging", migrations[1]);
        var job = await current.Jobs.Include(job => job.Claims).SingleAsync(ct);
        Assert.Equal("nzo-1", job.NzoId);
        Assert.Equal(2, job.Claims.Count);
        Assert.Equal(
            ["tv", "tv-4k"],
            job.Claims.OrderBy(claim => claim.Instance).Select(claim => claim.Category)
        );
        Assert.All(
            job.Claims,
            claim =>
            {
                Assert.Null(claim.ReleasedAt);
                Assert.Equal(0, claim.Attempt);
            }
        );
        Assert.Equal(0, job.Generation);
        Assert.Equal(UpstreamDeleteState.NotStarted, job.UpstreamDeleteState);
        Assert.Null(job.CompletedOriginals);
        Assert.Empty(await current.StagingViews.ToListAsync(ct));
        Assert.False(current.Database.HasPendingModelChanges());
    }
}
