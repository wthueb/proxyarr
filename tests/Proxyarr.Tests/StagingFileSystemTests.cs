using Proxyarr.Clients.Sabnzbd;
using Proxyarr.Configuration;
using Proxyarr.Dedupe.Db;

namespace Proxyarr.Tests;

public sealed class StagingFileSystemTests : IDisposable
{
    private readonly string _root = Path.Combine(
        OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(),
        "proxyarr-fs-" + Guid.NewGuid().ToString("N")
    );
    private readonly StagingFileSystem _fs = new();
    private readonly IDisposable _lease;
    private string Source => _root + "/completed";
    private string Stage => _root + "/staging";
    private SabnzbdStagingConfig Config =>
        new()
        {
            LocalRoot = Stage,
            ReportedRoot = "/reported",
            SourcePaths = [new() { From = "/downloads", To = Source }],
        };

    public StagingFileSystemTests()
    {
        Directory.CreateDirectory(Source + "/Release/Nested");
        File.WriteAllText(Source + "/Release/file.mkv", "video");
        File.WriteAllText(Source + "/Release/Nested/file.srt", "subtitle");
        _lease = _fs.OwnRoot(Stage, "owner");
    }

    [Fact]
    public void Standalone_file_does_not_enumerate_its_siblings_or_category_root()
    {
        File.WriteAllText(Source + "/episode.mkv", "standalone");
        var payload = _fs.Resolve(Config, "/downloads/episode.mkv");
        Assert.False(payload.Directory);
        Assert.Equal("episode/episode.mkv", payload.StorageSuffix);
        Assert.Single(payload.Files);
        Assert.Throws<IOException>(() => _fs.Resolve(Config, "/downloads"));
    }

    [Fact]
    public void Ambiguous_file_parent_is_not_mistaken_for_an_owning_release_directory()
    {
        var payload = _fs.Resolve(Config, "/downloads/Release/file.mkv");
        Assert.False(payload.Directory);
        Assert.Single(payload.Files);
    }

    [Fact]
    public void Published_receipt_recovers_but_is_not_recreated_after_consumption()
    {
        var payload = _fs.Resolve(Config, "/downloads/Release");
        var view = View(payload);
        _fs.Prepare(Stage, view, payload, "owner", CancellationToken.None);
        Assert.True(_fs.Recover(Stage, view, "owner"));
        File.Delete(Stage + "/scope/view/Release/file.mkv");
        Assert.True(_fs.Recover(Stage, view, "owner"));
        Assert.False(File.Exists(Stage + "/scope/view/Release/file.mkv"));
    }

