using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Proxyarr.Clients.Sabnzbd;
using Proxyarr.Dedupe.Db;
using Proxyarr.Tests.Support;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Proxyarr.Tests;

public sealed class SabnzbdStagingTests : IDisposable
{
    private readonly string _root = Path.Combine(
        OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(),
        "proxyarr-staging-" + Guid.NewGuid().ToString("N")
    );
    private readonly WireMockServer _upstream = WireMockServer.Start();
    private ProxyAppFactory _factory = null!;
    private HttpClient _http = null!;
    private string Source => Path.Combine(_root, "completed");
    private string Staging => Path.Combine(_root, "staging");
    private string Release => Path.Combine(Source, "Release α");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private string _storage = "/downloads/completed/Release α";
    private string _title = "Unrelated job title";
    private string _upstreamCategory = "tv";
    private IStagingFileSystem? _filesystem;

    public SabnzbdStagingTests()
    {
        CreateOriginal();
        Stub("addfile", "{\"status\":true,\"nzo_ids\":[\"nzo-1\"]}", post: true);
        Stub("queue", "{\"queue\":{\"complete_dir\":\"/downloads/completed\",\"slots\":[]}}");
        History();
        Stub(
            "get_config",
            "{\"config\":{\"misc\":{\"complete_dir\":\"/downloads/completed\"},\"categories\":[{\"name\":\"tv\",\"dir\":\"../../outside\"}]}}"
        );
        Stub("fullstatus", "{\"status\":{\"completedir\":\"/downloads/completed\"}}");
        DeleteStub(true);
        Start();
    }

    private string Yaml =>
        $"""
            database: {_root}/state.db
            clients:
              sabnzbd:
                upstreams:
                  - name: main
                    url: {_upstream.Url}
                    path_mappings:
                      - from: /reported
                        to: /must-not-rewrite
                    staging:
                      local_root: {Staging}
                      reported_root: /reported/staging
                      source_paths:
                        - from: /downloads/completed
                          to: {Source}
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
            """;

