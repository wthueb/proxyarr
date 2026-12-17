using System.Text.Json;
using Proxyarr.Tests.Support;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Proxyarr.Tests;

public sealed class PathMappingProxyTests : IDisposable
{
    private readonly WireMockServer _upstream = WireMockServer.Start();
    private readonly ProxyAppFactory _factory;
    private readonly HttpClient _client;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public PathMappingProxyTests()
    {
        _factory = new ProxyAppFactory(
            $"""
            clients:
              qbittorrent:
                upstreams:
                  - name: main
                    url: {_upstream.Url}
                    path_mappings:
                      - from: /downloads/special
                        to: /proxyarr/qbit-special
                      - from: /downloads
                        to: /proxyarr/qbit
                instances:
                  - name: mapped
                    upstream: main
            """
        );
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false, HandleCookies = false });
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        _upstream.Stop();
        _upstream.Dispose();
    }

    [Fact]
    public async Task Qbittorrent_rewrites_every_path_field_consumed_by_arr()
    {
        Stub("/api/v2/app/preferences", """{"save_path":"/downloads"}""");
        Stub(
            "/api/v2/torrents/info",
            """[{"content_path":"/downloads/special/Movie","root_path":"/downloads/special/Movie","save_path":"/downloads","name":"Movie"},{"content_path":"/downloads-other/Keep","root_path":"/downloads-other/Keep","save_path":"/downloads-other"}]"""
        );
        Stub("/api/v2/torrents/properties", """{"save_path":"/downloads/Movie"}""");
        Stub(
            "/api/v2/torrents/categories",
            """{"movies":{"name":"movies","savePath":"/downloads/movies"}}"""
        );

        using var preferences = await GetJson("/qbittorrent/mapped/api/v2/app/preferences");
        Assert.Equal(
            "/proxyarr/qbit",
            preferences.RootElement.GetProperty("save_path").GetString()
        );

        using var info = await GetJson("/qbittorrent/mapped/api/v2/torrents/info");
        var torrents = info.RootElement.EnumerateArray().ToList();
        Assert.Equal(
            "/proxyarr/qbit-special/Movie",
            torrents[0].GetProperty("content_path").GetString()
        );
        Assert.Equal(
            "/proxyarr/qbit-special/Movie",
            torrents[0].GetProperty("root_path").GetString()
        );
        Assert.Equal("/proxyarr/qbit", torrents[0].GetProperty("save_path").GetString());
        Assert.Equal("/downloads-other/Keep", torrents[1].GetProperty("content_path").GetString());
        Assert.Equal("/downloads-other/Keep", torrents[1].GetProperty("root_path").GetString());

        using var properties = await GetJson(
            "/qbittorrent/mapped/api/v2/torrents/properties?hash=abc"
        );
        Assert.Equal(
            "/proxyarr/qbit/Movie",
            properties.RootElement.GetProperty("save_path").GetString()
        );

        using var categories = await GetJson("/qbittorrent/mapped/api/v2/torrents/categories");
        Assert.Equal(
            "/proxyarr/qbit/movies",
            categories.RootElement.GetProperty("movies").GetProperty("savePath").GetString()
        );
    }

    [Theory]
    [InlineData("{}", "{}")]
    [InlineData("{\"root_path\":null}", "{\"root_path\":null}")]
    [InlineData("{\"root_path\":\"\"}", "{\"root_path\":\"\"}")]
    [InlineData("{\"root_path\":\"/downloads/Movie\"}", "{\"root_path\":\"/proxyarr/qbit/Movie\"}")]
    public async Task Qbittorrent_handles_root_path_without_other_path_fields(
        string torrent,
        string expected
    )
    {
        Stub("/api/v2/torrents/info", $"[{torrent}]");

        using var info = await GetJson("/qbittorrent/mapped/api/v2/torrents/info");

        Assert.Equal(expected, info.RootElement.EnumerateArray().Single().GetRawText());
    }

    [Fact]
    public async Task Rewritten_requests_disable_upstream_compression()
    {
        Stub("/api/v2/torrents/info", "[]");
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/qbittorrent/mapped/api/v2/torrents/info"
        );
        request.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");

        await _client.SendAsync(request, Ct);

        var received = _upstream.LogEntries.Last().RequestMessage!;
        Assert.False(received.Headers!.ContainsKey("Accept-Encoding"));
    }

    private async Task<JsonDocument> GetJson(string path)
    {
        var json = await _client.GetStringAsync(path, Ct);
        return JsonDocument.Parse(json);
    }

    private void Stub(string path, string body) =>
        _upstream
            .Given(Request.Create().WithPath(path).UsingGet())
            .RespondWith(
                Response
                    .Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody(body)
            );
}
