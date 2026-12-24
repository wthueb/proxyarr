using Proxyarr.Configuration;

namespace Proxyarr.Clients.Sabnzbd;

internal sealed record CompletedOriginal(
    int Generation,
    string Storage,
    string Path,
    string ParentIdentity,
    string Token,
    OriginalEntry Root,
    Dictionary<string, OriginalEntry> Entries,
    string? ReleaseContainerIdentity = null,
    DateTimeOffset? PruneUntil = null
);

internal sealed record OriginalEntry(bool Directory, string Identity);

internal static class StagingOriginals
{
    private const string QuarantinedPayload = "payload";

    public static CompletedOriginal? Capture(
        SabnzbdStagingConfig config,
        int generation,
        string storage,
        string? title,
        string? category
    )
    {
        var path = StagingFileSystem.MapStorage(config, storage);
        var name = Path.GetFileName(path);
        StagingFileSystem.SafeName(name);
        var parentPath = Path.GetDirectoryName(path)!;
        using var parent = UnixDirectory.OpenOptional(parentPath);
        if (parent is null || !parent.Exists(name))
        {
            return null;
        }

        parent.RequireWritable();
        var root = Entry(parent, name);
        EnsureSameDevice(parent, root);
        var entries = new Dictionary<string, OriginalEntry>(StringComparer.Ordinal);
        if (root.Directory)
        {
            using var directory = OpenDirectory(parent, name, root);
            Inspect(directory, "", 0, entries);
        }

        return new CompletedOriginal(
            generation,
            storage,
            path,
            parent.DirectoryIdentity,
            Guid.NewGuid().ToString("N"),
            root,
            entries,
            IsReleaseDirectory(config, parentPath, title, category)
                ? CaptureReleaseContainer(parentPath, parent)
                : null
        );
    }

    public static string? RecognizeReleaseDirectory(
        SabnzbdStagingConfig config,
        CompletedOriginal original,
        string? title,
        string? category
    )
    {
        var path = Path.GetDirectoryName(original.Path)!;
        if (
            !IsReleaseDirectory(config, path, title, category)
            || StagingFileSystem.MapStorage(config, original.Storage) != original.Path
        )
        {
            return null;
        }

        using var directory = UnixDirectory.OpenOptional(path);
        return directory is not null && directory.DirectoryIdentity == original.ParentIdentity
            ? CaptureReleaseContainer(path, directory)
            : null;
    }

    private static bool IsReleaseDirectory(
        SabnzbdStagingConfig config,
        string path,
        string? title,
        string? category
    ) =>
        title == Path.GetFileName(path)
        && !string.Equals(title, category, StringComparison.OrdinalIgnoreCase)
        && !StagingFileSystem.IsSourceRootOrAncestor(config, path);

    private static string CaptureReleaseContainer(string path, UnixDirectory directory)
    {
        var name = Path.GetFileName(path);
        using var container = UnixDirectory.Open(Path.GetDirectoryName(path)!);
        using var candidate = container.Child(name);
        if (!directory.SameDirectory(candidate))
        {
            throw new IOException("Completed release directory was replaced before capture.");
        }

        EnsureSameDevice(container, new OriginalEntry(true, directory.DirectoryIdentity));
        return container.DirectoryIdentity;
    }

    public static void DeletePayload(SabnzbdStagingConfig config, CompletedOriginal original)
    {
        if (StagingFileSystem.MapStorage(config, original.Storage) != original.Path)
        {
            throw new IOException(
                "Recorded completed storage no longer maps to its original location."
            );
        }

        var parentPath = Path.GetDirectoryName(original.Path)!;
        using var parent = UnixDirectory.OpenOptional(parentPath);
        if (parent is null)
        {
            return;
        }

        if (parent.DirectoryIdentity != original.ParentIdentity)
        {
            throw new IOException(
                "Completed storage parent was replaced; refusing original cleanup."
            );
        }

        DeleteOriginal(parent, original);
    }

    public static bool TryPruneReleaseDirectory(
        SabnzbdStagingConfig config,
        CompletedOriginal original
    )
    {
        var path = Path.GetDirectoryName(original.Path)!;
        if (
            StagingFileSystem.IsSourceRootOrAncestor(config, path)
            || StagingFileSystem.MapStorage(config, original.Storage) != original.Path
        )
        {
            return true;
        }

        using var container = UnixDirectory.OpenOptional(Path.GetDirectoryName(path)!);
        var name = Path.GetFileName(path);
        if (
            container is null
            || container.DirectoryIdentity != original.ReleaseContainerIdentity
            || !container.Exists(name)
        )
        {
            return true;
        }

        using var parent = container.Child(name);
        if (parent.DirectoryIdentity != original.ParentIdentity)
        {
            return true;
        }

        if (!container.RemoveEmpty(name, parent, keepNonempty: true))
        {
            return false;
        }

        container.Sync();
        return true;
    }

