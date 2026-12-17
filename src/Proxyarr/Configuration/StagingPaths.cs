namespace Proxyarr.Configuration;

public static class StagingPaths
{
    public static bool Contains(string root, string path) =>
        path == root || path.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal);

    public static string Absolute(string path)
    {
        if (
            string.IsNullOrWhiteSpace(path)
            || !path.StartsWith('/')
            || path.Contains('\\')
            || path.Any(char.IsControl)
            || path.Split('/').Any(part => part is "." or "..")
            || path.Contains("//", StringComparison.Ordinal)
        )
        {
            throw new ConfigurationException(
                "Staging paths must be unambiguous absolute Unix paths without traversal."
            );
        }

        return path.TrimEnd('/') is { Length: > 0 } normalized ? normalized : "/";
    }

    public static void Validate(string type, ClientUpstreamConfig upstream)
    {
        if (type != "sabnzbd")
        {
            if (upstream.Staging is not null)
            {
                throw new ConfigurationException(
                    "staging is only supported for SABnzbd upstreams."
                );
            }

            return;
        }

        var staging =
            upstream.Staging
            ?? throw new ConfigurationException(
                $"SABnzbd upstream '{upstream.Name}' requires a staging section."
            );
        staging.LocalRoot = Absolute(staging.LocalRoot);
        staging.ReportedRoot = Absolute(staging.ReportedRoot);
        if (
            staging.LocalRoot == "/"
            || staging.ReportedRoot == "/"
            || staging.SourcePaths is not { Count: > 0 }
        )
        {
            throw new ConfigurationException(
                $"SABnzbd upstream '{upstream.Name}' requires non-root staging roots and source_paths."
            );
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mapping in staging.SourcePaths)
        {
            if (mapping is null)
            {
                throw new ConfigurationException("staging.source_paths contains an empty entry.");
            }

            mapping.From = Absolute(mapping.From);
            mapping.To = Absolute(mapping.To);
            if (
                mapping.From == "/"
                || mapping.To == "/"
                || !seen.Add(mapping.From)
                || Contains(mapping.To, staging.LocalRoot)
                || Contains(staging.LocalRoot, mapping.To)
            )
            {
                throw new ConfigurationException(
                    $"SABnzbd upstream '{upstream.Name}' has unsafe/duplicate staging source mappings; source and staging roots must be disjoint."
                );
            }
        }

        staging.SourcePaths = staging
            .SourcePaths.OrderByDescending(mapping => mapping.From.Length)
            .ToList();
    }
}
