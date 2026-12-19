using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Images;
using DotNet.Testcontainers.Networks;
using Microsoft.Data.Sqlite;
using Proxyarr.IntegrationTests.Support;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Proxyarr.IntegrationTests;

public sealed class SabnzbdStagingImportTests(StagingImportImageFixture image)
    : IClassFixture<StagingImportImageFixture>
{
    private const string Key = "proxyarrstagingfixture00000000001";
    private const string Title = "Proxyarr.Fixture.S01E01.1080p.WEB-DL-TEST";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    [DllImport("libc", EntryPoint = "getegid")]
    private static extern uint GetEffectiveGroupId();

    [Theory]
    [InlineData("one")]
    [InlineData("two")]
    public Task Two_real_Sonarr_instances_move_the_same_download_in_either_order_across_a_proxy_restart(
        string first
    ) => RunWithStorageAsync(first, movie: false);

    [Fact]
    public Task Radarr_normal_import_and_cleanup_smoke() => RunWithStorageAsync("one", movie: true);

    private async Task RunWithStorageAsync(string first, bool movie)
    {
        Assert.SkipWhen(image.SkipReason is not null, image.SkipReason ?? "Docker unavailable");
        var root = Path.Combine(
            OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(),
            "proxyarr-import-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(root);
        var failed = false;
        try
        {
            await RunAsync(root, first, movie);
        }
        catch
        {
            failed = true;
            throw;
        }
        finally
        {
            try
            {
                SqliteConnection.ClearAllPools();
                Directory.Delete(root, true);
            }
            catch (Exception ex) when (failed && ex is IOException or UnauthorizedAccessException)
            {
                TestContext.Current.AddWarning($"Could not clean up {root}: {ex.Message}");
            }
        }
    }

    private async Task RunAsync(string root, string first, bool movie)
    {
        var hostUid = OperatingSystem.IsLinux() ? GetEffectiveUserId() : 0;
        var (uid, gid) = hostUid == 0 ? (1000u, 1000u) : (hostUid, GetEffectiveGroupId());
        var containerUser = $"{uid}:{gid}";
        var title = movie ? "Proxyarr.Fixture.2020.1080p.WEB-DL-TEST" : Title;
        using var sab = WireMockServer.Start();
        await TestcontainersSettings.ExposeHostPortsAsync((ushort)sab.Port);
        await using INetwork network = new NetworkBuilder().Build();
        await network.CreateAsync(Ct);
        foreach (
            var dir in new[]
            {
                "completed/" + title,
                "staging",
                "proxy",
                "one",
                "two",
                "library-one/Proxyarr Fixture",
                "library-two/Proxyarr Fixture",
            }
        )
        {
            Directory.CreateDirectory(root + "/" + dir);
        }

        foreach (
            var dir in Directory
                .EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                .Prepend(root)
        )
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(dir, (UnixFileMode)0x1ff);
            }
        }

        await using (
            var generator = new ContainerBuilder(
                "linuxserver/ffmpeg@sha256:3e1ca03bff209d3a167a00c1eef86d589fe471ebf99e4030baeeb72a5b015ae9"
            )
                .WithBindMount(root, "/data")
                .WithCreateParameterModifier(parameters => parameters.User = containerUser)
                .WithEntrypoint("/bin/sh")
                .WithCommand("-c", "sleep infinity")
                .Build()
        )
        {
            await generator.StartAsync(Ct);
            var generated = await generator.ExecAsync(
                [
                    "ffmpeg",
                    "-hide_banner",
                    "-loglevel",
                    "error",
                    "-y",
                    "-f",
                    "lavfi",
                    "-i",
                    "color=c=blue:s=640x360:r=2:d=180",
                    "-f",
                    "lavfi",
                    "-i",
                    "anullsrc=r=48000:cl=stereo",
                    "-t",
                    "180",
                    "-c:v",
                    "mpeg4",
                    "-c:a",
                    "aac",
                    $"/data/completed/{title}/{title}.mkv",
                ],
                Ct
            );
            Assert.True(generated.ExitCode == 0, generated.Stderr);
        }

        var source = root + $"/completed/{title}/{title}.mkv";
        var originalBytes = await File.ReadAllBytesAsync(source, Ct);
        var sabDeleted = false;
        sab.Given(Request.Create().WithPath("/api"))
            .AtPriority(20)
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("{\"status\":true}"));
        Stub(sab, "version", $$"""{"version":"{{SabnzbdContainerFixture.Version}}"}""");
        Stub(sab, "queue", "{\"queue\":{\"paused\":false,\"slots\":[]}}");
        Stub(sab, "addfile", "{\"status\":true,\"nzo_ids\":[\"fixture-job\"]}");
        Stub(
            sab,
            "get_config",
            "{\"config\":{\"misc\":{\"complete_dir\":\"/sab/completed\",\"history_retention_option\":\"all\"},\"categories\":[{\"name\":\"tv\",\"dir\":\"tv\"}],\"sorters\":[]}}"
        );
        var completed = new JsonObject
        {
            ["history"] = new JsonObject
            {
                ["slots"] = new JsonArray(
                    new JsonObject
                    {
                        ["nzo_id"] = "fixture-job",
                        ["name"] = title,
                        ["category"] = "tv",
                        ["status"] = "Completed",
                        ["storage"] = $"/sab/completed/{title}/{title}.mkv",
                        ["bytes"] = originalBytes.Length,
                        ["downloaded"] = originalBytes.Length,
                        ["completed"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                        ["download_time"] = 1,
                        ["fail_message"] = "",
                        ["stage_log"] = new JsonArray(),
                    }
                ),
            },
        }.ToJsonString();
        Stub(sab, "history", completed);
        sab.Given(Request.Create().WithPath("/api").WithParam("name", "delete"))
            .AtPriority(1)
            .RespondWith(
                Response
                    .Create()
                    .WithCallback(_ =>
                    {
                        sabDeleted = true;
                        return new WireMock.ResponseMessage
                        {
                            StatusCode = 200,
                            BodyData = new WireMock.Util.BodyData
                            {
                                BodyAsString = "{\"status\":true}",
                                DetectedBodyType = WireMock.Types.BodyType.String,
                            },
                        };
                    })
            );
        await File.WriteAllTextAsync(
            root + "/proxy/config.yml",
            $"""
            database: /data/proxy/state.db
            clients:
              sabnzbd:
                upstreams:
                  - name: main
                    url: http://host.testcontainers.internal:{sab.Port}
                    staging:
                      local_root: /data/staging
                      reported_root: /data/staging
                      shared_uid: {uid}
                      source_paths:
                        - from: /sab/completed
                          to: /data/completed
                groups:
                  - name: shared
                    announce_categories: [tv]
                instances:
                  - name: one
                    upstream: main
                    group: shared
                  - name: two
                    upstream: main
                    group: shared
            """,
            Ct
        );
        await using var proxy = new ContainerBuilder(image.Image)
            .WithNetwork(network)
            .WithNetworkAliases("proxyarr")
            .WithBindMount(root, "/data")
            .WithEnvironment("PROXYARR_CONFIG", "/data/proxy/config.yml")
            .WithCreateParameterModifier(parameters => parameters.User = containerUser)
            .WithPortBinding(8484, true)
            .WithWaitStrategy(
                Wait.ForUnixContainer()
                    .UntilHttpRequestIsSucceeded(request =>
                        request.ForPort(8484).ForPath("/healthz")
                    )
            )
            .Build();
        await proxy.StartAsync(Ct);
        using var proxyHttp = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{proxy.GetMappedPublicPort(8484)}"),
        };
        foreach (var instance in new[] { "one", "two" })
        {
            using var nzb = new MultipartFormDataContent
            {
                {
                    new ByteArrayContent(
                        Encoding.UTF8.GetBytes(
                            "<nzb><file><segments><segment bytes=\"1\" number=\"1\">fixture@segment</segment></segments></file></nzb>"
                        )
                    ),
                    "name",
                    "fixture.nzb"
                },
            };
            var response = await proxyHttp.PostAsync(
                $"/sabnzbd/{instance}/api?mode=addfile&cat=tv&apikey={Key}",
                nzb,
                Ct
            );
            response.EnsureSuccessStatusCode();
        }

        await using var one = Arr(root, "one", network, movie, uid, gid);
        await using var two = Arr(root, "two", network, movie, uid, gid);
        try
        {
            await Task.WhenAll(one.StartAsync(Ct), two.StartAsync(Ct));
            await Task.WhenAll(one.StopAsync(Ct), two.StopAsync(Ct));
            SeedArr(root, "one", movie);
            SeedArr(root, "two", movie);
            await Task.WhenAll(one.StartAsync(Ct), two.StartAsync(Ct));
            using var oneHttp = ArrHttp(one, movie);
            using var twoHttp = ArrHttp(two, movie);
            var firstHttp = first == "one" ? oneHttp : twoHttp;
            var secondHttp = first == "one" ? twoHttp : oneHttp;
            var second = first == "one" ? "two" : "one";
            await ImportAsync(firstHttp, movie);
            await PollAsync(
                async () =>
                {
                    await TriggerAsync(firstHttp);
                    var listing = await proxyHttp.GetFromJsonAsync<JsonObject>(
                        $"/sabnzbd/{first}/api?mode=history&apikey={Key}",
                        Ct
                    );
                    return listing!["history"]!["slots"]!.AsArray().Count == 0;
                },
                "First Sonarr did not finish normal Move and local cleanup before the second import"
            );
            Assert.False(sabDeleted);
            Assert.True(File.Exists(source));
            Assert.Single(
                Directory.GetFiles(root + "/library-" + first, "*.mkv", SearchOption.AllDirectories)
            );
            Assert.Empty(
                Directory.GetFiles(
                    root + "/library-" + second,
                    "*.mkv",
                    SearchOption.AllDirectories
                )
            );
            await proxy.StopAsync(Ct);
            await proxy.StartAsync(Ct);
            await ImportAsync(secondHttp, movie);
            await PollAsync(
                async () =>
                {
                    await TriggerAsync(firstHttp);
                    await TriggerAsync(secondHttp);
                    return sabDeleted && !File.Exists(source);
                },
                "Final deletion did not remove the SABnzbd record and completed original"
            );
            foreach (var instance in new[] { "one", "two" })
            {
                var file = Assert.Single(
                    Directory.GetFiles(
                        root + "/library-" + instance,
                        "*.mkv",
                        SearchOption.AllDirectories
                    )
                );
                Assert.Equal(originalBytes, await File.ReadAllBytesAsync(file, Ct));
            }

            Assert.Equal(
                1,
                sab.LogEntries.Count(entry =>
                    entry.RequestMessage!.Query!.TryGetValue("mode", out var modes)
                    && modes.Contains("addfile")
                )
            );
            Assert.Equal(
                1,
                sab.LogEntries.Count(entry => entry.RequestMessage!.Query!.ContainsKey("name"))
            );
        }
        catch (Exception ex)
        {
            var oneLog = await one.GetLogsAsync(ct: Ct);
            var twoLog = await two.GetLogsAsync(ct: Ct);
            var proxyLog = await proxy.GetLogsAsync(ct: Ct);
            throw new InvalidOperationException(
                $"Import fixture failed: {ex.Message}\nSONARR ONE\n{oneLog.Stdout}\nSONARR TWO\n{twoLog.Stdout}\nPROXY\n{proxyLog.Stdout}",
                ex
            );
        }
    }

    private static IContainer Arr(
        string root,
        string instance,
        INetwork network,
        bool movie,
        uint uid,
        uint gid
    )
    {
        ushort port = movie ? (ushort)7878 : (ushort)8989;
        File.WriteAllText(
            root + "/" + instance + "/config.xml",
            $"<Config><ApiKey>{Key}</ApiKey><AuthenticationMethod>External</AuthenticationMethod><AuthenticationRequired>DisabledForLocalAddresses</AuthenticationRequired><BindAddress>*</BindAddress><Port>{port}</Port><LogLevel>Debug</LogLevel><AnalyticsEnabled>False</AnalyticsEnabled></Config>"
        );
        return new ContainerBuilder(
            movie
                ? "linuxserver/radarr:version-6.4.4.10685"
                : "linuxserver/sonarr:version-4.0.20.3014"
        )
            .WithNetwork(network)
            .WithBindMount(root, "/data")
            .WithBindMount(root + "/" + instance, "/config")
            .WithEnvironment("PUID", uid.ToString())
            .WithEnvironment("PGID", gid.ToString())
            .WithPortBinding(port, true)
            .WithWaitStrategy(
                Wait.ForUnixContainer()
                    .UntilHttpRequestIsSucceeded(request => request.ForPort(port).ForPath("/ping"))
            )
            .Build();
    }

    /// <summary>Seeds only offline series/episode metadata; imports still run through normal completed-download monitoring.</summary>
    private static void SeedArr(string root, string instance, bool movie)
    {
        using var db = new SqliteConnection(
            $"Data Source={root}/{instance}/{(movie ? "radarr" : "sonarr")}.db"
        );
        db.Open();
        using var command = db.CreateCommand();
        var settings = new JsonObject
        {
            ["host"] = "proxyarr",
            ["port"] = 8484,
            ["useSsl"] = false,
            ["urlBase"] = "/sabnzbd/" + instance,
            ["apiKey"] = Key,
            [movie ? "movieCategory" : "tvCategory"] = "tv",
            ["recentTvPriority"] = 0,
            ["olderTvPriority"] = 0,
        }.ToJsonString();
        command.CommandText = $$"""
            INSERT INTO Series (Id,TvdbId,TvRageId,TvMazeId,Title,TitleSlug,CleanTitle,SortTitle,Status,Images,Path,Monitored,SeasonFolder,Runtime,SeriesType,UseSceneNumbering,QualityProfileId,OriginalLanguage,Seasons,Tags,Added)
            VALUES (1,999999,0,0,'Proxyarr Fixture','proxyarr-fixture','proxyarrfixture','proxyarrfixture',1,'[]','/data/library-{{instance}}/Proxyarr Fixture',1,1,3,0,0,1,1,'[{"seasonNumber":1,"monitored":true}]','[]','2020-01-01');
            INSERT INTO Episodes (Id,SeriesId,SeasonNumber,EpisodeNumber,Title,EpisodeFileId,Monitored,AirDateUtc,AirDate,UnverifiedSceneNumbering,Runtime,Images)
            VALUES (1,1,1,1,'Fixture Episode',0,1,'2020-01-01','2020-01-01',0,3,'[]');
            INSERT INTO DownloadClients (Id,Enable,Name,Implementation,Settings,ConfigContract,Priority,RemoveCompletedDownloads,RemoveFailedDownloads,Tags)
            VALUES (1,0,'Fixture SAB','Sabnzbd',$settings,'SabnzbdSettings',1,1,1,'[]');
            INSERT OR REPLACE INTO Config (Key,Value) VALUES ('enablecompleteddownloadhandling','True');
            UPDATE ScheduledTasks SET Interval=0;
            """;
        if (movie)
        {
            command.CommandText = $$"""
                INSERT INTO MovieMetadata (Id,TmdbId,Title,SortTitle,CleanTitle,OriginalTitle,CleanOriginalTitle,OriginalLanguage,Status,Runtime,Year,Images,Recommendations)
                VALUES (1,999999,'Proxyarr Fixture','proxyarrfixture','proxyarrfixture','Proxyarr Fixture','proxyarrfixture',1,3,3,2020,'[]','[]');
                INSERT INTO Movies (Id,Path,Monitored,QualityProfileId,Added,Tags,MovieFileId,MinimumAvailability,MovieMetadataId)
                VALUES (1,'/data/library-{{instance}}/Proxyarr Fixture',1,1,'2020-01-01','[]',0,0,1);
                INSERT INTO DownloadClients (Id,Enable,Name,Implementation,Settings,ConfigContract,Priority,RemoveCompletedDownloads,RemoveFailedDownloads,Tags)
                VALUES (1,0,'Fixture SAB','Sabnzbd',$settings,'SabnzbdSettings',1,1,1,'[]');
                INSERT OR REPLACE INTO Config (Key,Value) VALUES ('enablecompleteddownloadhandling','True');
                UPDATE ScheduledTasks SET Interval=0;
                """;
        }

        command.Parameters.AddWithValue("$settings", settings);
        command.ExecuteNonQuery();
    }

    private static HttpClient ArrHttp(IContainer container, bool movie)
    {
        var http = new HttpClient
        {
            BaseAddress = new Uri(
                $"http://127.0.0.1:{container.GetMappedPublicPort(movie ? 7878 : 8989)}/api/v3/"
            ),
        };
        http.DefaultRequestHeaders.Add("X-Api-Key", Key);
        return http;
    }

    private static async Task ImportAsync(HttpClient http, bool movie)
    {
        var client = (await http.GetFromJsonAsync<JsonArray>("downloadclient", Ct))!
            .Single()!
            .AsObject();
        client["enable"] = true;
        var response = await http.PutAsJsonAsync("downloadclient/1?forceSave=true", client, Ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        await PollAsync(
            async () =>
            {
                await TriggerAsync(http);
                var episodes = await http.GetFromJsonAsync<JsonArray>(
                    movie ? "movie" : "episode?seriesId=1",
                    Ct
                );
                return episodes![0]!["hasFile"]!.GetValue<bool>();
            },
            "Sonarr did not import the episode"
        );
        var queue = await http.GetFromJsonAsync<JsonObject>(
            "queue?includeUnknownSeriesItems=true",
            Ct
        );
        Assert.DoesNotContain(
            queue!["records"]!.AsArray(),
            item => item!["trackedDownloadStatus"]?.GetValue<string>() == "warning"
        );
    }

    private static async Task TriggerAsync(HttpClient http)
    {
        var response = await http.PostAsJsonAsync(
            "command",
            new { name = "RefreshMonitoredDownloads" },
            Ct
        );
        response.EnsureSuccessStatusCode();
    }

    private static async Task PollAsync(Func<Task<bool>> check, string failure)
    {
        var deadline = DateTime.UtcNow.AddSeconds(90);
        do
        {
            if (await check())
            {
                return;
            }
            await Task.Delay(1000, Ct);
        } while (DateTime.UtcNow < deadline);
        Assert.Fail(failure);
    }

    private static void Stub(WireMockServer server, string mode, string body) =>
        server
            .Given(Request.Create().WithPath("/api").WithParam("mode", mode))
            .AtPriority(10)
            .RespondWith(
                Response
                    .Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody(body)
            );
}

public sealed class StagingImportImageFixture : IAsyncLifetime
{
    private IFutureDockerImage? _image;
    public string? SkipReason { get; private set; }
    public string Image => _image!.FullName;

    public async ValueTask InitializeAsync()
    {
        SkipReason = DockerProbe.SkipReason;
        if (SkipReason is not null)
        {
            return;
        }
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "Proxyarr.slnx")))
        {
            root =
                root.Parent
                ?? throw new DirectoryNotFoundException("Proxyarr repository root not found.");
        }

        _image = new ImageFromDockerfileBuilder()
            .WithDockerfileDirectory(root.FullName)
            .WithDockerfile("Dockerfile")
            .WithName("proxyarr-staging-import-" + Guid.NewGuid().ToString("N"))
            .Build();
        await _image.CreateAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_image is not null)
        {
            await _image.DisposeAsync();
        }
    }
}