    [Theory]
    [InlineData("one", false, false)]
    [InlineData("two", true, false)]
    [InlineData("one", true, true)]
    [InlineData("two", false, true)]
    public async Task Independent_links_survive_normal_move_cleanup_late_poll_and_restart(
        string first,
        bool fileStorage,
        bool restart
    )
    {
        if (fileStorage)
        {
            _storage += "/Release α.mkv";
            History();
        }

        await Add("one");
        await Add("two");
        var second = first == "one" ? "two" : "one";
        var firstPath = await Storage(first);
        var firstFile = fileStorage ? firstPath : Path.Combine(firstPath, "Release α.mkv");
        var library1 = Path.Combine(_root, "library-1.mkv");
        File.Move(firstFile, library1);
        Directory.Delete(
            fileStorage ? Path.GetDirectoryName(firstPath)! : firstPath,
            recursive: true
        );
        await Delete(first);
        Assert.Equal(0, DeleteRequests);
        Assert.True(File.Exists(Path.Combine(Release, "Release α.mkv")));
        if (restart)
        {
            Restart();
        }

        var secondPath = await Storage(second);
        Assert.NotEqual(firstPath, secondPath);
        var secondFile = fileStorage ? secondPath : Path.Combine(secondPath, "Release α.mkv");
        Assert.Equal("video", await File.ReadAllTextAsync(secondFile, Ct));
        Assert.Equal(
            "subtitle",
            await File.ReadAllTextAsync(
                Path.Combine(
                    fileStorage ? Path.GetDirectoryName(secondPath)! : secondPath,
                    "Subs/English.srt"
                ),
                Ct
            )
        );
        await File.WriteAllTextAsync(Path.Combine(Release, "Release α.mkv"), "same inode", Ct);
        Assert.Equal("same inode", await File.ReadAllTextAsync(library1, Ct));
        Assert.Equal("same inode", await File.ReadAllTextAsync(secondFile, Ct));
        var library2 = Path.Combine(_root, "library-2.mkv");
        File.Move(secondFile, library2);
        await Delete(second);
        await Delete(second);
        Assert.Equal(1, DeleteRequests);
        Assert.False(File.Exists(Path.Combine(Release, "Release α.mkv")));
        Assert.Equal(fileStorage, File.Exists(Path.Combine(Release, "Subs", "English.srt")));
        Assert.True(File.Exists(library1));
        Assert.True(File.Exists(library2));
        Assert.Equal(1, Requests("addfile"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Consumed_storage_reports_an_empty_directory_without_restaging_or_releasing_the_claim(
        bool fileStorage,
        bool restart
    )
    {
        if (fileStorage)
        {
            _storage += "/Release α.mkv";
        }

        History();
        await Add("one");
        await Add("two");
        var first = await Storage("one");
        var second = await Storage("two");
        var firstFile = fileStorage ? first : Path.Combine(first, "Release α.mkv");
        var libraryFile = Path.Combine(_root, "imported.mkv");
        File.Move(firstFile, libraryFile);
        if (!fileStorage)
        {
            Directory.Delete(first, recursive: true);
        }

        if (restart)
        {
            Restart();
        }

        for (var poll = 0; poll < 2; poll++)
        {
            var history = await Json("one", "history");
            var item = Assert.Single(history["history"]!["slots"]!.AsArray())!;
            Assert.Equal("nzo-1", item["nzo_id"]!.GetValue<string>());
            Assert.Equal("Completed", item["status"]!.GetValue<string>());
            Assert.EndsWith(
                "/main/shared/one/.proxyarr-unavailable",
                item["storage"]!.GetValue<string>()
            );
            Assert.Null(item["path"]);
        }

        var unavailable = await Storage("one");
        Assert.Empty(Directory.GetFileSystemEntries(unavailable));
        Assert.False(Path.Exists(first));
        Assert.Equal(second, await Storage("two"));
        Assert.True(File.Exists(fileStorage ? second : Path.Combine(second, "Release α.mkv")));
        var original = Path.Combine(Release, "Release α.mkv");
        Assert.True(File.Exists(original));
        Assert.Equal(0, DeleteRequests);
        await Delete("one");
        Assert.True(File.Exists(original));
        await Delete("two");
        Assert.False(File.Exists(original));
        Assert.Equal("video", await File.ReadAllTextAsync(libraryFile, Ct));
        Assert.Equal(1, DeleteRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Consumed_storage_never_reports_a_nonempty_or_symlink_fallback(bool symlink)
    {
        await Add("one");
        var staged = await Storage("one");
        Directory.Delete(staged, recursive: true);
        var unavailable = await Storage("one");
        if (symlink)
        {
            Directory.Delete(unavailable);
            Directory.CreateSymbolicLink(unavailable, Release);
        }
        else
        {
            await File.WriteAllTextAsync(Path.Combine(unavailable, "unrelated.mkv"), "keep", Ct);
        }

        using var response = await _http.GetAsync(
            "/sabnzbd/one/api?mode=history&apikey=test-key",
            Ct
        );
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.DoesNotContain(
            ".proxyarr-unavailable",
            await response.Content.ReadAsStringAsync(Ct)
        );
        Assert.True(File.Exists(Path.Combine(Release, "Release α.mkv")));
        Assert.False(Directory.Exists(staged));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ready_storage_does_not_follow_replaced_paths(bool replaceParent)
    {
        _storage += "/Release α.mkv";
        History();
        await Add("one");
        var staged = await Storage("one");
        var original = Path.Combine(Release, "Release α.mkv");
        if (replaceParent)
        {
            var wrapper = Path.GetDirectoryName(staged)!;
            Directory.Delete(wrapper, recursive: true);
            Directory.CreateSymbolicLink(wrapper, Release);
        }
        else
        {
            File.Delete(staged);
            File.CreateSymbolicLink(staged, original);
        }

        using var response = await _http.GetAsync(
            "/sabnzbd/one/api?mode=history&apikey=test-key",
            Ct
        );
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.DoesNotContain("/downloads", await response.Content.ReadAsStringAsync(Ct));
        Assert.True(File.Exists(original));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task File_history_storage_prunes_only_the_empty_named_release_folder(
        bool otherFiles,
        bool restartBeforeDelete
    )
    {
        Directory.Delete(Path.Combine(Release, "Subs"), recursive: true);
        var sourceFile = Path.Combine(Release, "Different file name.mkv");
        File.Move(Path.Combine(Release, "Release α.mkv"), sourceFile);
        _storage += "/Different file name.mkv";
        _title = "Release α";
        History();
        await Add("one");
        await Add("two");
        var libraryFile = Path.Combine(_root, "library.mkv");
        File.Move(await Storage("one"), libraryFile);
        await Delete("one");
        Assert.True(File.Exists(sourceFile));

        var extra = Path.Combine(Release, "untracked.txt");
        if (otherFiles)
        {
            await File.WriteAllTextAsync(extra, "keep", Ct);
        }
        if (restartBeforeDelete)
        {
            Restart();
            File.Delete(sourceFile);
        }

        await Delete("two");
        Assert.False(File.Exists(sourceFile));
        Assert.Equal(otherFiles, Directory.Exists(Release));
        Assert.Equal(otherFiles, File.Exists(extra));
        Assert.True(Directory.Exists(Source));
        Assert.Equal("video", await File.ReadAllTextAsync(libraryFile, Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Corrected_history_name_identifies_the_recorded_release_directory(
        bool listAgain
    )
    {
        Directory.Delete(Path.Combine(Release, "Subs"), recursive: true);
        _storage += "/Release α.mkv";
        _title = "release α";
        History();
        await Add("one");
        var staged = await Storage("one");
        _title = "Release α";
        History();
        if (listAgain)
        {
            Assert.Equal(staged, await Storage("one"));
        }

        await Delete("one");
        Assert.False(Directory.Exists(Release));
        Assert.True(Directory.Exists(Source));
    }

    [Fact]
    public async Task Corrected_history_name_does_not_replace_the_recorded_payload_identity()
    {
        Directory.Delete(Path.Combine(Release, "Subs"), recursive: true);
        var sourceFile = Path.Combine(Release, "Release α.mkv");
        _storage += "/Release α.mkv";
        History();
        await Add("one");
        var staged = await Storage("one");
        File.Delete(sourceFile);
        await File.WriteAllTextAsync(sourceFile, "replacement", Ct);
        _title = "Release α";
        History();
        Assert.Equal(staged, await Storage("one"));

        using var response = await _http.GetAsync(
            "/sabnzbd/one/api?mode=history&name=delete&value=nzo-1&del_files=1&apikey=test-key",
            Ct
        );
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("replacement", await File.ReadAllTextAsync(sourceFile, Ct));
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("restart")]
    [InlineData("background")]
    public async Task A_temporarily_nonempty_release_directory_is_pruned_after_delete_is_acknowledged(
        string retry
    )
    {
        Directory.Delete(Path.Combine(Release, "Subs"), recursive: true);
        _storage += "/Release α.mkv";
        _title = "Release α";
        History();
        await Add("one");
        await Storage("one");
        var extra = Path.Combine(Release, ".temporary");
        await File.WriteAllTextAsync(extra, "keep", Ct);
        await Delete("one");
        Assert.Equal("keep", await File.ReadAllTextAsync(extra, Ct));
        Assert.False(File.Exists(Path.Combine(Release, "Release α.mkv")));
        await using (var db = await Db())
        {
            var job = await db.Jobs.SingleAsync(Ct);
            Assert.True(job.DeleteAcknowledged);
            Assert.NotEqual("[]", job.CompletedOriginals);
        }

        File.Delete(extra);
        switch (retry)
        {
            case "delete":
                await Delete("one");
                break;
            case "restart":
                Restart();
                break;
            case "background":
                Stub("queue", "unavailable", status: 502);
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    while (Directory.Exists(Release))
                    {
                        await Task.Delay(50, timeout.Token);
                    }
                }
                break;
        }

        Assert.False(Directory.Exists(Release));
        Assert.True(Directory.Exists(Source));
        Assert.Equal(1, DeleteRequests);
    }

    [Fact]
    public async Task A_pending_parent_prune_does_not_remove_a_replacement_directory()
    {
        _storage += "/Release α.mkv";
        _title = "Release α";
        History();
        await Add("one");
        await Storage("one");
        await Delete("one");
        Directory.Move(Release, Path.Combine(Source, "previous-release"));
        Directory.CreateDirectory(Release);

        await Delete("one");
        Assert.Empty(Directory.GetFileSystemEntries(Release));
        await using var db = await Db();
        Assert.Equal("[]", (await db.Jobs.SingleAsync(Ct)).CompletedOriginals);
    }

    [Fact]
    public async Task An_expired_parent_prune_is_discarded_without_removing_the_directory()
    {
        _storage += "/Release α.mkv";
        _title = "Release α";
        History();
        await Add("one");
        await Storage("one");
        await Delete("one");
        await using (var db = await Db())
        {
            var job = await db.Jobs.SingleAsync(Ct);
            var originals = JsonNode.Parse(job.CompletedOriginals!)!.AsArray();
            Assert.Single(originals)!["PruneUntil"] = DateTimeOffset.UtcNow.AddMinutes(-1);
            job.CompletedOriginals = originals.ToJsonString();
            await db.SaveChangesAsync(Ct);
        }

        Directory.Delete(Path.Combine(Release, "Subs"), recursive: true);
        await Delete("one");
        Assert.Empty(Directory.GetFileSystemEntries(Release));
        await using var read = await Db();
        Assert.Equal("[]", (await read.Jobs.SingleAsync(Ct)).CompletedOriginals);
    }

    [Fact]
    public async Task A_pending_parent_prune_does_not_block_a_regrab()
    {
        _storage += "/Release α.mkv";
        _title = "Release α";
        History();
        await Add("one");
        await Storage("one");
        await Delete("one");
        await Add("two");
        Assert.Equal(2, Requests("addfile"));
        Assert.Equal(1, DeleteRequests);
        await using var db = await Db();
        var job = await db.Jobs.SingleAsync(Ct);
        Assert.Null(job.CompletedOriginals);
        Assert.False(job.DeleteAcknowledged);
    }

    [Fact]
    public async Task Final_delete_can_identify_an_empty_release_folder_without_a_prior_listing()
    {
        Directory.Delete(Path.Combine(Release, "Subs"), recursive: true);
        _storage += "/Release α.mkv";
        _title = "Release α";
        History();
        await Add("one");
        await Delete("one");
        Assert.False(Directory.Exists(Release));
        Assert.True(Directory.Exists(Source));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task File_history_storage_does_not_prune_a_matching_category_or_source_root(
        bool sourceRoot
    )
    {
        var parent = sourceRoot ? Source : Release;
        var original = Path.Combine(parent, "direct-file.mkv");
        await File.WriteAllTextAsync(original, "video", Ct);
        Directory.Delete(sourceRoot ? Release : Path.Combine(Release, "Subs"), recursive: true);
        if (!sourceRoot)
        {
            File.Delete(Path.Combine(Release, "Release α.mkv"));
            _upstreamCategory = "Release α";
        }

        _title = Path.GetFileName(parent);
        _storage = sourceRoot
            ? "/downloads/completed/direct-file.mkv"
            : _storage + "/direct-file.mkv";
        History();
        await Add("one");
        Assert.EndsWith("/direct-file.mkv", await Storage("one"));
        await Delete("one");
        Assert.Empty(Directory.GetFileSystemEntries(parent));
    }

    [Fact]
    public async Task Published_views_are_not_rebuilt_after_partial_consumption_concurrent_polls_or_restart()
    {
        await Add("one");
        var first = await Storage("one");
        File.Delete(Path.Combine(first, "Release α.mkv"));
        var paths = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Storage("one")));
        Assert.All(paths, path => Assert.Equal(first, path));
        Assert.False(File.Exists(Path.Combine(first, "Release α.mkv")));
        Restart();
        Assert.Equal(first, await Storage("one"));
        Assert.False(File.Exists(Path.Combine(first, "Release α.mkv")));
        Directory.Delete(first, true);
        var unavailable = await Storage("one");
        Assert.Empty(Directory.GetFileSystemEntries(unavailable));
        await Add("one");
        Assert.Equal(unavailable, await Storage("one"));
        Assert.False(Directory.Exists(first));
    }

    [Fact]
    public async Task Released_regrab_gets_a_new_attempt_but_ordinary_duplicate_grabs_reuse_the_view()
    {
        await Add("one");
        await Add("two");
        var original = await Storage("one");
        await Add("one");
        Assert.Equal(original, await Storage("one"));
        await Delete("one");
        await Add("one");
        var next = await Storage("one");
        Assert.NotEqual(original, next);
        Assert.True(File.Exists(Path.Combine(next, "Release α.mkv")));
        Assert.Equal(1, Requests("addfile"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_failure_is_durable_retried_with_current_credentials_and_preserves_parameters(
        bool httpFailure
    )
    {
        await Add("one");
        await Storage("one");
        DeleteStub(false, httpFailure ? 502 : 200);
        var failed = await _http.GetAsync(
            "/sabnzbd/one/api?mode=history&name=delete&value=nzo-1&del_files=0&archive=1&apikey=secret-old",
            Ct
        );
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Empty((await Json("one", "history"))["history"]!["slots"]!.AsArray());
        Restart();
        await using (var db = await Db())
        {
            var job = await db.Jobs.SingleAsync(Ct);
            Assert.Contains("\"del_files\":\"0\"", job.DeleteParameters!);
            Assert.True(File.Exists(Path.Combine(Release, "Release α.mkv")));
            Assert.DoesNotContain("secret", job.DeleteParameters!);
            Assert.False(job.DeleteAcknowledged);
        }

        DeleteStub(true);
        await Delete("one");
        var request = _upstream
            .LogEntries.Last(entry => entry.RequestMessage!.Query!.ContainsKey("name"))
            .RequestMessage!;
        Assert.Equal("1", request.Query!["del_files"].Single());
        Assert.Equal("1", request.Query!["archive"].Single());
        Assert.Equal("test-key", request.Query!["apikey"].Single());
        Assert.False(Directory.Exists(Release));
        await Delete("one");
        Assert.Equal(2, DeleteRequests);
    }

    [Fact]
    public async Task Failed_jobs_preserve_the_callers_incomplete_file_deletion_setting()
    {
        await Add("one");
        History("Failed");
        using var response = await _http.GetAsync(
            "/sabnzbd/one/api?mode=history&name=delete&value=nzo-1&del_files=0&apikey=test-key",
            Ct
        );
        response.EnsureSuccessStatusCode();
        var delete = _upstream.LogEntries.Last(entry =>
            entry.RequestMessage!.Query!.ContainsKey("name")
        );
        Assert.Equal("0", delete.RequestMessage!.Query!["del_files"].Single());
        Assert.True(Directory.Exists(Release));
    }

    [Theory]
    [InlineData("Extracting")]
    [InlineData("Moving")]
    public async Task Final_delete_defers_during_postprocessing_and_keeps_the_claim(string status)
    {
        await Add("one");
        await Add("two");
        var completedStorage = _storage;
        _storage = "";
        History(status);

        await Delete("one");
        Assert.Empty((await Json("one", "history"))["history"]!["slots"]!.AsArray());
        using var response = await _http.GetAsync(
            "/sabnzbd/two/api?mode=history&name=delete&value=nzo-1&apikey=test-key",
            Ct
        );
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(0, DeleteRequests);
        var slot = Assert.Single((await Json("two", "history"))["history"]!["slots"]!.AsArray());
        Assert.Equal(status, slot!["status"]!.GetValue<string>());
        await using (var db = await Db())
        {
            Assert.Null((await db.Jobs.SingleAsync(Ct)).DeleteParameters);
            Assert.Null(
                (await db.Claims.SingleAsync(claim => claim.Instance == "two", Ct)).ReleasedAt
            );
        }

        _storage = completedStorage;
        History();
        await Delete("two");
        Assert.Equal(1, DeleteRequests);
        Assert.False(Directory.Exists(Release));
    }

    [Theory]
    [InlineData("")]
    [InlineData("wrong-key")]
    public async Task Delete_requires_upstream_authentication_before_releasing_any_claim(string key)
    {
        await Add("one");
        await Add("two");
        var first = await Storage("one");
        _upstream
            .Given(
                Request
                    .Create()
                    .WithPath("/api")
                    .WithParam("mode", "queue")
                    .WithParam("apikey", "wrong-key")
            )
            .AtPriority(0)
            .RespondWith(Response.Create().WithStatusCode(401).WithBody("{\"status\":false}"));
        var response = await _http.GetAsync(
            $"/sabnzbd/one/api?mode=history&name=delete&value=nzo-1&apikey={key}",
            Ct
        );
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(first, await Storage("one"));
        Assert.True(Directory.Exists(first));
        Assert.Equal(0, DeleteRequests);
        await using var db = await Db();
        Assert.Equal(2, await db.Claims.CountAsync(claim => claim.ReleasedAt == null, Ct));
    }

    [Fact]
    public async Task Pending_queue_delete_rechecks_history_and_removes_an_unlisted_completion()
    {
        await Add("one");
        Stub(
            "queue",
            "{\"queue\":{\"slots\":[{\"nzo_id\":\"nzo-1\",\"status\":\"Downloading\"}]}}"
        );
        _upstream
            .Given(
                Request
                    .Create()
                    .WithPath("/api")
                    .WithParam("mode", "queue")
                    .WithParam("name", "delete")
            )
            .AtPriority(0)
            .RespondWith(Response.Create().WithBody("{\"status\":false,\"nzo_ids\":[]}"));
        var first = await _http.GetAsync(
            "/sabnzbd/one/api?mode=queue&name=delete&value=nzo-1&apikey=test-key",
            Ct
        );
        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.True(Directory.Exists(Release));
        Stub("queue", "{\"queue\":{\"slots\":[]}}");
        Restart();
        await Delete("one");
        Assert.False(Directory.Exists(Release));
        Assert.Equal(2, DeleteRequests);
        Assert.Equal(
            "history",
            _upstream
                .LogEntries.Last(entry => entry.RequestMessage!.Query!.ContainsKey("name"))
                .RequestMessage!.Query!["mode"]
                .Single()
        );
        await using var db = await Db();
        Assert.Empty(await db.StagingViews.ToListAsync(Ct));
    }

    [Fact]
    public async Task Lost_upstream_acknowledgment_retries_original_cleanup_after_history_is_gone()
    {
        await Add("one");
        DeleteStub(false, 502);
        var response = await _http.GetAsync(
            "/sabnzbd/one/api?mode=history&name=delete&value=nzo-1&apikey=test-key",
            Ct
        );
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.True(Directory.Exists(Release));
        Stub("history", "{\"history\":{\"slots\":[]}}");
        Restart();
        await Delete("one");
        Assert.False(Directory.Exists(Release));
        Assert.Equal(1, DeleteRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Startup_finishes_removing_a_partially_cleaned_original_quarantine(bool legacy)
    {
        await Add("one");
        DeleteStub(false, 502);
        var response = await _http.GetAsync(
            "/sabnzbd/one/api?mode=history&name=delete&value=nzo-1&apikey=test-key",
            Ct
        );
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        string quarantine;
        await using (var db = await Db())
        {
            var job = await db.Jobs.SingleAsync(Ct);
            var token = JsonNode.Parse(job.CompletedOriginals!)![0]!["Token"]!.GetValue<string>();
            quarantine = Path.Combine(Source, ".proxyarr-original-" + token);
            job.UpstreamDeleteState = UpstreamDeleteState.Confirmed;
            await db.SaveChangesAsync(Ct);
        }

        var destination = quarantine;
        if (!legacy)
        {
            quarantine += ".holding";
            Directory.CreateDirectory(quarantine);
            destination = Path.Combine(quarantine, "payload");
        }

        Directory.Move(Release, destination);
        File.Delete(Path.Combine(destination, "Release α.mkv"));
        Restart();
        Assert.False(Directory.Exists(quarantine));
        Assert.False(Directory.Exists(Release));
        Assert.Equal(1, DeleteRequests);
        await using var read = await Db();
        Assert.True((await read.Jobs.SingleAsync(Ct)).DeleteAcknowledged);
    }

    [Fact]
    public async Task Replaced_original_is_not_deleted_and_acknowledged_upstream_work_is_not_repeated()
    {
        await Add("one");
        await Storage("one");
        var kept = Path.Combine(_root, "kept-original");
        Directory.Move(Release, kept);
        CreateOriginal();
        var response = await _http.GetAsync(
            "/sabnzbd/one/api?mode=history&name=delete&value=nzo-1&apikey=test-key",
            Ct
        );
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.True(File.Exists(Path.Combine(Release, "Release α.mkv")));
        Assert.Equal(1, DeleteRequests);
        Directory.Delete(Release, true);
        Directory.Move(kept, Release);
        Restart();
        Assert.False(Directory.Exists(Release));
        await Delete("one");
        Assert.Equal(1, DeleteRequests);
    }

    [Fact]
    public async Task Unknown_unowned_and_bulk_deletes_never_delete_upstream()
    {
        await Add("one");
        await Delete("two");
        await Delete("one", "unknown");
        var response = await _http.GetAsync(
            "/sabnzbd/one/api?mode=history&name=delete&value=all&apikey=test-key",
            Ct
        );
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, DeleteRequests);
        Assert.NotEmpty((await Json("one", "history"))["history"]!["slots"]!.AsArray());
    }

    [Theory]
    [InlineData("Downloading")]
    [InlineData("Extracting")]
    [InlineData("Failed")]
    public async Task Noncompleted_jobs_do_not_publish_sources(string status)
    {
        await Add("one");
        History(status);
        var json = await Json("one", "history");
        Assert.Equal("", json["history"]!["slots"]![0]!["storage"]!.GetValue<string>());
        Assert.DoesNotContain("/downloads", json.ToJsonString());
        await using var db = await Db();
        Assert.Empty(await db.StagingViews.ToListAsync(Ct));
    }

    [Fact]
    public async Task Root_discovery_and_category_directories_use_the_staging_namespace_without_double_mapping()
    {
        await Add("one");
        var history = await Storage("one");
        Assert.StartsWith(Staging + "/", history);
        var listing = await Json("one", "history");
        Assert.DoesNotContain("/upstream/incomplete", listing.ToJsonString());
        Assert.Null(listing["history"]!["slots"]![0]!["path"]);
        var config = await Json("one", "get_config");
        var root = config["config"]!["misc"]!["complete_dir"]!.GetValue<string>();
        Assert.StartsWith("/reported/staging/", root);
        Assert.All(
            config["config"]!["categories"]!.AsArray(),
            category => Assert.Equal(root, category!["dir"]!.GetValue<string>())
        );
        Assert.Equal(
            root,
            (await Json("one", "fullstatus"))["status"]!["completedir"]!.GetValue<string>()
        );
        Assert.Equal(
            root,
            (await Json("one", "queue"))["queue"]!["complete_dir"]!.GetValue<string>()
        );
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unmapped")]
    [InlineData("symlink-file")]
    [InlineData("symlink-directory")]
    [InlineData("traversal")]
    [InlineData("malformed")]
    [InlineData("ancestor-title")]
    public async Task Staging_errors_fail_closed_and_never_forward_the_original_body(string failure)
    {
        await Add("one");
        switch (failure)
        {
            case "missing":
                Directory.Delete(Release, true);
                break;
            case "unmapped":
                _storage = "/elsewhere/secret-release";
                break;
            case "ancestor-title":
                _title = "shared";
                break;
            case "symlink-file":
                File.CreateSymbolicLink(Path.Combine(Release, "outside"), "/etc/passwd");
                break;
            case "symlink-directory":
                Directory.CreateSymbolicLink(Path.Combine(Release, "outside"), "/etc");
                break;
            case "traversal":
                _storage = "/downloads/completed/../secret-release";
                break;
        }

        History();
        if (failure == "malformed")
        {
            Stub("history", "{\"history\":{\"storage\":\"/downloads/completed/secret-release\"}}");
        }

        var response = await _http.GetAsync("/sabnzbd/one/api?mode=history&apikey=test-key", Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain("/downloads", body);
        Assert.DoesNotContain("secret-release", body);
        Assert.False(JsonNode.Parse(body)!["status"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Limited_listings_do_not_prune_active_claims_or_views()
    {
        await Add("one");
        var path = await Storage("one");
        await using (var db = await Db())
        {
            await db.Jobs.ExecuteUpdateAsync(
                set => set.SetProperty(job => job.LastSeenAt, DateTime.UtcNow.AddDays(-2)),
                Ct
            );
        }

        Stub("history", "{\"history\":{\"slots\":[]}}");
        await Json("one", "queue");
        await Json("one", "history");
        Assert.True(Directory.Exists(path));
        await using var read = await Db();
        Assert.Single(await read.Claims.Where(claim => claim.ReleasedAt == null).ToListAsync(Ct));
    }

    [Fact]
    public async Task Upstream_unknown_is_not_absence_and_cannot_replace_an_active_job()
    {
        await Add("one");
        Stub("queue", "{\"error\":\"unauthorized\"}", status: 403);
        Stub("history", "not json");
        using var form = Nzb();
        var response = await _http.PostAsync(
            "/sabnzbd/two/api?mode=addfile&apikey=test-key",
            form,
            Ct
        );
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, Requests("addfile"));
        await using var db = await Db();
        Assert.Single(await db.Claims.ToListAsync(Ct));
    }

    [Fact]
    public async Task Retry_uses_a_fresh_generation_and_retains_old_published_links_until_release()
    {
        await Add("one");
        var old = await Storage("one");
        Stub("retry", "{\"status\":true,\"nzo_ids\":[\"nzo-2\"]}");
        var response = await _http.GetAsync(
            "/sabnzbd/one/api?mode=retry&value=nzo-1&apikey=test-key",
            Ct
        );
        response.EnsureSuccessStatusCode();
        History(id: "nzo-2");
        var next = await Storage("one");
        Assert.NotEqual(old, next);
        Assert.True(Directory.Exists(old));
        await Delete("one", "nzo-2");
        Assert.False(Directory.Exists(old));
        Assert.False(Directory.Exists(next));
    }

    [Fact]
    public async Task Restart_recovers_publication_receipt_without_recreating_consumed_files()
    {
        await Add("one");
        var path = await Storage("one");
        File.Delete(Path.Combine(path, "Release α.mkv"));
        await using (var db = await Db())
        {
            await db.StagingViews.ExecuteUpdateAsync(
                set => set.SetProperty(view => view.State, StagingViewState.Preparing),
                Ct
            );
        }

        Restart();
        Assert.Equal(path, await Storage("one"));
        Assert.False(File.Exists(Path.Combine(path, "Release α.mkv")));
        await using var read = await Db();
        Assert.Equal(StagingViewState.Ready, (await read.StagingViews.SingleAsync(Ct)).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Startup_rebuilds_an_unpublished_view_in_the_final_directory(bool legacy)
    {
        await Add("one");
        var path = await Storage("one");
        var view = Path.GetDirectoryName(path)!;
        File.Delete(Path.Combine(view, ".proxyarr-complete"));
        File.Delete(Path.Combine(path, "Release α.mkv"));
        if (legacy)
        {
            Directory.Move(view, view + ".preparing");
        }

        await using (var db = await Db())
        {
            await db.StagingViews.ExecuteUpdateAsync(
                set => set.SetProperty(view => view.State, StagingViewState.Preparing),
                Ct
            );
        }

        Restart();
        Assert.False(Directory.Exists(view));
        Assert.False(Directory.Exists(view + ".preparing"));
        Assert.Equal(path, await Storage("one"));
        Assert.True(File.Exists(Path.Combine(path, "Release α.mkv")));
    }

    [Fact]
    public void Explicit_shared_uid_must_match_the_runtime_uid()
    {
        _http.Dispose();
        _factory.Dispose();
        var yaml = Yaml.Replace(
            "staging:\n",
            "staging:\n          shared_uid: 4294967294\n",
            StringComparison.Ordinal
        );
        using var badConfig = new ProxyAppFactory(yaml);
        var failure = Assert.Throws<Proxyarr.Configuration.ConfigurationException>(() =>
            badConfig.CreateClient()
        );
        Assert.Contains("runs as UID", failure.Message);
    }

    [Fact]
    public void A_second_process_cannot_own_the_staging_root()
    {
        using var second = new ProxyAppFactory(Yaml);
        Assert.ThrowsAny<Exception>(() => second.CreateClient());
    }

    [Theory]
    [InlineData("root")]
    [InlineData("namespace")]
    [InlineData("required-section-removed")]
    [InlineData("upstream-removed")]
    public async Task Active_configuration_cannot_be_silently_moved_or_removed(string change)
    {
        await Add("one");
        await Storage("one");
        _http.Dispose();
        _factory.Dispose();
        var yaml = change switch
        {
            "root" => Yaml.Replace(
                $"local_root: {Staging}",
                $"local_root: {_root}/new-staging",
                StringComparison.Ordinal
            ),
            "namespace" => Yaml.Replace(
                "reported_root: /reported/staging",
                "reported_root: /new-staging",
                StringComparison.Ordinal
            ),
            "upstream-removed" => $"database: {_root}/state.db",
            _ => Yaml,
        };
        if (change == "required-section-removed")
        {
            var lines = Yaml.Split('\n');
            var start = Array.FindIndex(lines, line => line.Trim() == "staging:");
            var end = Array.FindIndex(lines, start + 1, line => line.Trim() == "groups:");
            yaml = string.Join('\n', lines.Take(start).Concat(lines.Skip(end)));
        }

        using var changed = new ProxyAppFactory(yaml);
        Assert.ThrowsAny<Exception>(() => changed.CreateClient());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Interrupted_preparation_or_publication_is_recoverable_without_an_unstaged_response(
        bool afterPublication
    )
    {
        await Add("one");
        _http.Dispose();
        _factory.Dispose();
        _filesystem = new FaultFileSystem
        {
            BeforePublish = !afterPublication,
            AfterPublish = afterPublication,
        };
        Start();
        var failed = await _http.GetAsync("/sabnzbd/one/api?mode=history&apikey=test-key", Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.DoesNotContain("/downloads", await failed.Content.ReadAsStringAsync(Ct));
        var readyFiles = Directory.GetFiles(Staging, "*.mkv", SearchOption.AllDirectories);
        Assert.Equal(afterPublication ? 1 : 0, readyFiles.Length);
        if (afterPublication)
        {
            File.Delete(Assert.Single(readyFiles));
        }

        _filesystem = null;
        Restart();
        var path = await Storage("one");
        Assert.Equal(!afterPublication, File.Exists(Path.Combine(path, "Release α.mkv")));
    }

    [Fact]
    public async Task Cleanup_failure_retains_intent_and_startup_finishes_only_released_local_work()
    {
        await Add("one");
        await Add("two");
        var first = await Storage("one");
        var second = await Storage("two");
        _http.Dispose();
        _factory.Dispose();
        _filesystem = new FaultFileSystem { FailCleanup = true };
        Start();
        var failed = await _http.GetAsync(
            "/sabnzbd/one/api?mode=history&name=delete&value=nzo-1&apikey=test-key",
            Ct
        );
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.True(Directory.Exists(first));
        Assert.True(Directory.Exists(second));
        Assert.Equal(0, DeleteRequests);
        _filesystem = null;
        Restart();
        Assert.False(Directory.Exists(first));
        Assert.True(Directory.Exists(second));
        Assert.Equal(0, DeleteRequests);
        Assert.Equal(second, await Storage("two"));
    }

    [Fact]
    public async Task Concurrent_final_release_and_new_grab_never_attach_a_claim_to_an_inflight_deletion()
    {
        await Add("one");
        await Storage("one");
        await Task.WhenAll(Delete("one"), Add("two"));
        if (Requests("addfile") == 2)
        {
            Assert.False(Directory.Exists(Release));
            CreateOriginal();
        }

        var path = await Storage("two");
        Assert.True(File.Exists(Path.Combine(path, "Release α.mkv")));
        await using var db = await Db();
        var claim = Assert.Single(
            await db.Claims.Where(claim => claim.ReleasedAt == null).ToListAsync(Ct)
        );
        Assert.Equal("two", claim.Instance);
        var job = await db.Jobs.SingleAsync(Ct);
        Assert.Null(job.DeleteParameters);
        Assert.False(job.DeleteAcknowledged);
    }

    [Fact]
    public async Task A_drained_upstream_can_be_removed_while_retaining_the_database()
    {
        await Add("one");
        await Storage("one");
        await Delete("one");
        _http.Dispose();
        _factory.Dispose();
        _factory = new ProxyAppFactory($"database: {_root}/state.db");
        _http = _factory.CreateClient();
        using var response = await _http.GetAsync("/sabnzbd/one/api?mode=version", Ct);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await using var db = await Db();
        Assert.True((await db.Jobs.SingleAsync(Ct)).DeleteAcknowledged);
        Assert.Equal(StagingViewState.Cleaned, (await db.StagingViews.SingleAsync(Ct)).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Removing_a_drained_upstream_does_not_block_another_upstreams_active_job(
        bool jobExistsBeforeRemoval
    )
    {
        var twoUpstreams =
            Yaml.Replace(
                    "    groups:\n",
                    $"""
                          - name: other
                            url: {_upstream.Url}/other
                            staging:
                              local_root: {_root}/other-staging
                              reported_root: /reported/other
                              source_paths:
                                - from: /downloads/completed
                                  to: {Source}
                    """ + "\n    groups:\n",
                    StringComparison.Ordinal
                )
                .Replace(
                    "    instances:\n",
                    "      - name: other\n    instances:\n",
                    StringComparison.Ordinal
                ) + "\n      - name: other\n        upstream: other\n        group: other";
        Restart(twoUpstreams);
        if (jobExistsBeforeRemoval)
        {
            await Add("one");
        }

        Restart();
        if (!jobExistsBeforeRemoval)
        {
            await Add("one");
        }

        Restart();
        Assert.True(Directory.Exists(await Storage("one")));
    }

    [Fact]
    public async Task An_unstaged_job_cannot_be_moved_to_an_unregistered_upstream()
    {
        await Add("one");
        _http.Dispose();
        _factory.Dispose();
        var replacement = Yaml.Replace("name: main", "name: replacement", StringComparison.Ordinal)
            .Replace("upstream: main", "upstream: replacement", StringComparison.Ordinal)
            .Replace(
                $"local_root: {Staging}",
                $"local_root: {_root}/replacement",
                StringComparison.Ordinal
            );
        using var changed = new ProxyAppFactory(replacement);
        var error = Assert.Throws<InvalidOperationException>(() => changed.CreateClient());
        Assert.Contains("outstanding jobs", error.Message);
    }

    private sealed class FaultFileSystem : IStagingFileSystem
    {
        private readonly StagingFileSystem _real = new();
        public bool BeforePublish { get; init; }
        public bool AfterPublish { get; init; }
        public bool FailCleanup { get; init; }

        public IDisposable OwnRoot(string root, string owner) => _real.OwnRoot(root, owner);

        public void Probe(string source, string staging) => _real.Probe(source, staging);

        public StagingPayload Resolve(
            Proxyarr.Configuration.SabnzbdStagingConfig config,
            string storage
        ) => _real.Resolve(config, storage);

        public string Manifest(StagingPayload payload) => _real.Manifest(payload);

        public bool Recover(string root, StagingView view, string owner) =>
            _real.Recover(root, view, owner);

        public bool StorageExists(string root, StagingView view) => _real.StorageExists(root, view);

        public void EnsureEmptyDirectory(string root, string relativePath) =>
            _real.EnsureEmptyDirectory(root, relativePath);

        public void Prepare(
            string root,
            StagingView view,
            StagingPayload payload,
            string owner,
            CancellationToken ct
        )
        {
            if (BeforePublish)
            {
                throw new IOException("Injected failure before publication.");
            }
            _real.Prepare(root, view, payload, owner, ct);
            if (AfterPublish)
            {
                throw new IOException(
                    "Injected failure after durable rename, before Ready persistence."
                );
            }
        }

        public void Cleanup(string root, StagingView view, string owner)
        {
            if (FailCleanup)
            {
                throw new IOException("Injected cleanup failure.");
            }
            _real.Cleanup(root, view, owner);
        }
    }

    private void Start(string? yaml = null)
    {
        _factory = new ProxyAppFactory(
            yaml ?? Yaml,
            configureServices: services =>
            {
                if (_filesystem is not null)
                {
                    services.AddSingleton(_filesystem);
                }
            }
        );
        _http = _factory.CreateClient();
    }

    private void Restart(string? yaml = null)
    {
        _http.Dispose();
        _factory.Dispose();
        Start(yaml);
    }

    private async Task<ProxyarrDbContext> Db() =>
        await _factory
            .Services.GetRequiredService<IDbContextFactory<ProxyarrDbContext>>()
            .CreateDbContextAsync(Ct);

    private async Task Add(string instance)
    {
        using var form = Nzb();
        var response = await _http.PostAsync(
            $"/sabnzbd/{instance}/api?mode=addfile&cat=tv&apikey=test-key",
            form,
            Ct
        );
        response.EnsureSuccessStatusCode();
    }

    private static MultipartFormDataContent Nzb() =>
        new()
        {
            {
                new ByteArrayContent(
                    Encoding.UTF8.GetBytes(
                        "<nzb><file><segments><segment bytes=\"1\" number=\"1\">shared@segment</segment></segments></file></nzb>"
                    )
                ),
                "name",
                "test.nzb"
            },
        };

    private async Task Delete(string instance, string id = "nzo-1")
    {
        var response = await _http.GetAsync(
            $"/sabnzbd/{instance}/api?mode=history&name=delete&value={id}&del_files=1&apikey=test-key",
            Ct
        );
        response.EnsureSuccessStatusCode();
    }

    private async Task<JsonNode> Json(string instance, string mode) =>
        JsonNode.Parse(
            await _http.GetStringAsync($"/sabnzbd/{instance}/api?mode={mode}&apikey=test-key", Ct)
        )!;

    private async Task<string> ReportedStorage(string instance) =>
        (await Json(instance, "history"))["history"]!["slots"]![0]!["storage"]!.GetValue<string>();

    private async Task<string> Storage(string instance)
    {
        var path = await ReportedStorage(instance);
        Assert.StartsWith("/reported/staging/", path);
        return Staging + path["/reported/staging".Length..];
    }

    private void CreateOriginal()
    {
        Directory.CreateDirectory(Path.Combine(Release, "Subs"));
        File.WriteAllText(Path.Combine(Release, "Release α.mkv"), "video");
        File.WriteAllText(Path.Combine(Release, "Subs", "English.srt"), "subtitle");
    }

    private void History(string status = "Completed", string id = "nzo-1") =>
        Stub(
            "history",
            new JsonObject
            {
                ["history"] = new JsonObject
                {
                    ["slots"] = new JsonArray(
                        new JsonObject
                        {
                            ["nzo_id"] = id,
                            ["category"] = _upstreamCategory,
                            ["status"] = status,
                            ["storage"] = _storage,
                            ["path"] = "/upstream/incomplete/release",
                            ["name"] = _title,
                        }
                    ),
                },
            }.ToJsonString()
        );

    private void DeleteStub(bool success, int status = 200) =>
        _upstream
            .Given(Request.Create().WithPath("/api").WithParam("name", "delete"))
            .AtPriority(1)
            .RespondWith(
                Response
                    .Create()
                    .WithStatusCode(status)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody($"{{\"status\":{success.ToString().ToLowerInvariant()}}}")
            );

    private void Stub(string mode, string body, bool post = false, int status = 200)
    {
        var request = Request.Create().WithPath("/api").WithParam("mode", mode);
        if (post)
        {
            request.UsingPost();
        }
        else
        {
            request.UsingGet();
        }
        _upstream
            .Given(request)
            .AtPriority(10)
            .RespondWith(
                Response
                    .Create()
                    .WithStatusCode(status)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody(body)
            );
    }

    private int Requests(string mode) =>
        _upstream.LogEntries.Count(entry =>
            entry.RequestMessage!.Query!.TryGetValue("mode", out var values)
            && values.Contains(mode)
        );

    private int DeleteRequests =>
        _upstream.LogEntries.Count(entry => entry.RequestMessage!.Query!.ContainsKey("name"));

    public void Dispose()
    {
        _http.Dispose();
        _factory.Dispose();
        _upstream.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }
}
