using System.Net;
using System.Text.Json;
using Proxyarr.Configuration;

namespace Proxyarr.Clients.Sabnzbd;

/// <summary>
/// Makes SABnzbd <c>/api</c> side-calls on behalf of an in-flight proxied request, reusing that
/// request's <c>apikey</c> (the proxy stores no credentials). Created per request by
/// <see cref="SabnzbdApiClientFactory"/>.
/// </summary>
public sealed class SabnzbdApiClient(HttpClient http, string upstream, string apiKey)
{
    public const string HttpClientName = "sabnzbd-sidecall";

    /// <summary>
    /// Forwards a request to <c>/api?{query}</c> verbatim (the caller assembles the query, preserving
    /// the original request's parameters), returning the raw status and body.
    /// </summary>
    public async Task<(HttpStatusCode Status, string Body)> SendAsync(
        HttpMethod method,
        string query,
        HttpContent? content,
        CancellationToken cancellationToken
    )
    {
        using var request = new HttpRequestMessage(method, $"{upstream}/api?{query}")
        {
            Content = content,
        };
        using var response = await http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        return (response.StatusCode, body);
    }

    internal async Task<SabnzbdJobStatus?> ReadJobAsync(
        string mode,
        string nzoId,
        CancellationToken ct,
        bool archived = false
    )
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new SabnzbdAuthenticationException();
        }

        var query =
            $"mode={mode}&nzo_ids={Uri.EscapeDataString(nzoId)}&start=0&limit=1&output=json&apikey={Uri.EscapeDataString(apiKey)}";
        var (status, body) = await SendAsync(
            HttpMethod.Get,
            archived ? query + "&archive=1" : query,
            null,
            ct
        );
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new SabnzbdAuthenticationException();
        }

        if (status is < HttpStatusCode.OK or >= HttpStatusCode.MultipleChoices)
        {
            throw new IOException("SABnzbd did not return a successful job lookup.");
        }

        using var json = JsonDocument.Parse(body);
        if (
            !json.RootElement.TryGetProperty(mode, out var listing)
            || !listing.TryGetProperty("slots", out var slots)
            || slots.ValueKind != JsonValueKind.Array
            || slots.GetArrayLength() > 1
        )
        {
            throw new IOException("SABnzbd did not return a targeted job listing.");
        }

        if (slots.GetArrayLength() == 0)
        {
            return null;
        }

        var slot = slots[0];
        if (!slot.TryGetProperty("nzo_id", out var id) || id.GetString() != nzoId)
        {
            throw new IOException("SABnzbd returned an unrelated job.");
        }

        return new SabnzbdJobStatus(
            slot.TryGetProperty("status", out var state) ? state.GetString() : null,
            slot.TryGetProperty("storage", out var storage) ? storage.GetString() : null,
            slot.TryGetProperty("name", out var title) ? title.GetString() : null,
            slot.TryGetProperty("category", out var category) ? category.GetString() : null
        );
    }

    public static bool ResultSucceeded(string body) => ParseResultStatus(body) is true;

    internal static bool? ParseResultStatus(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return
                json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("status", out var status)
                && status.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? status.GetBoolean()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<bool?> JobIsLiveAuthoritativeAsync(string nzoId, CancellationToken ct)
    {
        var queue = await ExistsAuthoritativelyAsync("queue", nzoId, ct);
        if (queue == true)
        {
            return true;
        }

        var history = await ExistsAuthoritativelyAsync("history", nzoId, ct);
        return history == true ? true
            : queue == false && history == false ? false
            : null;
    }

    private async Task<bool?> ExistsAuthoritativelyAsync(
        string mode,
        string nzoId,
        CancellationToken ct
    )
    {
        var query =
            $"mode={mode}&nzo_ids={Uri.EscapeDataString(nzoId)}&start=0&limit=0&output=json&apikey={Uri.EscapeDataString(apiKey)}";
        var (status, body) = await SendAsync(HttpMethod.Get, query, null, ct);
        if (status is < HttpStatusCode.OK or >= HttpStatusCode.MultipleChoices)
        {
            return null;
        }

        try
        {
            using var json = JsonDocument.Parse(body);
            if (
                !json.RootElement.TryGetProperty(mode, out var container)
                || !container.TryGetProperty("slots", out var slots)
                || slots.ValueKind != JsonValueKind.Array
            )
            {
                return null;
            }

            if (
                slots
                    .EnumerateArray()
                    .Any(slot =>
                        slot.TryGetProperty("nzo_id", out var id) && id.GetString() == nzoId
                    )
            )
            {
                return true;
            }

            return slots.GetArrayLength() == 0 ? false : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public static IReadOnlyList<string> ParseNzoIds(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            if (
                json.RootElement.TryGetProperty("nzo_ids", out var ids)
                && ids.ValueKind == JsonValueKind.Array
            )
            {
                return ids.EnumerateArray()
                    .Select(id => id.GetString())
                    .Where(id => !string.IsNullOrEmpty(id))
                    .Select(id => id!)
                    .ToList();
            }
        }
        catch (JsonException)
        {
            // Fall through to empty.
        }

        return [];
    }
}

internal sealed record SabnzbdJobStatus(
    string? Status,
    string? Storage,
    string? Title,
    string? Category
);

internal sealed class SabnzbdAuthenticationException : Exception;

/// <summary>Builds a <see cref="SabnzbdApiClient"/> for one request, wiring in its apikey.</summary>
public sealed class SabnzbdApiClientFactory(IHttpClientFactory httpClientFactory)
{
    public SabnzbdApiClient Create(ClientInstanceConfig instance, HttpRequest request)
    {
        var http = httpClientFactory.CreateClient(SabnzbdApiClient.HttpClientName);
        var apiKey = request.Query["apikey"].ToString();
        return new SabnzbdApiClient(http, instance.Upstream, apiKey);
    }
}