    private static void DeleteOriginal(UnixDirectory parent, CompletedOriginal original)
    {
        var name = Path.GetFileName(original.Path);
        var quarantine = $".proxyarr-original-{Guid.ParseExact(original.Token, "N"):N}";
        if (parent.Exists(quarantine))
        {
            DeleteQuarantined(parent, quarantine, original);
            return;
        }

        var holding = quarantine + ".holding";
        if (!parent.Exists(holding) && !parent.Exists(name))
        {
            return;
        }

        using var container = parent.OpenOrCreatePrivateChild(holding);
        if (!container.Exists(QuarantinedPayload) && parent.Exists(name))
        {
            Verify(parent, name, original);
            parent.MoveIntoEmptyDirectory(name, container, QuarantinedPayload);
        }

        if (container.Exists(QuarantinedPayload))
        {
            DeleteQuarantined(container, QuarantinedPayload, original);
        }

        parent.RemoveEmpty(holding, container);
        parent.Sync();
    }

    private static void DeleteQuarantined(
        UnixDirectory parent,
        string name,
        CompletedOriginal original
    )
    {
        Verify(parent, name, original);
        if (original.Root.Directory)
        {
            using var directory = OpenDirectory(parent, name, original.Root);
            Purge(directory, "", original.Entries);
            parent.RemoveEmpty(name, directory);
        }
        else
        {
            parent.Unlink(name);
        }

        parent.Sync();
    }

    private static void Verify(UnixDirectory parent, string name, CompletedOriginal original)
    {
        if (Entry(parent, name) != original.Root)
        {
            throw new IOException("Completed storage was replaced; refusing original cleanup.");
        }

        if (!original.Root.Directory)
        {
            return;
        }

        using var directory = OpenDirectory(parent, name, original.Root);
        var current = new Dictionary<string, OriginalEntry>(StringComparer.Ordinal);
        Inspect(directory, "", 0, current);
        if (
            current.Any(pair =>
                !original.Entries.TryGetValue(pair.Key, out var entry) || entry != pair.Value
            )
        )
        {
            throw new IOException(
                "Completed storage contains new or replaced entries; refusing original cleanup."
            );
        }
    }

    private static void Inspect(
        UnixDirectory directory,
        string prefix,
        int depth,
        Dictionary<string, OriginalEntry> entries
    )
    {
        if (depth > 64)
        {
            throw new IOException("Completed storage exceeds maximum nesting depth (64).");
        }

        directory.RequireWritable();
        foreach (var name in directory.Names())
        {
            if (entries.Count >= 100_000)
            {
                throw new IOException("Completed storage exceeds maximum entry count (100000).");
            }

            StagingFileSystem.SafeName(name);
            var relative = prefix + name;
            var entry = Entry(directory, name);
            EnsureSameDevice(directory, entry);
            entries.Add(relative, entry);
            if (entry.Directory)
            {
                using var child = OpenDirectory(directory, name, entry);
                Inspect(child, relative + "/", depth + 1, entries);
            }
        }
    }

    private static void Purge(
        UnixDirectory directory,
        string prefix,
        IReadOnlyDictionary<string, OriginalEntry> entries
    )
    {
        foreach (var name in directory.Names())
        {
            var relative = prefix + name;
            if (!entries.TryGetValue(relative, out var entry) || Entry(directory, name) != entry)
            {
                throw new IOException("A quarantined original changed during cleanup.");
            }

            if (entry.Directory)
            {
                using var child = OpenDirectory(directory, name, entry);
                Purge(child, relative + "/", entries);
                directory.RemoveEmpty(name, child);
            }
            else
            {
                directory.Unlink(name);
            }
        }

        directory.Sync();
    }

    private static OriginalEntry Entry(UnixDirectory directory, string name)
    {
        var (isDirectory, identity) = directory.EntryIdentity(name);
        return new OriginalEntry(isDirectory, identity);
    }

    private static UnixDirectory OpenDirectory(
        UnixDirectory parent,
        string name,
        OriginalEntry entry
    )
    {
        var directory = parent.Child(name);
        if (directory.DirectoryIdentity == entry.Identity)
        {
            return directory;
        }

        directory.Dispose();
        throw new IOException("Completed storage directory was replaced.");
    }

    private static void EnsureSameDevice(UnixDirectory parent, OriginalEntry entry)
    {
        if (
            !entry.Identity.StartsWith(
                parent.DirectoryIdentity.Split(':')[0] + ":",
                StringComparison.Ordinal
            )
        )
        {
            throw new IOException("Completed storage crosses a filesystem mount.");
        }
    }
}
