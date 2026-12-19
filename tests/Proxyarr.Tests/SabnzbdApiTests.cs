using System.Net;
using System.Text.Json;
using Proxyarr.Tests.Support;
using Proxyarr.TestSupport;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Proxyarr.Tests;

/// <summary>
/// Exercises the SABnzbd API allow-list and request forwarding behind mandatory staging.
/// </summary>
public sealed class SabnzbdApiTests : IDisposable
{
    private readonly WireMockServer _upstream;
    private readonly SabnzbdTestStorage _storage = new();
    private readonly ProxyAppFactory _factory;
    private readonly HttpClient _client;

    public SabnzbdApiTests()
    {
        _upstream = WireMockServer.Start();
        _factory = new ProxyAppFactory(
            $"""
            database: {_storage.Database}
            clients:
              sabnzbd:
                upstreams:
                  - name: main
                    url: {_upstream.Url}
                    staging:
                      local_root: {_storage.Staging}
                      reported_root: /reported/sab
                      source_paths:
                        - from: /downloads/complete
                          to: {_storage.Source}
                groups:
                  - name: main
                    category: shared
                instances:
                  - name: sab
                    upstream: main
                    group: main
            """
        );
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false, HandleCookies = false });
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        _storage.Dispose();
        _upstream.Stop();
        _upstream.Dispose();
    }

    [Theory]
    [InlineData("version", "version", "\"5.2.0\"")]
    [InlineData("get_config", "config", "{\"misc\":{}}")]
    [InlineData("fullstatus", "status", "{}")]
    [InlineData("queue", "queue", "{\"slots\":[]}")]
    [InlineData("history", "history", "{\"slots\":[]}")]
    public async Task Read_modes_are_forwarded(string mode, string property, string payload)
    {
        _upstream
            .Given(Request.Create().WithPath("/api").UsingGet())
            .RespondWith(
                Response.Create().WithStatusCode(200).WithBody($$"""{"{{property}}":{{payload}}}""")
            );

        var response = await _client.GetAsync(
            $"/sabnzbd/sab/api?mode={mode}&apikey=secret-key&output=json",
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)
        );
        Assert.True(json.RootElement.TryGetProperty(property, out _));

        var received = Assert.Single(_upstream.LogEntries)!;
        Assert.Equal("/api", received.RequestMessage!.Path);
        Assert.Equal(mode, received.RequestMessage!.Query!["mode"].Single());
        Assert.Equal("secret-key", received.RequestMessage!.Query!["apikey"].Single());
        Assert.Equal("json", received.RequestMessage!.Query!["output"].Single());
    }

    [Fact]
    public async Task Addfile_uploads_are_forwarded_intact()
    {
        _upstream
            .Given(Request.Create().WithPath("/api").UsingPost())
            .RespondWith(
                Response
                    .Create()
                    .WithStatusCode(200)
                    .WithBody("""{"status": true, "nzo_ids": ["SABnzbd_nzo_abc123"]}""")
            );

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("<nzb>fake-nzb-content</nzb>"), "name", "movie.nzb");

        var response = await _client.PostAsync(
            "/sabnzbd/sab/api?mode=addfile&cat=movies&priority=-100&apikey=secret-key&output=json",
            form,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(
            "SABnzbd_nzo_abc123",
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)
        );

        var received = Assert.Single(_upstream.LogEntries)!;
        Assert.Equal("addfile", received.RequestMessage!.Query!["mode"].Single());
        Assert.Equal("shared", received.RequestMessage!.Query!["cat"].Single());
        Assert.Equal("-100", received.RequestMessage!.Query!["priority"].Single());
        var body = received.RequestMessage!.Body!;
        Assert.Contains("movie.nzb", body);
        Assert.Contains("<nzb>fake-nzb-content</nzb>", body);
    }

    [Theory]
    [InlineData("queue&name=delete&del_files=1", HttpStatusCode.OK)]
    [InlineData("history&name=delete&del_files=1", HttpStatusCode.OK)]
    [InlineData("retry", HttpStatusCode.BadRequest)]
    public async Task Unowned_lifecycle_requests_are_not_forwarded(
        string operation,
        HttpStatusCode expected
    )
    {
        using var response = await _client.GetAsync(
            $"/sabnzbd/sab/api?mode={operation}&value=unowned&apikey=k&output=json",
            TestContext.Current.CancellationToken
        );

        Assert.Equal(expected, response.StatusCode);
        Assert.Empty(_upstream.LogEntries);
    }

    [Theory]
    [InlineData("shutdown")] // destructive admin mode
    [InlineData("set_config")] // config mutation
    [InlineData("restart")]
    [InlineData("addurl")] // real mode, but not used by Radarr
    public async Task Modes_outside_the_allow_list_are_rejected_without_forwarding(string mode)
    {
        var response = await _client.GetAsync(
            $"/sabnzbd/sab/api?mode={mode}&apikey=secret-key",
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_upstream.LogEntries);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var json = JsonDocument.Parse(body);
        Assert.False(json.RootElement.GetProperty("status").GetBoolean());
        Assert.Contains(mode, json.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Missing_mode_is_rejected_without_forwarding()
    {
        var response = await _client.GetAsync(
            "/sabnzbd/sab/api?apikey=secret-key",
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_upstream.LogEntries);
    }

    [Fact]
    public async Task Paths_other_than_api_are_not_forwarded()
    {
        var response = await _client.GetAsync(
            "/sabnzbd/sab/sabnzbd/config/general/",
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(_upstream.LogEntries);
    }
}
