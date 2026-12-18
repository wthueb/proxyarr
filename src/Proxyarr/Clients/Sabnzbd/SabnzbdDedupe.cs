using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Proxyarr.Configuration;
using Proxyarr.Dedupe;
using Proxyarr.Forwarding;
using Proxyarr.Logging;

namespace Proxyarr.Clients.Sabnzbd;

/// <summary>Filters SABnzbd listings by claim and publishes isolated import paths.</summary>
public sealed class SabnzbdDedupe(
    SabnzbdStagingService staging,
    SabnzbdStagingStore stagingStore,
    ClaimStore store,
    ILogger<SabnzbdDedupe> logger
)
{
    public static ValueTask TransformRequestAsync(
        HttpContext context,
        ClientInstanceConfig instance,
        HttpRequestMessage proxyRequest
    )
    {
        var mode = context.Request.Query["mode"].ToString().ToLowerInvariant();
        if (mode is "queue" or "history")
        {
            // Arr's category differs from the shared upstream category. Filter by claim instead.
            var uri = new UriBuilder(proxyRequest.RequestUri!);
            uri.Query = BuildForwardQuery(context.Request.Query, ("category", null), ("cat", null));
            proxyRequest.RequestUri = uri.Uri;
        }

        if (mode is "queue" or "history" or "get_config" or "fullstatus")
        {
            proxyRequest.Headers.Remove("Accept-Encoding");
        }

        return ValueTask.CompletedTask;
    }

    public async ValueTask<bool> TransformResponseAsync(
        HttpContext context,
        ClientInstanceConfig instance,
        HttpResponseMessage? response
    )
    {
        var mode = context.Request.Query["mode"].ToString().ToLowerInvariant();
        if (mode is not ("queue" or "history" or "get_config" or "fullstatus"))
        {
            return true;
        }

        try
        {
            if (response is null || !response.IsSuccessStatusCode)
            {
                throw new IOException("Upstream did not return a successful staging response.");
            }

            var ct = context.RequestAborted;
            var json = await response.Content.ReadAsStringAsync(ct);
            var root =
                JsonNode.Parse(json) as JsonObject
                ?? throw new IOException("Unrecognized SABnzbd response.");
            using var lease = new StagingListingLease();
            switch (mode)
            {
                case "queue":
                case "history":
                    await RewriteListingAsync(root, mode, instance, lease, ct);
                    break;
                case "get_config":
                    await RewriteConfigAsync(root, instance, ct);
                    break;
                case "fullstatus":
                    SabnzbdPathRewriter.RewriteFullStatus(root, instance);
                    break;
            }

            return await ResponseBody.ReplaceAsync(
                context,
                root.ToJsonString(),
                "application/json"
            );
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or JsonException
                        or InvalidOperationException
                        or ConfigurationException
            )
        {
            logger.LogError(
                null,
                "SABnzbd staged listing failed",
                ("ClaimInstance", instance.Name),
                ("Reason", ex.Message)
            );
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers.Remove("Content-Encoding");
            return await ResponseBody.ReplaceAsync(
                context,
                "{\"status\":false,\"error\":\"Staging unavailable; original paths withheld. Check Proxyarr logs and retry.\"}",
                "application/json"
            );
        }
    }

    private async Task RewriteListingAsync(
        JsonObject root,
        string container,
        ClientInstanceConfig instance,
        StagingListingLease lease,
        CancellationToken ct
    )
    {
        if (root[container] is not JsonObject listing || listing["slots"] is not JsonArray slots)
        {
            throw new IOException("Unrecognized upstream listing shape.");
        }

        var group = DedupeGroups.GroupKey(instance);
        var nzoIds = slots
            .OfType<JsonObject>()
            .Select(slot => slot["nzo_id"]?.GetValue<string>())
            .OfType<string>()
            .ToList();
        var claimed = await store.GetClaimedCategoriesByNzoIdAsync(
            group,
            instance.Name,
            nzoIds,
            ct
        );
        var categoryField = container == "queue" ? "cat" : "category";
        for (var index = slots.Count - 1; index >= 0; index--)
        {
            if (
                slots[index] is JsonObject slot
                && slot["nzo_id"]?.GetValue<string>() is { } id
                && claimed.ContainsKey(id)
            )
            {
                continue;
            }

            slots.RemoveAt(index);
        }

        if (
            slots.Count > 1000
            || slots
                .OfType<JsonObject>()
                .Select(slot => slot["nzo_id"]!.GetValue<string>())
                .Distinct()
                .Count() != slots.Count
        )
        {
            throw new IOException(
                "Staged listing exceeds 1000 entries or contains duplicate job IDs; request a smaller page."
            );
        }

        foreach (
            var slot in slots
                .OfType<JsonObject>()
                .OrderBy(slot => slot["nzo_id"]!.GetValue<string>(), StringComparer.Ordinal)
        )
        {
            var id = slot["nzo_id"]!.GetValue<string>();
            slot.Remove("path");
            slot.Remove("download_path");
            slot["storage"] =
                slot["status"]?.GetValue<string>() == "Completed"
                    ? await staging.StorageAsync(
                        instance,
                        id,
                        slot["storage"]?.GetValue<string>() ?? "",
                        slot["name"]?.GetValue<string>() ?? "",
                        slot[categoryField]?.GetValue<string>(),
                        lease,
                        ct
                    )
                    : "";
            slot[categoryField] = claimed[id];
        }

        if (listing["noofslots"] is JsonValue current)
        {
            listing["noofslots"] = current.TryGetValue<string>(out _)
                ? slots.Count.ToString()
                : slots.Count;
        }

        SabnzbdPathRewriter.RewriteRoots(listing, instance);
        await stagingStore.TouchAsync(group, nzoIds, ct);
    }

    private async Task RewriteConfigAsync(
        JsonObject root,
        ClientInstanceConfig instance,
        CancellationToken ct
    )
    {
        if (root["config"] is not JsonObject config)
        {
            throw new IOException("Unrecognized upstream configuration shape.");
        }

        var group = DedupeGroups.GroupKey(instance);
        var inject = (instance.Dedupe!.AnnounceCategories ?? [])
            .Concat(await store.GetClaimedCategoryNamesAsync(group, instance.Name, ct))
            .Where(name => !string.IsNullOrEmpty(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var categories = config["categories"] as JsonArray;
        if (categories is null && inject.Count > 0)
        {
            categories = [];
            config["categories"] = categories;
        }

        var existing = (categories ?? [])
            .OfType<JsonObject>()
            .Select(category => category["name"]?.GetValue<string>())
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in inject.Where(name => !existing.Contains(name)))
        {
            categories!.Add(new JsonObject { ["name"] = name });
        }

        SabnzbdPathRewriter.RewriteConfig(config, instance);
    }

    /// <summary>Rebuilds a query string; a null override removes that parameter.</summary>
    internal static string BuildForwardQuery(
        IQueryCollection query,
        params (string Key, string? Value)[] overrides
    )
    {
        var overridden = new HashSet<string>(
            overrides.Select(item => item.Key),
            StringComparer.OrdinalIgnoreCase
        );
        var pairs = new List<string>();
        foreach (var (key, values) in query)
        {
            if (!overridden.Contains(key))
            {
                pairs.AddRange(
                    values.Select(value =>
                        $"{Uri.EscapeDataString(key)}={Uri.EscapeDataString(value ?? "")}"
                    )
                );
            }
        }

        pairs.AddRange(
            overrides
                .Where(item => item.Value is not null)
                .Select(item =>
                    $"{Uri.EscapeDataString(item.Key)}={Uri.EscapeDataString(item.Value!)}"
                )
        );
        return string.Join('&', pairs);
    }

    internal static HttpContent RebuildNzbContent(IFormFile file, byte[] bytes)
    {
        var part = new ByteArrayContent(bytes);
        if (MediaTypeHeaderValue.TryParse(file.ContentType, out var contentType))
        {
            part.Headers.ContentType = contentType;
        }

        return new MultipartFormDataContent { { part, file.Name, file.FileName } };
    }
}
