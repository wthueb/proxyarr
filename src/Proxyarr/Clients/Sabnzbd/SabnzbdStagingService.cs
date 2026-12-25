using System.Security.Cryptography;
using System.Text.Json;
using Proxyarr.Configuration;
using Proxyarr.Dedupe;
using Proxyarr.Dedupe.Db;
using Proxyarr.Logging;

namespace Proxyarr.Clients.Sabnzbd;

public sealed class SabnzbdStagingService(
    ProxyConfig config,
    ClaimStore claims,
    SabnzbdStagingStore store,
    IStagingFileSystem filesystem,
    KeyedAsyncLock locks,
    ILogger<SabnzbdStagingService> logger
) : IDisposable
{
    private readonly List<IDisposable> _leases = [];
    private readonly Dictionary<string, string> _owners = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _work = new(2);
    private readonly SemaphoreSlim _originalWork = new(1);
    private static readonly TimeSpan ReleaseDirectoryRetryWindow = TimeSpan.FromMinutes(5);

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var upstreams = config
            .ResolvedClients.Where(instance => instance.Type == "sabnzbd")
            .GroupBy(instance => instance.UpstreamName)
            .ToList();
        if (upstreams.Count > 0)
        {
            using var dbParent = UnixDirectory.Open(
                Path.GetDirectoryName(Path.GetFullPath(config.Database!))!
            );
            _leases.Add(dbParent.CreateLease(Path.GetFileName(config.Database!) + ".staging-lock"));
        }

        var identities = upstreams.ToDictionary(
            upstream => upstream.Key,
            upstream =>
                (
                    Identity: UpstreamIdentity(upstream),
                    Groups: upstream.Select(DedupeGroups.GroupKey).Distinct().ToArray()
                )
        );
        await store.ValidateUpstreamsAsync(identities, ct);
        if (upstreams.Count == 0)
        {
            return;
        }

        foreach (var upstream in upstreams)
        {
            var instance = upstream.First();
            var staging = instance.Staging!;
            var owner = await store.RegisterAsync(
                upstream.Key,
                identities[upstream.Key].Identity,
                ct
            );
            _owners.Add(upstream.Key, owner);
            try
            {
                if (
                    staging.SharedUid is { } uid
                    && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                    && UnixDirectory.EffectiveUserId != uid
                )
                {
                    throw new IOException(
                        $"Proxyarr runs as UID {UnixDirectory.EffectiveUserId}, but shared_uid is {uid}. Run Proxyarr, SABnzbd and Arr under that shared UID."
                    );
                }

                _leases.Add(filesystem.OwnRoot(staging.LocalRoot, owner));
                foreach (var source in staging.SourcePaths.Select(mapping => mapping.To).Distinct())
                {
                    filesystem.Probe(source, staging.LocalRoot);
                }

                using var root = UnixDirectory.Open(staging.LocalRoot);
                foreach (var consumer in upstream)
                {
                    consumer.StagingNamespace = ReportedNamespace(consumer);
                    using var scope = root.RelativeParent(
                        Namespace(consumer) + "/placeholder",
                        create: true
                    );
                }
            }
            catch (Exception ex)
                when (ex
                        is IOException
                            or UnauthorizedAccessException
                            or PlatformNotSupportedException
                )
            {
                throw new ConfigurationException(
                    $"SABnzbd upstream '{upstream.Key}' staging check failed at '{staging.LocalRoot}': {ex.Message} Verify source_paths, the single parent bind mount, shared UID and read/write/traverse permissions.",
                    ex
                );
            }
        }

        foreach (var view in await store.LocalWorkAsync(ct))
        {
            var instance =
                config.ResolvedClients.SingleOrDefault(instance =>
                    instance.Type == "sabnzbd"
                    && instance.Name == view.Instance
                    && instance.UpstreamName == view.UpstreamName
                )
                ?? throw new ConfigurationException(
                    "Recorded staging work has no configured instance; restore the previous configuration and drain."
                );
            if (view.State == StagingViewState.CleanupPending)
            {
                try
                {
                    await CleanupViewAsync(instance, view, ct);
                }
                catch (Exception ex) when (ex is IOException or JsonException)
                {
                    LogPendingCleanup(view.JobId, ex);
                }
            }
            else if (filesystem.Recover(instance.Staging!.LocalRoot, view, Owner(instance)))
            {
                view.State = StagingViewState.Ready;
                await store.SaveViewAsync(view, ct);
            }
            else
            {
                filesystem.Cleanup(instance.Staging!.LocalRoot, view, Owner(instance));
            }
        }

        foreach (var job in await store.ConfirmedDeletesAsync(ct))
        {
            var instance =
                upstreams
                    .SelectMany(upstream => upstream)
                    .FirstOrDefault(instance => DedupeGroups.GroupKey(instance) == job.GroupKey)
                ?? throw new ConfigurationException(
                    "Pending original cleanup has no configured group; restore the previous configuration."
                );
            try
            {
                await CleanupJobAsync(instance, job.Id, ct);
                await FinishOriginalCleanupAsync(instance, job, ct);
            }
            catch (Exception ex) when (ex is IOException or JsonException or ConfigurationException)
            {
                LogPendingCleanup(job.Id, ex);
            }
        }

        await RetryReleaseDirectoriesAsync(ct);
    }

    private static string UpstreamIdentity(IGrouping<string, ClientInstanceConfig> upstream)
    {
        var instance = upstream.First();
        var json = JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                instance.Upstream,
                instance.Staging,
                Consumers = upstream
                    .Select(consumer => new { consumer.Name, Group = consumer.Dedupe!.Group })
                    .OrderBy(consumer => consumer.Name),
            }
        );
        return Convert.ToHexString(SHA256.HashData(json));
    }

    private void LogPendingCleanup(int jobId, Exception ex) =>
        logger.LogWarning(
            "SABnzbd cleanup remains pending; verify the files and retry the delete",
            ("JobId", jobId),
            ("Reason", ex.Message)
        );

    public string ReportedNamespace(ClientInstanceConfig instance) =>
        instance.Staging!.ReportedRoot + "/" + Namespace(instance);

    internal async Task<string> StorageAsync(
        ClientInstanceConfig instance,
        string nzoId,
        string source,
        string title,
        string? category,
        StagingListingLease lease,
        CancellationToken ct
    )
    {
        var group = DedupeGroups.GroupKey(instance);
        var observed =
            await claims.GetByNzoIdAsync(group, nzoId, ct)
            ?? throw new IOException("Claimed staging job no longer exists.");
        lease.Add(await locks.AcquireAsync(JobLock(observed), ct));
        var job =
            await claims.GetByNzoIdAsync(group, nzoId, ct)
            ?? throw new IOException("Job generation changed; retry listing.");
        var claim =
            job.Claims.SingleOrDefault(claim =>
                claim.Instance == instance.Name && claim.ReleasedAt is null
            ) ?? throw new IOException("Claim released during listing; retry listing.");
        if (job.DeleteParameters is not null)
        {
            throw new IOException("Job is pending upstream deletion.");
        }

        await RememberOriginalAsync(instance, job, source, title, category, ct);
        var view = await store.FindViewAsync(job, claim, ct);
        if (view?.State == StagingViewState.Ready)
        {
            return AvailableStorage(instance, view, title);
        }

        if (view is not null && view.State != StagingViewState.Preparing)
        {
            throw new IOException("Claim view is retired; a new explicit grab is required.");
        }

        await _work.WaitAsync(ct);
        try
        {
            if (
                view is not null
                && filesystem.Recover(instance.Staging!.LocalRoot, view, Owner(instance))
            )
            {
                view.State = StagingViewState.Ready;
                await store.SaveViewAsync(view, CancellationToken.None);
                return AvailableStorage(instance, view, title);
            }

            if (view is not null)
            {
                filesystem.Cleanup(instance.Staging!.LocalRoot, view, Owner(instance));
            }

            var payload = filesystem.Resolve(instance.Staging!, source);
            if (view is null)
            {
                var id = Guid.NewGuid().ToString("N");
                view = new StagingView
                {
                    Id = id,
                    JobId = job.Id,
                    Generation = job.Generation,
                    Instance = instance.Name,
                    Attempt = claim.Attempt,
                    UpstreamName = instance.UpstreamName,
                    RelativePath =
                        $"{Namespace(instance)}/{job.Id}-g{job.Generation}-a{claim.Attempt}-{id}",
                    State = StagingViewState.Preparing,
                };
                SetPayload(view, source, payload);
                await store.AddViewAsync(view, ct);
            }
            else
            {
                SetPayload(view, source, payload);
                await store.SaveViewAsync(view, ct);
            }

            filesystem.Prepare(instance.Staging!.LocalRoot, view, payload, Owner(instance), ct);
            view.State = StagingViewState.Ready;
            await store.SaveViewAsync(view, CancellationToken.None);
            logger.LogInformation(
                "SABnzbd staging view published",
                ("JobId", job.Id),
                ("ClaimInstance", instance.Name),
                ("Generation", job.Generation),
                ("State", view.State)
            );
            return ReportedPath(instance, view, title);
        }
        finally
        {
            _work.Release();
        }
    }

    internal async Task RememberOriginalAsync(
        ClientInstanceConfig instance,
        Job job,
        string storage,
        string? title,
        string? category,
        CancellationToken ct
    )
    {
        var originals = SabnzbdStagingStore.Originals(job);
        var index = originals.FindIndex(original =>
            original.Generation == job.Generation && original.Storage == storage
        );
        if (index >= 0)
        {
            var existing = originals[index];
            if (
                existing.ReleaseContainerIdentity is null
                && StagingOriginals.RecognizeReleaseDirectory(
                    instance.Staging!,
                    existing,
                    title,
                    category
                )
                    is { } identity
            )
            {
                originals[index] = existing with { ReleaseContainerIdentity = identity };
                await store.SaveOriginalsAsync(job, originals, ct);
            }

            return;
        }

        await _originalWork.WaitAsync(ct);
        try
        {
            var original = StagingOriginals.Capture(
                instance.Staging!,
                job.Generation,
                storage,
                title,
                category
            );
            if (original is null)
            {
                return;
            }

            var comparison = OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var otherPaths = await store.OtherOriginalPathsAsync(job.Id, ct);
            if (
                otherPaths.Any(path => Overlaps(path, original.Path, comparison))
                || originals.Any(existing =>
                    Overlaps(existing.Path, original.Path, comparison)
                    && !string.Equals(existing.Path, original.Path, comparison)
                )
            )
            {
                throw new IOException(
                    "Completed storage overlaps another recorded payload; use dedicated release paths."
                );
            }

            originals.RemoveAll(existing =>
                string.Equals(existing.Path, original.Path, comparison)
            );
            originals.Add(original);
            await store.SaveOriginalsAsync(job, originals, ct);
        }
        finally
        {
            _originalWork.Release();
        }
    }

    internal async Task FinishOriginalCleanupAsync(
        ClientInstanceConfig instance,
        Job job,
        CancellationToken ct
    )
    {
        var originals = SabnzbdStagingStore.Originals(job);
        while (originals.FindIndex(original => original.PruneUntil is null) is >= 0 and var index)
        {
            ct.ThrowIfCancellationRequested();
            var original = originals[index];
            StagingOriginals.DeletePayload(instance.Staging!, original);
            if (original.ReleaseContainerIdentity is null)
            {
                originals.RemoveAt(index);
            }
            else
            {
                originals[index] = original with
                {
                    PruneUntil = DateTimeOffset.UtcNow + ReleaseDirectoryRetryWindow,
                };
            }

            await store.SaveOriginalsAsync(job, originals, CancellationToken.None);
        }

        await store.AcknowledgeDeleteAsync(job.Id, CancellationToken.None);
        await PruneReleaseDirectoriesAsync(instance, job, ct, initialAttempt: true);
    }

    internal async Task PruneReleaseDirectoriesAsync(
        ClientInstanceConfig instance,
        Job job,
        CancellationToken ct,
        bool initialAttempt = false
    )
    {
        var originals = SabnzbdStagingStore.Originals(job);
        var changed = false;
        for (var i = originals.Count - 1; i >= 0; i--)
        {
            ct.ThrowIfCancellationRequested();
            var original = originals[i];
            if (original.PruneUntil is not { } until)
            {
                continue;
            }

            if (until <= DateTimeOffset.UtcNow)
            {
                logger.LogDebug("SABnzbd release directory cleanup expired", ("JobId", job.Id));
            }
            else
            {
                try
                {
                    if (!StagingOriginals.TryPruneReleaseDirectory(instance.Staging!, original))
                    {
                        if (initialAttempt)
                        {
                            logger.LogInformation(
                                "SABnzbd release directory not empty; cleanup will retry",
                                ("JobId", job.Id)
                            );
                        }

                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogDebug(
                        "SABnzbd release directory cleanup deferred",
                        ("JobId", job.Id),
                        ("Reason", ex.Message)
                    );
                    continue;
                }
            }

            originals.RemoveAt(i);
            changed = true;
        }

        if (changed)
        {
            await store.SaveOriginalsAsync(job, originals, CancellationToken.None);
        }
    }

    internal async Task RetryReleaseDirectoriesAsync(CancellationToken ct)
    {
        var instances = config
            .ResolvedClients.Where(instance => instance.Type == "sabnzbd")
            .ToLookup(DedupeGroups.GroupKey);
        var groups = instances.Select(group => group.Key).ToArray();
        if (groups.Length == 0)
        {
            return;
        }

        foreach (var observed in await store.AcknowledgedDeletesWithOriginalsAsync(groups, ct))
        {
            using var jobLock = await locks.AcquireAsync(JobLock(observed), ct);
            var job = await claims.GetByContentKeyAsync(observed.GroupKey, observed.ContentKey, ct);
            if (job is { DeleteAcknowledged: true } && job.Generation == observed.Generation)
            {
                try
                {
                    await PruneReleaseDirectoriesAsync(instances[job.GroupKey].First(), job, ct);
                }
                catch (JsonException ex)
                {
                    LogPendingCleanup(job.Id, ex);
                }
            }
        }
    }

    private static bool Overlaps(string first, string second, StringComparison comparison) =>
        first.Equals(second, comparison)
        || first.StartsWith(second + "/", comparison)
        || second.StartsWith(first + "/", comparison);

    public async Task CleanupJobAsync(
        ClientInstanceConfig instance,
        int jobId,
        CancellationToken ct
    )
    {
        foreach (
            var view in (await store.LocalWorkAsync(ct)).Where(view =>
                view.JobId == jobId && view.State == StagingViewState.CleanupPending
            )
        )
        {
            await CleanupViewAsync(instance, view, ct);
        }
    }

    private async Task CleanupViewAsync(
        ClientInstanceConfig instance,
        StagingView view,
        CancellationToken ct
    )
    {
        filesystem.Cleanup(instance.Staging!.LocalRoot, view, Owner(instance));
        view.State = StagingViewState.Cleaned;
        await store.SaveViewAsync(view, ct);
        logger.LogInformation(
            "SABnzbd staging view cleaned",
            ("JobId", view.JobId),
            ("ClaimInstance", view.Instance),
            ("Generation", view.Generation),
            ("State", view.State)
        );
    }

    private void SetPayload(StagingView view, string source, StagingPayload payload)
    {
        view.Source = source;
        view.StorageSuffix = payload.StorageSuffix;
        view.Manifest = filesystem.Manifest(payload);
    }

    private string Namespace(ClientInstanceConfig instance) =>
        $"{Owner(instance)}/{instance.UpstreamName}/{instance.Dedupe!.Group}/{instance.Name}";

    private string Owner(ClientInstanceConfig instance) => _owners[instance.UpstreamName];

    private string AvailableStorage(ClientInstanceConfig instance, StagingView view, string title)
    {
        var path = ReportedPath(instance, view, title);
        var root = instance.Staging!.LocalRoot;
        if (filesystem.StorageExists(root, view))
        {
            return path;
        }

        var scope = Namespace(instance);
        var unavailable = ReportedPath(instance, scope, ".proxyarr-unavailable", title);
        filesystem.EnsureEmptyDirectory(root, scope + "/.proxyarr-unavailable");
        return unavailable;
    }

    private static string ReportedPath(
        ClientInstanceConfig instance,
        StagingView view,
        string title
    ) => ReportedPath(instance, view.RelativePath, view.StorageSuffix, title);

    private static string ReportedPath(
        ClientInstanceConfig instance,
        string parent,
        string suffix,
        string title
    )
    {
        var staging = instance.Staging!;
        if (
            (staging.ReportedRoot + "/" + staging.LocalRoot + "/" + parent)
                .Split('/')
                .Contains(title, StringComparer.Ordinal)
        )
        {
            throw new IOException(
                "Job title collides with a staging ancestor; refusing an ambiguous Arr import/cleanup root."
            );
        }

        return $"{staging.ReportedRoot}/{parent}/{suffix}";
    }

    public static string JobLock(Job job) => $"{job.GroupKey}|{job.ContentKey}";

    public void Dispose()
    {
        foreach (var lease in _leases)
        {
            lease.Dispose();
        }

        _work.Dispose();
        _originalWork.Dispose();
    }
}
