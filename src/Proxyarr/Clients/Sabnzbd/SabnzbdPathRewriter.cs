using System.Text.Json.Nodes;
using Proxyarr.Configuration;

namespace Proxyarr.Clients.Sabnzbd;

/// <summary>Rewrites SABnzbd root discovery into the instance's staging namespace.</summary>
internal static class SabnzbdPathRewriter
{
    private static readonly string[] RootFields =
    [
        "complete_dir",
        "completedir",
        "download_dir",
        "download_dir_complete",
        "download_dir_temp",
        "my_home",
    ];

    public static void RewriteConfig(JsonObject config, ClientInstanceConfig instance)
    {
        if (config["misc"] is not JsonObject misc)
        {
            throw new IOException("Unrecognized SABnzbd misc configuration.");
        }

        RewriteRoots(misc, instance);
        misc["complete_dir"] = instance.StagingNamespace;
        if (config["categories"] is JsonArray categories)
        {
            foreach (var category in categories.OfType<JsonObject>())
            {
                category["dir"] = instance.StagingNamespace;
            }
        }
    }

    public static void RewriteFullStatus(JsonObject root, ClientInstanceConfig instance)
    {
        if (root["status"] is not JsonObject status)
        {
            throw new IOException("Unrecognized SABnzbd fullstatus response.");
        }

        RewriteRoots(root, instance);
        RewriteRoots(status, instance);
        status["complete_dir"] = instance.StagingNamespace;
    }

    public static void RewriteRoots(JsonObject parent, ClientInstanceConfig instance)
    {
        var reported =
            instance.StagingNamespace
            ?? throw new IOException("Staging namespace has not been initialized.");
        foreach (var field in RootFields)
        {
            if (parent.ContainsKey(field))
            {
                parent[field] = reported;
            }
        }
    }
}
