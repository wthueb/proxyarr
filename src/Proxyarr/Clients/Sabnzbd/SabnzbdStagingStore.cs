using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Proxyarr.Dedupe.Db;

namespace Proxyarr.Clients.Sabnzbd;

public sealed class SabnzbdStagingStore(IDbContextFactory<ProxyarrDbContext> factory)
{
    public async Task<StagingView?> FindViewAsync(Job job, Claim claim, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db
            .StagingViews.AsNoTracking()
            .SingleOrDefaultAsync(
                view =>
                    view.JobId == job.Id
                    && view.Generation == job.Generation
                    && view.Instance == claim.Instance
                    && view.Attempt == claim.Attempt,
                ct
            );
    }

    public async Task SaveViewAsync(StagingView view, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        view.Job = null!;
        db.StagingViews.Update(view);
        await db.SaveChangesAsync(ct);
    }

    public async Task AddViewAsync(StagingView view, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        db.StagingViews.Add(view);
        await db.SaveChangesAsync(ct);
    }

    public async Task<List<StagingView>> LocalWorkAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db
            .StagingViews.AsNoTracking()
            .Where(view =>
                view.State == StagingViewState.Preparing
                || view.State == StagingViewState.CleanupPending
            )
            .ToListAsync(ct);
    }

    public async Task<bool> ReleaseAsync(
        int jobId,
        string instance,
        string parameters,
        CancellationToken ct
    )
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var job = await db.Jobs.Include(job => job.Claims).SingleAsync(job => job.Id == jobId, ct);
        var claim = job.Claims.SingleOrDefault(claim => claim.Instance == instance);
        if (claim is null)
        {
            return false;
        }

        if (claim.ReleasedAt is null)
        {
            claim.ReleasedAt = DateTime.UtcNow;
            await db
                .StagingViews.Where(view =>
                    view.JobId == jobId
                    && view.Instance == instance
                    && view.State != StagingViewState.Cleaned
                )
                .ExecuteUpdateAsync(
                    set => set.SetProperty(view => view.State, StagingViewState.CleanupPending),
                    ct
                );
            if (job.Claims.All(claim => claim.ReleasedAt is not null))
            {
                job.DeleteParameters ??= parameters;
            }

            await db.SaveChangesAsync(ct);
        }

        await tx.CommitAsync(ct);
        return true;
    }

    internal static List<CompletedOriginal> Originals(Job job) =>
        job.CompletedOriginals is null
            ? []
            : JsonSerializer.Deserialize<List<CompletedOriginal>>(job.CompletedOriginals)!;

    internal async Task<List<string>> OtherOriginalPathsAsync(int jobId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var snapshots = await db
            .Jobs.Where(job =>
                job.Id != jobId && !job.DeleteAcknowledged && job.CompletedOriginals != null
            )
            .Select(job => job.CompletedOriginals!)
            .ToListAsync(ct);
        return snapshots
            .SelectMany(snapshot => JsonSerializer.Deserialize<List<CompletedOriginal>>(snapshot)!)
            .Where(original => original.PruneUntil is null)
            .Select(original => original.Path)
            .ToList();
    }

    internal async Task SaveOriginalsAsync(
        Job job,
        List<CompletedOriginal> originals,
        CancellationToken ct
    )
    {
        var snapshot = JsonSerializer.Serialize(originals);
        await using var db = await factory.CreateDbContextAsync(ct);
        await db
            .Jobs.Where(row => row.Id == job.Id)
            .ExecuteUpdateAsync(
                set => set.SetProperty(row => row.CompletedOriginals, snapshot),
                ct
            );
        job.CompletedOriginals = snapshot;
    }

    public async Task SaveUpstreamDeleteStateAsync(
        Job job,
        UpstreamDeleteState state,
        CancellationToken ct
    )
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db
            .Jobs.Where(row => row.Id == job.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.UpstreamDeleteState, state), ct);
        job.UpstreamDeleteState = state;
    }

    public async Task<List<Job>> ConfirmedDeletesAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db
            .Jobs.AsNoTracking()
            .Where(job =>
                job.UpstreamDeleteState == UpstreamDeleteState.Confirmed && !job.DeleteAcknowledged
            )
            .ToListAsync(ct);
    }

    public async Task<List<Job>> AcknowledgedDeletesWithOriginalsAsync(
        string[] groups,
        CancellationToken ct
    )
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db
            .Jobs.AsNoTracking()
            .Where(job =>
                groups.Contains(job.GroupKey)
                && job.DeleteAcknowledged
                && job.CompletedOriginals != null
                && job.CompletedOriginals != "[]"
            )
            .ToListAsync(ct);
    }

    public async Task AcknowledgeDeleteAsync(int jobId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db
            .Jobs.Where(job => job.Id == jobId)
            .ExecuteUpdateAsync(set => set.SetProperty(job => job.DeleteAcknowledged, true), ct);
    }

    public async Task BeginGenerationAsync(int jobId, string nzoId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db
            .StagingViews.Where(view =>
                view.JobId == jobId
                && view.State != StagingViewState.Cleaned
                && db.Claims.Any(claim =>
                    claim.JobId == jobId
                    && claim.Instance == view.Instance
                    && claim.ReleasedAt != null
                )
            )
            .ExecuteUpdateAsync(
                set => set.SetProperty(view => view.State, StagingViewState.CleanupPending),
                ct
            );
        var job = await db.Jobs.SingleAsync(job => job.Id == jobId, ct);
        if (job.DeleteAcknowledged)
        {
            job.CompletedOriginals = null;
        }

        job.Generation++;
        job.NzoId = nzoId;
        job.DeleteParameters = null;
        job.UpstreamDeleteState = UpstreamDeleteState.NotStarted;
        job.DeleteAcknowledged = false;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task TouchAsync(
        string group,
        IReadOnlyCollection<string> ids,
        CancellationToken ct
    )
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db
            .Jobs.Where(job => job.GroupKey == group && ids.Contains(job.NzoId))
            .ExecuteUpdateAsync(set => set.SetProperty(job => job.LastSeenAt, DateTime.UtcNow), ct);
    }

    public async Task<string> RegisterAsync(string name, string identity, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var installation = await db.StagingInstallations.FindAsync([name], ct);
        if (installation is null)
        {
            installation = new StagingInstallation
            {
                Name = name,
                Identity = identity,
                Owner = Guid.NewGuid().ToString("N"),
            };
            db.StagingInstallations.Add(installation);
        }
        else
        {
            installation.Identity = identity;
        }

        await db.SaveChangesAsync(ct);
        return installation.Owner;
    }

    public async Task ValidateUpstreamsAsync(
        IReadOnlyDictionary<string, (string Identity, string[] Groups)> configured,
        CancellationToken ct
    )
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var installations = await db.StagingInstallations.AsNoTracking().ToListAsync(ct);
        var affected = installations
            .Where(row =>
                !configured.TryGetValue(row.Name, out var upstream)
                || row.Identity != upstream.Identity
            )
            .Select(row => row.Name)
            .ToHashSet(StringComparer.Ordinal);
        if (affected.Count == 0)
        {
            return;
        }

        var unchangedGroups = installations
            .Where(row => !affected.Contains(row.Name))
            .SelectMany(row => configured[row.Name].Groups)
            .Distinct()
            .ToArray();
        if (
            await db.Jobs.AnyAsync(
                job =>
                    !unchangedGroups.Contains(job.GroupKey)
                    && (
                        !job.DeleteAcknowledged || job.Claims.Any(claim => claim.ReleasedAt == null)
                    ),
                ct
            )
            || await db.StagingViews.AnyAsync(
                view =>
                    affected.Contains(view.UpstreamName) && view.State != StagingViewState.Cleaned,
                ct
            )
        )
        {
            throw new InvalidOperationException(
                "Cannot remove or change a SABnzbd upstream with outstanding jobs or cleanup/deletion intents; restore its configuration and drain first."
            );
        }
    }
}
