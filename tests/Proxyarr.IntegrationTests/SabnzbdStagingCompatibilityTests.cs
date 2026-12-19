using System.Text;
using System.Text.Json.Nodes;
using Proxyarr.IntegrationTests.Support;

namespace Proxyarr.IntegrationTests;

public sealed class SabnzbdStagingCompatibilityTests
{
    [Fact]
    public async Task Real_SABnzbd_final_delete_removes_the_history_record_and_the_unlisted_original()
    {
        Assert.SkipWhen(
            DockerProbe.SkipReason is not null,
            DockerProbe.SkipReason ?? "Docker unavailable"
        );
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(
            OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(),
            "proxyarr-sab-delete-" + Guid.NewGuid().ToString("N")
        );
        var release = root + "/source/release";
        Directory.CreateDirectory(release);
        await File.WriteAllTextAsync(release + "/video.mkv", "fixture", ct);
        try
        {
            await using var sab = new SabnzbdContainerFixture { CompletedRoot = root + "/source" };
            await sab.InitializeAsync();
            Assert.Null(sab.SkipReason);
            using var proxy = new ProxyAppFactory(
                $"""
                database: {root}/state.db
                clients:
                  sabnzbd:
                    upstreams:
                      - name: main
                        url: {sab.UpstreamUrl}
                        staging:
                          local_root: {root}/staging
                          reported_root: /reported/staging
                          source_paths:
                            - from: /fixture-completed
                              to: {root}/source
                    groups:
                      - name: shared
                    instances:
                      - name: sonarr
                        upstream: main
                        group: shared
                """
            );
            var key = SabnzbdContainerFixture.ApiKey;
            using var http = proxy.CreateClient();
            using var nzb = new MultipartFormDataContent
            {
                {
                    new ByteArrayContent(
                        Encoding.UTF8.GetBytes(
                            "<nzb xmlns=\"http://www.newzbin.com/DTD/2003/nzb\"><file poster=\"fixture@example.test\" date=\"1\" subject=\"delete-fixture\"><groups><group>alt.binaries.test</group></groups><segments><segment bytes=\"100\" number=\"1\">delete@fixture</segment></segments></file></nzb>"
                        )
                    ),
                    "name",
                    "delete-fixture.nzb"
                },
            };
            using var add = await http.PostAsync(
                $"/sabnzbd/sonarr/api?mode=addfile&priority=-2&output=json&apikey={key}",
                nzb,
                ct
            );
            add.EnsureSuccessStatusCode();
            var id = JsonNode.Parse(await add.Content.ReadAsStringAsync(ct))!["nzo_ids"]![
                0
            ]!.GetValue<string>();
            using var upstream = new HttpClient();
            var queueDelete = await upstream.GetStringAsync(
                $"{sab.UpstreamUrl}/api?mode=queue&name=delete&value={id}&del_files=1&output=json&apikey={key}",
                ct
            );
            Assert.True(JsonNode.Parse(queueDelete)!["status"]!.GetValue<bool>());
            await sab.SeedCompletedHistoryAsync(id, ct);
            var historyUrl =
                $"{sab.UpstreamUrl}/api?mode=history&nzo_ids={id}&output=json&apikey={key}";
            var history = JsonNode.Parse(await upstream.GetStringAsync(historyUrl, ct));
            Assert.Single(history!["history"]!["slots"]!.AsArray());

            using var delete = await http.GetAsync(
                $"/sabnzbd/sonarr/api?mode=queue&name=delete&value={id}&del_files=0&archive=0&apikey={key}",
                ct
            );
            delete.EnsureSuccessStatusCode();
            Assert.False(Directory.Exists(release));
            history = JsonNode.Parse(await upstream.GetStringAsync(historyUrl, ct));
            Assert.Empty(history!["history"]!["slots"]!.AsArray());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData("5.0.4")]
    [InlineData("5.1.3")]
    [InlineData(SabnzbdContainerFixture.Version)]
    public async Task Real_SABnzbd_root_discovery_and_paused_queue_are_safe_in_staged_mode(
        string version
    )
    {
        Assert.SkipWhen(
            DockerProbe.SkipReason is not null,
            DockerProbe.SkipReason ?? "Docker unavailable"
        );
        var ct = TestContext.Current.CancellationToken;
        await using var sab = new SabnzbdContainerFixture
        {
            ContainerImage = "linuxserver/sabnzbd:" + version,
        };
        await sab.InitializeAsync();
        Assert.Null(sab.SkipReason);
        var root = Path.Combine(
            OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(),
            "proxyarr-sab-compat-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(root + "/source");
        try
        {
            using var proxy = new ProxyAppFactory(
                $"""
                database: {root}/state.db
                clients:
                  sabnzbd:
                    upstreams:
                      - name: main
                        url: {sab.UpstreamUrl}
                        staging:
                          local_root: {root}/staging
                          reported_root: /reported/staging
                          source_paths:
                            - from: /downloads
                              to: {root}/source
                    groups:
                      - name: shared
                        announce_categories: [tv]
                    instances:
                      - name: sonarr
                        upstream: main
                        group: shared
                """
            );
            using var http = proxy.CreateClient();
            async Task<JsonNode> Get(string mode) =>
                JsonNode.Parse(
                    await http.GetStringAsync(
                        $"/sabnzbd/sonarr/api?mode={mode}&output=json&apikey={SabnzbdContainerFixture.ApiKey}",
                        ct
                    )
                )!;
            var actual = await Get("version");
            Assert.StartsWith(version, actual["version"]!.GetValue<string>());
            var config = await Get("get_config");
            var reported = config["config"]!["misc"]!["complete_dir"]!.GetValue<string>();
            Assert.StartsWith("/reported/staging/", reported);
            Assert.All(
                config["config"]!["categories"]!.AsArray(),
                category => Assert.Equal(reported, category!["dir"]!.GetValue<string>())
            );
            var status = await Get("fullstatus");
            Assert.Equal(reported, status["status"]!["complete_dir"]!.GetValue<string>());
            using var nzb = new MultipartFormDataContent
            {
                {
                    new ByteArrayContent(
                        Encoding.UTF8.GetBytes(
                            "<?xml version=\"1.0\"?><nzb xmlns=\"http://www.newzbin.com/DTD/2003/nzb\"><file poster=\"fixture@example.test\" date=\"1\" subject=\"compat\"><groups><group>alt.binaries.test</group></groups><segments><segment bytes=\"100\" number=\"1\">compat@fixture</segment></segments></file></nzb>"
                        )
                    ),
                    "name",
                    "compat.nzb"
                },
            };
            var response = await http.PostAsync(
                $"/sabnzbd/sonarr/api?mode=addfile&cat=tv&priority=-2&output=json&apikey={SabnzbdContainerFixture.ApiKey}",
                nzb,
                ct
            );
            response.EnsureSuccessStatusCode();
            var queue = await Get("queue");
            Assert.Single(queue["queue"]!["slots"]!.AsArray());
            Assert.Equal("", queue["queue"]!["slots"]![0]!["storage"]!.GetValue<string>());
            Assert.Equal("tv", queue["queue"]!["slots"]![0]!["cat"]!.GetValue<string>());
            var history = await Get("history");
            Assert.Empty(history["history"]!["slots"]!.AsArray());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }
}
