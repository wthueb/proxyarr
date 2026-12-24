using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Proxyarr.Configuration;
using Proxyarr.Dedupe;
using Proxyarr.Dedupe.Db;
using Proxyarr.Logging;

namespace Proxyarr.Clients.Sabnzbd;

public sealed class SabnzbdStagedLifecycle(
    ClaimStore claims,
    SabnzbdStagingStore store,
    SabnzbdStagingService staging,
    SabnzbdApiClientFactory apiFactory,
    KeyedAsyncLock locks,
    ILogger<SabnzbdStagedLifecycle> logger
)
{
    public async ValueTask<IResult?> OnRequestAsync(
        HttpContext context,
        ClientInstanceConfig instance
    )
    {
        var mode = context.Request.Query["mode"].ToString().ToLowerInvariant();
        var action = context.Request.Query["name"].ToString();
        var delete =
            mode is "queue" or "history"
            && action.Equals("delete", StringComparison.OrdinalIgnoreCase);
        if (mode is "queue" or "history" && action.Length > 0 && !delete)
        {
            return Error(
                "Only listing and per-ID delete actions are supported for staged dedupe.",
                400
            );
        }

        if (mode != "addfile" && mode != "retry" && !delete)
        {
            return null;
        }

        try
        {
            return mode == "addfile" ? await AddAsync(context, instance)
                : delete ? await DeleteAsync(context, instance)
                : await RetryAsync(context, instance);
        }
        catch (SabnzbdAuthenticationException)
        {
            return Error(
                "SABnzbd API credentials were not accepted.",
                StatusCodes.Status401Unauthorized
            );
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or HttpRequestException
                        or InvalidOperationException
                        or JsonException
                        or ConfigurationException
            )
        {
            logger.LogError(
                null,
                "SABnzbd staged lifecycle failed",
                ("ClaimInstance", instance.Name),
                ("Operation", mode),
                ("Reason", ex.Message)
            );
            return Error(
                "Staged operation could not complete; retained state is retryable. Check Proxyarr logs."
            );
        }
    }

    private async Task<IResult> AddAsync(HttpContext context, ClientInstanceConfig instance)
    {
        var ct = context.RequestAborted;
        if (!context.Request.HasFormContentType)
        {
            return Error("Staged dedupe requires an NZB multipart upload.", 400);
        }

        var form = await context.Request.ReadFormAsync(ct);
        var file = form.Files.FirstOrDefault();
        if (file is null)
        {
            return Error("Staged dedupe requires an NZB file.", 400);
        }

        byte[] nzb;
        await using (var stream = file.OpenReadStream())
        using (var buffer = new MemoryStream())
        {
            await stream.CopyToAsync(buffer, ct);
            nzb = buffer.ToArray();
        }

        var contentKey = NzbContentKey.Compute(nzb);
        var group = DedupeGroups.GroupKey(instance);
        var category = form["cat"].ToString() is { Length: > 0 } cat
            ? cat
            : context.Request.Query["cat"].ToString();
        var api = apiFactory.Create(instance, context.Request);
        using var jobLock = await locks.AcquireAsync($"{group}|{contentKey}", ct);
        var existing = await claims.GetByContentKeyAsync(group, contentKey, ct);
        if (existing is not null && existing.DeleteParameters is not null)
        {
            if (!existing.DeleteAcknowledged)
            {
                var queued = await api.ReadJobAsync("queue", existing.NzoId, ct);
                var target = await ReadDeleteTargetAsync(api, existing, queued, ct);
                await staging.CleanupJobAsync(instance, existing.Id, ct);
                if (!await FinishDeleteAsync(api, context.Request, instance, existing, target, ct))
                {
                    return Error(
                        "Previous generation is pending deletion; retry before re-grabbing."
                    );
                }
            }
        }
        else if (existing is not null)
        {
            var live = await api.JobIsLiveAuthoritativeAsync(existing.NzoId, ct);
            if (live != true)
            {
                logger.LogWarning(
                    "SABnzbd staged job orphaned or upstream state unknown; claims retained",
                    ("JobId", existing.Id),
                    ("ClaimInstance", instance.Name)
                );
                return Error(
                    "Tracked job is absent or upstream state is unknown; original and claims require operator verification."
                );
            }

            await claims.AddClaimAsync(existing.Id, instance.Name, category, ct);
            return Results.Json(new { status = true, nzo_ids = new[] { existing.NzoId } });
        }

        using var content = SabnzbdDedupe.RebuildNzbContent(file, nzb);
        var query = SabnzbdDedupe.BuildForwardQuery(
            context.Request.Query,
            ("cat", instance.Dedupe!.Category),
            ("output", "json")
        );
        var (status, body) = await api.SendAsync(HttpMethod.Post, query, content, ct);
        if (
            !Success(status)
            || !SabnzbdApiClient.ResultSucceeded(body)
            || SabnzbdApiClient.ParseNzoIds(body).FirstOrDefault() is not { } nzoId
        )
        {
            return Error("SABnzbd did not acknowledge the NZB add.");
        }

        if (existing is null)
        {
            await claims.AddJobAsync(
                group,
                contentKey,
                nzoId,
                instance.Name,
                category,
                CancellationToken.None
            );
        }
        else
        {
            await store.BeginGenerationAsync(existing.Id, nzoId, CancellationToken.None);
            await claims.AddClaimAsync(
                existing.Id,
                instance.Name,
                category,
                CancellationToken.None
            );
        }

        return Results.Json(new { status = true, nzo_ids = new[] { nzoId } });
    }

    private async Task<IResult> DeleteAsync(HttpContext context, ClientInstanceConfig instance)
    {
        var ct = context.RequestAborted;
        var value = context.Request.Query["value"].ToString();
        if (value.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            return Error(
                "Bulk deletion (value=all) is disabled for staged dedupe; release individual owned IDs.",
                400
            );
        }

        var api = apiFactory.Create(instance, context.Request);
        var group = DedupeGroups.GroupKey(instance);
        foreach (
            var id in value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct()
        )
        {
            var observed = await claims.GetByNzoIdAsync(group, id, ct);
            if (observed is null)
            {
                continue;
            }

            using var jobLock = await locks.AcquireAsync(
                SabnzbdStagingService.JobLock(observed),
                ct
            );
            var job = await claims.GetByNzoIdAsync(group, id, ct);
            if (job is null || !job.Claims.Any(claim => claim.Instance == instance.Name))
            {
                continue;
            }

            var queued = await api.ReadJobAsync("queue", id, ct);
            var finalRelease = job.Claims.All(claim =>
                claim.Instance == instance.Name || claim.ReleasedAt is not null
            );
            var target =
                finalRelease && !job.DeleteAcknowledged
                    ? await ReadDeleteTargetAsync(api, job, queued, ct)
                    : default;
            if (target.Deferred)
            {
                return Error("SABnzbd has not reported a deletable job state; retry later.", 409);
            }

            var parameters = JsonSerializer.Serialize(
                new Dictionary<string, string>
                {
                    ["del_files"] = context.Request.Query["del_files"].ToString(),
                    ["archive"] = context.Request.Query["archive"].ToString(),
                }
            );
            await store.ReleaseAsync(job.Id, instance.Name, parameters, ct);
            await staging.CleanupJobAsync(instance, job.Id, ct);
            job = (await claims.GetByNzoIdAsync(group, id, ct))!;
            if (job.DeleteAcknowledged)
            {
                await staging.PruneReleaseDirectoriesAsync(instance, job, ct);
            }
            else if (
                job.DeleteParameters is not null
                && !await FinishDeleteAsync(api, context.Request, instance, job, target, ct)
            )
            {
                return Error(
                    "Final deletion is not confirmed; intent retained for an authenticated retry."
                );
            }

            logger.LogInformation(
                "SABnzbd staged claim released",
                ("JobId", job.Id),
                ("ClaimInstance", instance.Name),
                ("Generation", job.Generation)
            );
        }

        return Results.Json(new { status = true });
    }

    private readonly record struct DeleteTarget(
        string? Mode,
        SabnzbdJobStatus? Completed = null,
        bool Deferred = false
    );

    private static async Task<DeleteTarget> ReadDeleteTargetAsync(
        SabnzbdApiClient api,
        Job job,
        SabnzbdJobStatus? queued,
        CancellationToken ct
    )
    {
        if (job.UpstreamDeleteState == UpstreamDeleteState.Confirmed)
        {
            return default;
        }

        if (queued is not null && queued.Status != "Completed")
        {
            return new DeleteTarget("queue");
        }

        var history = await api.ReadJobAsync("history", job.NzoId, ct);
        if (
            queued is null
            && history is null
            && job.UpstreamDeleteState == UpstreamDeleteState.NotStarted
        )
        {
            history = await api.ReadJobAsync("history", job.NzoId, ct, archived: true);
        }

        return history switch
        {
            { Status: "Completed", Storage: var storage }
                when !string.IsNullOrWhiteSpace(storage) => new DeleteTarget("history", history),
            { Status: "Failed" } => new DeleteTarget("history"),
            null when queued is null => default,
            _ => new DeleteTarget(null, Deferred: true),
        };
    }

    private async Task<bool> FinishDeleteAsync(
        SabnzbdApiClient api,
        HttpRequest incoming,
        ClientInstanceConfig instance,
        Job job,
        DeleteTarget target,
        CancellationToken ct
    )
    {
        if (target.Deferred)
        {
            return false;
        }

        if (job.UpstreamDeleteState != UpstreamDeleteState.Confirmed)
        {
            if (target.Completed is { Storage: { } storage } completed)
            {
                await staging.RememberOriginalAsync(
                    instance,
                    job,
                    storage,
                    completed.Title,
                    completed.Category,
                    ct
                );
            }

            if (target.Mode is { } mode)
            {
                var previous = job.UpstreamDeleteState;
                await store.SaveUpstreamDeleteStateAsync(job, UpstreamDeleteState.Prepared, ct);
                var result = await SendDeleteAsync(
                    api,
                    incoming,
                    job,
                    mode,
                    target.Completed is not null,
                    ct
                );
                if (result is not true)
                {
                    if (result is false && previous == UpstreamDeleteState.NotStarted)
                    {
                        await store.SaveUpstreamDeleteStateAsync(
                            job,
                            previous,
                            CancellationToken.None
                        );
                    }

                    return false;
                }
            }
            else if (
                job.UpstreamDeleteState == UpstreamDeleteState.NotStarted
                && job.CompletedOriginals is null
            )
            {
                return false;
            }

            await store.SaveUpstreamDeleteStateAsync(
                job,
                UpstreamDeleteState.Confirmed,
                CancellationToken.None
            );
        }

        await staging.FinishOriginalCleanupAsync(instance, job, ct);
        return true;
    }

    private static async Task<bool?> SendDeleteAsync(
        SabnzbdApiClient api,
        HttpRequest incoming,
        Job job,
        string mode,
        bool completed,
        CancellationToken ct
    )
    {
        var saved = JsonSerializer.Deserialize<Dictionary<string, string>>(job.DeleteParameters!)!;
        var query = QueryHelpers
            .AddQueryString(
                "",
                new Dictionary<string, string?>
                {
                    ["mode"] = mode,
                    ["name"] = "delete",
                    ["value"] = job.NzoId,
                    ["del_files"] = completed ? "1" : saved.GetValueOrDefault("del_files"),
                    ["archive"] = saved.GetValueOrDefault("archive"),
                    ["apikey"] = incoming.Query["apikey"].ToString(),
                    ["output"] = "json",
                }
            )
            .TrimStart('?');
        var (status, body) = await api.SendAsync(HttpMethod.Get, query, null, ct);
        return Success(status) ? SabnzbdApiClient.ParseResultStatus(body) : null;
    }

    private async Task<IResult> RetryAsync(HttpContext context, ClientInstanceConfig instance)
    {
        var ct = context.RequestAborted;
        var group = DedupeGroups.GroupKey(instance);
        var oldId = context.Request.Query["value"].ToString();
        var observed = await claims.GetByNzoIdAsync(group, oldId, ct);
        if (observed is null)
        {
            return Error("Retry requires an active owned job.", 400);
        }

        using var jobLock = await locks.AcquireAsync(SabnzbdStagingService.JobLock(observed), ct);
        var job = await claims.GetByNzoIdAsync(group, oldId, ct);
        if (
            job is null
            || job.DeleteParameters is not null
            || !job.Claims.Any(claim => claim.Instance == instance.Name && claim.ReleasedAt is null)
        )
        {
            return Error("Retry requires an active claim without pending deletion.", 409);
        }

        var api = apiFactory.Create(instance, context.Request);
        var (status, body) = await api.SendAsync(
            HttpMethod.Get,
            SabnzbdDedupe.BuildForwardQuery(context.Request.Query, ("output", "json")),
            null,
            ct
        );
        if (!Success(status) || !SabnzbdApiClient.ResultSucceeded(body))
        {
            return Error("SABnzbd did not acknowledge retry.");
        }

        var id = SabnzbdApiClient.ParseNzoIds(body).FirstOrDefault();
        if (id is null)
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.TryGetProperty("nzo_id", out var single))
            {
                id = single.GetString();
            }
        }

        if (string.IsNullOrEmpty(id))
        {
            return Error(
                "Retry returned no job ID; claims are retained for operator verification."
            );
        }

        if (id != oldId)
        {
            await store.BeginGenerationAsync(job.Id, id, CancellationToken.None);
            await staging.CleanupJobAsync(instance, job.Id, ct);
        }

        return Results.Content(body, "application/json");
    }

    private static bool Success(HttpStatusCode status) =>
        status is >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices;

    private static IResult Error(string message, int status = 503) =>
        Results.Json(new { status = false, error = message }, statusCode: status);
}
