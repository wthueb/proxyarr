using Proxyarr.Configuration;

namespace Proxyarr.Tests;

public sealed class StagingConfigTests
{
    private static string Yaml(
        string local = "/data/staging",
        string reported = "/reported/staging",
        string from = "/downloads/completed",
        string to = "/data/completed"
    ) =>
        $"""
            clients:
              sabnzbd:
                upstreams:
                  - name: main
                    url: http://sab:8080
                    staging:
                      local_root: {local}
                      reported_root: {reported}
                      source_paths:
                        - from: {from}
                          to: {to}
                groups:
                  - name: shared
                instances:
                  - name: sonarr
                    upstream: main
                    group: shared
            """;

    [Fact]
    public void Staging_is_inherited_from_the_upstream_not_from_response_only_mappings()
    {
        var instance = Assert.Single(ConfigLoader.Parse(Yaml()).ResolvedClients);
        Assert.NotNull(instance.Staging);
        Assert.Empty(instance.PathMappings);
        Assert.Equal("main", instance.UpstreamName);
        Assert.Equal("/data/completed", instance.Staging.SourcePaths.Single().To);
    }

    [Theory]
    [InlineData("relative", "/reported", "/downloads", "/data/completed")]
    [InlineData("/", "/reported", "/downloads", "/data/completed")]
    [InlineData("/data/staging", "/", "/downloads", "/data/completed")]
    [InlineData("/data/staging", "/reported/../stage", "/downloads", "/data/completed")]
    [InlineData("/data/staging", "/reported", "/downloads/./completed", "/data/completed")]
    [InlineData("/data/staging", "/reported", "/downloads", "/data")]
    [InlineData("/data/staging", "/reported", "/downloads", "/data/staging/source")]
    public void Unsafe_roots_and_overlapping_source_trees_are_rejected(
        string local,
        string reported,
        string from,
        string to
    ) =>
        Assert.Throws<ConfigurationException>(() =>
            ConfigLoader.Parse(Yaml(local, reported, from, to))
        );

    [Theory]
    [InlineData("")]
    [InlineData("        staging: null\n")]
    public void Sabnzbd_requires_staging_on_every_upstream(string replacement)
    {
        var yaml = Yaml();
        var start = yaml.IndexOf("        staging:", StringComparison.Ordinal);
        var end = yaml.IndexOf("    groups:", start, StringComparison.Ordinal);
        var error = Assert.Throws<ConfigurationException>(() =>
            ConfigLoader.Parse(yaml[..start] + replacement + yaml[end..])
        );
        Assert.Contains("requires a staging section", error.Message);
    }

    [Fact]
    public void Sabnzbd_instances_require_a_group()
    {
        var yaml = Yaml() + "\n      - name: plain\n        upstream: main\n";
        Assert.Throws<ConfigurationException>(() => ConfigLoader.Parse(yaml));
    }

    [Fact]
    public void Non_sabnzbd_staging_is_rejected() =>
        Assert.Throws<ConfigurationException>(() =>
            ConfigLoader.Parse(Yaml().Replace("sabnzbd:", "qbittorrent:", StringComparison.Ordinal))
        );
}