    [Fact]
    public void Cancellation_before_publication_removes_only_unpublished_attempt()
    {
        var payload = _fs.Resolve(Config, "/downloads/Release");
        var view = View(payload);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            _fs.Prepare(Stage, view, payload, "owner", cancellation.Token)
        );
        Assert.False(Directory.Exists(Stage + "/scope/view"));
        Assert.False(Directory.Exists(Stage + "/scope/view.preparing"));
        Assert.True(File.Exists(Source + "/Release/file.mkv"));
        _fs.Prepare(Stage, view, payload, "owner", CancellationToken.None);
        Assert.True(_fs.Recover(Stage, view, "owner"));
    }

    [Fact]
    public void Source_substitution_between_manifest_and_link_is_rejected()
    {
        var payload = _fs.Resolve(Config, "/downloads/Release");
        var view = View(payload);
        File.Move(Source + "/Release/file.mkv", Source + "/Release/original.mkv");
        File.WriteAllText(Source + "/Release/file.mkv", "replacement");
        Assert.Throws<IOException>(() =>
            _fs.Prepare(Stage, view, payload, "owner", CancellationToken.None)
        );
        Assert.False(Directory.Exists(Stage + "/scope/view"));
        Assert.False(Directory.Exists(Stage + "/scope/view.preparing"));
    }

    [Fact]
    public void No_follow_operations_reject_source_and_staging_ancestor_symlinks()
    {
        Directory.CreateSymbolicLink(_root + "/alias", Source);
        var config = Config;
        config.SourcePaths[0].To = _root + "/alias";
        Assert.Throws<IOException>(() => _fs.Resolve(config, "/downloads/Release"));
        Directory.CreateSymbolicLink(Stage + "/scope", Source);
        var payload = _fs.Resolve(Config, "/downloads/Release");
        Assert.Throws<IOException>(() =>
            _fs.Prepare(Stage, View(payload), payload, "owner", CancellationToken.None)
        );
        Assert.True(File.Exists(Source + "/Release/file.mkv"));
    }

    [Fact]
    public void Cleanup_unlinks_symlinks_without_following_them_and_refuses_unknown_ownership()
    {
        var payload = _fs.Resolve(Config, "/downloads/Release");
        var view = View(payload);
        _fs.Prepare(Stage, view, payload, "owner", CancellationToken.None);
        Assert.Throws<IOException>(() => _fs.Cleanup(Stage, view, "other-owner"));
        Directory.CreateSymbolicLink(Stage + "/scope/view/Release/outside", Source);
        _fs.Cleanup(Stage, view, "owner");
        _fs.Cleanup(Stage, view, "owner");
        Assert.False(Directory.Exists(Stage + "/scope/view"));
        Assert.True(File.Exists(Source + "/Release/file.mkv"));
    }

    [Fact]
    public void Cleanup_recovers_after_children_and_receipt_are_removed_but_before_rmdir()
    {
        var payload = _fs.Resolve(Config, "/downloads/Release");
        var view = View(payload);
        _fs.Prepare(Stage, view, payload, "owner", CancellationToken.None);
        var final = Stage + "/scope/view";
        Directory.Delete(final + "/Release", true);
        File.Delete(final + "/.proxyarr-complete");
        File.Delete(final + "/.proxyarr-view.json");
        _fs.Cleanup(Stage, view, "owner");
        Assert.False(Directory.Exists(final));
        Assert.True(File.Exists(Source + "/Release/file.mkv"));
    }

    [Fact]
    public void Missing_or_mismatched_publication_markers_do_not_authorize_cleanup()
    {
        var payload = _fs.Resolve(Config, "/downloads/Release");
        var view = View(payload);
        _fs.Prepare(Stage, view, payload, "owner", CancellationToken.None);
        File.Delete(Stage + "/scope/view/.proxyarr-view.json");
        Assert.Throws<IOException>(() => _fs.Cleanup(Stage, view, "owner"));
        Assert.True(File.Exists(Stage + "/scope/view/Release/file.mkv"));
    }

    [Fact]
    public void Existing_root_requires_its_matching_database_owner()
    {
        _lease.Dispose();
        Assert.Throws<IOException>(() => _fs.OwnRoot(Stage, "lost-database"));
    }

    [Fact]
    public void Cross_device_hardlinks_fail_explicitly_without_a_copy_fallback()
    {
        Assert.SkipUnless(
            OperatingSystem.IsLinux() && Directory.Exists("/dev/shm"),
            "Requires a Linux tmpfs mount distinct from temporary storage."
        );
        var source = "/dev/shm/proxyarr-cross-device-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(source);
        try
        {
            var failure = Assert.Throws<IOException>(() => _fs.Probe(source, Stage));
            Assert.Contains("Hardlink creation failed", failure.Message);
            Assert.Empty(Directory.GetFiles(source));
            Assert.Empty(Directory.GetFiles(Stage, ".proxyarr-probe-*"));
        }
        finally
        {
            Directory.Delete(source, true);
        }
    }

    [Fact]
    public void Unreadable_payload_is_not_staged()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix permission test.");
            return;
        }

        Assert.SkipWhen(
            Environment.UserName == "root",
            "Run as a non-root identity to verify DAC permissions."
        );
        var source = Source + "/Release/file.mkv";
        var mode = File.GetUnixFileMode(source);
        try
        {
            File.SetUnixFileMode(source, UnixFileMode.None);
            Assert.Throws<IOException>(() => _fs.Resolve(Config, "/downloads/Release"));
        }
        finally
        {
            File.SetUnixFileMode(source, mode);
        }
    }

    private StagingView View(StagingPayload payload) =>
        new()
        {
            Id = "view-id",
            RelativePath = "scope/view",
            Manifest = _fs.Manifest(payload),
            StorageSuffix = payload.StorageSuffix,
        };

    public void Dispose()
    {
        _lease.Dispose();
        Directory.Delete(_root, true);
    }
}
