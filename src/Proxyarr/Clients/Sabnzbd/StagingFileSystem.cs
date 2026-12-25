using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Proxyarr.Configuration;
using Proxyarr.Dedupe.Db;

namespace Proxyarr.Clients.Sabnzbd;

public sealed record StagingPayload(
    string Source,
    bool Directory,
    string Wrapper,
    string StorageSuffix,
    IReadOnlyList<StagingFile> Files
);

public sealed record StagingFile(string RelativePath, string Identity);

public sealed record StagingReceipt(
    string Owner,
    string View,
    string Manifest,
    string StorageSuffix
);

public interface IStagingFileSystem
{
    IDisposable OwnRoot(string root, string owner);
    void Probe(string source, string staging);
    StagingPayload Resolve(SabnzbdStagingConfig config, string storage);
    string Manifest(StagingPayload payload);
    void Prepare(
        string root,
        StagingView view,
        StagingPayload payload,
        string owner,
        CancellationToken ct
    );
    bool Recover(string root, StagingView view, string owner);
    bool StorageExists(string root, StagingView view);
    void EnsureEmptyDirectory(string root, string relativePath);
    void Cleanup(string root, StagingView view, string owner);
}

/// <summary>Unix descriptor-relative operations keep reads and deletion anchored to no-follow directory handles.</summary>
public sealed class StagingFileSystem : IStagingFileSystem
{
    private const string ReceiptName = ".proxyarr-view.json";
    private const string CompleteName = ".proxyarr-complete";
    private const int MaxEntries = 100_000;

    public IDisposable OwnRoot(string root, string owner)
    {
        using var directory = UnixDirectory.Open(root, create: true);
        var lease = directory.CreateLease(".proxyarr-lock");
        try
        {
            var marker = directory.ReadOptional(".proxyarr-owner");
            if (marker is null)
            {
                if (directory.Names().Any(name => name != ".proxyarr-lock"))
                {
                    throw new IOException(
                        "Unowned nonempty staging root; restore its original database, do not delete it."
                    );
                }

                directory.WriteNew(".proxyarr-owner", owner);
            }
            else if (marker != owner)
            {
                throw new IOException(
                    "Staging ownership does not match the database; restore the matching database or use a new empty root."
                );
            }

            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public void Probe(string source, string staging)
    {
        using var from = UnixDirectory.Open(source);
        using var to = UnixDirectory.Open(staging);
        var name = $".proxyarr-probe-{Guid.NewGuid():N}";
        try
        {
            from.WriteNew(name, "hardlink capability probe");
            from.Link(name, to, name, from.FileIdentity(name));
        }
        finally
        {
            to.Unlink(name);
            from.Unlink(name);
        }
    }

    public StagingPayload Resolve(SabnzbdStagingConfig config, string storage)
    {
        var local = MapStorage(config, storage);
        using var parent = UnixDirectory.Open(Path.GetDirectoryName(local)!);
        var leaf = Path.GetFileName(local);
        if (parent.IsDirectory(leaf))
        {
            using var directory = parent.Child(leaf);
            var files = Enumerate(directory, "", 0, new List<StagingFile>());
            if (files.Count == 0)
            {
                throw new IOException("Completed release contains no regular files.");
            }

            SafeName(leaf);
            return new StagingPayload(local, true, leaf, leaf, files);
        }

        _ = parent.FileIdentity(leaf);
        var release = Path.GetDirectoryName(local)!;
        if (
            !config.SourcePaths.Any(mapping => mapping.To == release)
            && Path.GetFileNameWithoutExtension(leaf) == Path.GetFileName(release)
        )
        {
            using var directory = UnixDirectory.Open(release);
            var files = Enumerate(directory, "", 0, new List<StagingFile>());
            var wrapper = Path.GetFileName(release);
            SafeName(wrapper);
            return new StagingPayload(release, true, wrapper, wrapper + "/" + leaf, files);
        }

        SafeName(leaf);
        var standaloneWrapper = Path.GetFileNameWithoutExtension(leaf);
        SafeName(standaloneWrapper);
        return new StagingPayload(
            local,
            false,
            standaloneWrapper,
            standaloneWrapper + "/" + leaf,
            [new StagingFile(leaf, parent.FileIdentity(leaf))]
        );
    }

    internal static string MapStorage(SabnzbdStagingConfig config, string storage)
    {
        storage = StagingPaths.Absolute(storage);
        var mapping =
            config.SourcePaths.FirstOrDefault(mapping =>
                StagingPaths.Contains(mapping.From, storage)
            ) ?? throw new IOException("Completed storage is outside configured source_paths.");
        var local = mapping.To + storage[mapping.From.Length..];
        if (IsSourceRootOrAncestor(config, local))
        {
            throw new IOException("Refusing to operate on a configured download/category root.");
        }

        return local;
    }

    internal static bool IsSourceRootOrAncestor(SabnzbdStagingConfig config, string local)
    {
        var comparison = OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return config.SourcePaths.Any(path =>
            path.To.Equals(local, comparison) || path.To.StartsWith(local + "/", comparison)
        );
    }

    public string Manifest(StagingPayload payload) =>
        Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)))
        );

    public void Prepare(
        string root,
        StagingView view,
        StagingPayload payload,
        string owner,
        CancellationToken ct
    )
    {
        using var staging = UnixDirectory.Open(root);
        using var parent = staging.RelativeParent(view.RelativePath, create: true);
        var final = Path.GetFileName(view.RelativePath);
        if (Recover(root, view, owner))
        {
            return;
        }

        using var prepared = parent.CreateChild(final);
        var receipt = new StagingReceipt(owner, view.Id, view.Manifest, view.StorageSuffix);
        prepared.WriteNew(ReceiptName, JsonSerializer.Serialize(receipt));
        try
        {
            using var wrapper = prepared.Child(payload.Wrapper, create: true);
            using var source = UnixDirectory.Open(
                payload.Directory ? payload.Source : Path.GetDirectoryName(payload.Source)!
            );
            foreach (var file in payload.Files)
            {
                ct.ThrowIfCancellationRequested();
                using var sourceParent = source.RelativeParent(file.RelativePath);
                using var destinationParent = wrapper.RelativeParent(
                    file.RelativePath,
                    create: true
                );
                sourceParent.Link(
                    Path.GetFileName(file.RelativePath),
                    destinationParent,
                    Path.GetFileName(file.RelativePath),
                    file.Identity
                );
                destinationParent.Sync();
            }

            var current = payload.Directory
                ? Enumerate(source, "", 0, new List<StagingFile>())
                :
                [
                    new StagingFile(
                        Path.GetFileName(payload.Source),
                        source.FileIdentity(Path.GetFileName(payload.Source))
                    ),
                ];
            if (!payload.Files.SequenceEqual(current))
            {
                throw new IOException(
                    "Completed source changed while preparing staging; retry after SABnzbd finishes."
                );
            }

            wrapper.Sync();
            ct.ThrowIfCancellationRequested();
            using var candidate = parent.Child(final);
            if (!prepared.SameDirectory(candidate))
            {
                throw new IOException("Staging directory substituted before publication.");
            }
        }
        catch
        {
            if (parent.Exists(final))
            {
                using var candidate = parent.Child(final);
                VerifyReceipt(candidate, view, owner);
                parent.RemoveTree(final, expected: prepared, keepLast: ReceiptName);
                parent.Sync();
            }

            throw;
        }

        const string pending = CompleteName + ".pending";
        prepared.WriteNew(pending, view.Manifest);
        prepared.Link(pending, prepared, CompleteName, prepared.FileIdentity(pending));
        prepared.Unlink(pending);
        prepared.Sync();
    }

    public bool Recover(string root, StagingView view, string owner)
    {
        using var staging = UnixDirectory.Open(root);
        using var parent = staging.RelativeParent(view.RelativePath, create: true);
        var name = Path.GetFileName(view.RelativePath);
        if (!parent.Exists(name))
        {
            return false;
        }

        using var directory = parent.Child(name);
        if (directory.Names().Count == 0)
        {
            return false;
        }

        VerifyReceipt(directory, view, owner);
        if (directory.ReadOptional(CompleteName) != view.Manifest)
        {
            return false;
        }

        directory.Sync();
        return true;
    }

    public bool StorageExists(string root, StagingView view)
    {
        var storage = StagingPaths.Absolute($"{root}/{view.RelativePath}/{view.StorageSuffix}");
        using var parent = UnixDirectory.OpenOptional(Path.GetDirectoryName(storage)!);
        return parent?.RegularEntryExists(Path.GetFileName(storage)) == true;
    }

    public void EnsureEmptyDirectory(string root, string relativePath)
    {
        using var staging = UnixDirectory.Open(root);
        using var parent = staging.RelativeParent(relativePath);
        using var directory = parent.Child(Path.GetFileName(relativePath), create: true);
        if (directory.Names().Count != 0)
        {
            throw new IOException("The staging fallback directory is not empty.");
        }
    }

    public void Cleanup(string root, StagingView view, string owner)
    {
        using var staging = UnixDirectory.Open(root);
        using var parent = staging.RelativeParent(view.RelativePath, create: true);
        foreach (
            var name in new[]
            {
                Path.GetFileName(view.RelativePath),
                Path.GetFileName(view.RelativePath) + ".preparing",
            }
        )
        {
            if (!parent.Exists(name))
            {
                continue;
            }

            using var directory = parent.Child(name);
            if (directory.Names().Count == 0)
            {
                parent.RemoveEmpty(name, directory);
            }
            else
            {
                VerifyReceipt(directory, view, owner);
                parent.RemoveTree(name, expected: directory, keepLast: ReceiptName);
            }
            parent.Sync();
        }
    }

    private static void VerifyReceipt(UnixDirectory directory, StagingView view, string owner)
    {
        var json =
            directory.ReadOptional(ReceiptName)
            ?? throw new IOException(
                "Missing staging ownership receipt; refusing cleanup/recovery."
            );
        if (
            JsonSerializer.Deserialize<StagingReceipt>(json)
            != new StagingReceipt(owner, view.Id, view.Manifest, view.StorageSuffix)
        )
        {
            throw new IOException("Staging ownership receipt mismatch; refusing cleanup/recovery.");
        }
    }

    private static List<StagingFile> Enumerate(
        UnixDirectory directory,
        string prefix,
        int depth,
        List<StagingFile> files
    )
    {
        var entries = 0;
        return Enumerate(directory, prefix, depth, files, ref entries);
    }

    private static List<StagingFile> Enumerate(
        UnixDirectory directory,
        string prefix,
        int depth,
        List<StagingFile> files,
        ref int entries
    )
    {
        if (depth > 64)
        {
            throw new IOException("Staging source exceeds maximum nesting depth (64).");
        }

        foreach (var name in directory.Names().Order(StringComparer.Ordinal))
        {
            if (++entries > MaxEntries)
            {
                throw new IOException("Staging source exceeds maximum entry count (100000).");
            }

            SafeName(name);
            var relative = prefix + name;
            if (directory.IsDirectory(name))
            {
                using var child = directory.Child(name);
                Enumerate(child, relative + "/", depth + 1, files, ref entries);
            }
            else
            {
                files.Add(new StagingFile(relative, directory.FileIdentity(name)));
            }
        }

        return files;
    }

    internal static void SafeName(string name)
    {
        if (
            string.IsNullOrWhiteSpace(name)
            || name is "." or ".."
            || name.Contains('/')
            || name.Contains('\\')
            || name.Any(char.IsControl)
            || name.StartsWith(".proxyarr", StringComparison.Ordinal)
        )
        {
            throw new IOException("Unsafe source or generated staging component.");
        }
    }
}

internal sealed class UnixDirectory : IDisposable
{
    private readonly SafeFileHandle _handle;
    private int Fd => _handle.DangerousGetHandle().ToInt32();
    private static bool Mac => OperatingSystem.IsMacOS();
    private static bool Arm64 => RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
    private static int DirectoryFlag =>
        Mac ? 0x100000
        : Arm64 ? 0x4000
        : 0x10000;
    private static int NoFollow =>
        Mac ? 0x100
        : Arm64 ? 0x8000
        : 0x20000;
    private static int CloseExec => Mac ? 0x1000000 : 0x80000;
    private static int Create => Mac ? 0x200 : 0x40;
    private static int Exclusive => Mac ? 0x800 : 0x80;
    private static int NonBlock => Mac ? 4 : 0x800;
    private const int Missing = 2;

    private UnixDirectory(int fd)
    {
        if (fd < 0)
        {
            throw Error("Cannot open directory without following links");
        }

        _handle = new SafeFileHandle(fd, ownsHandle: true);
    }

    public static uint EffectiveUserId => Native.geteuid();

    public static UnixDirectory Open(string path, bool create = false) =>
        OpenPath(path, create, allowMissing: false)!;

    public static UnixDirectory? OpenOptional(string path) =>
        OpenPath(path, create: false, allowMissing: true);

    private static UnixDirectory? OpenPath(string path, bool create, bool allowMissing)
    {
        if (
            !(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            || RuntimeInformation.ProcessArchitecture
                is not (Architecture.X64 or Architecture.Arm64)
        )
        {
            throw new PlatformNotSupportedException(
                "SABnzbd hardlink staging requires Linux or macOS on x64/arm64."
            );
        }

        path = StagingPaths.Absolute(path);
        var current = new UnixDirectory(Native.open("/", DirectoryFlag | CloseExec));
        try
        {
            foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                var child = allowMissing
                    ? current.OpenChild(part, allowMissing: true)
                    : current.Child(part, create);
                current.Dispose();
                if (child is null)
                {
                    return null;
                }

                current = child;
            }

            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    public UnixDirectory RelativeParent(string relative, bool create = false)
    {
        if (
            Path.IsPathRooted(relative)
            || relative.Split('/').Any(part => part is "" or "." or "..")
        )
        {
            throw new IOException("Invalid recorded staging relative path.");
        }

        var current = Child(".");
        try
        {
            foreach (var component in relative.Split('/').SkipLast(1))
            {
                var child = current.Child(component, create);
                current.Dispose();
                current = child;
            }

            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    public UnixDirectory Child(string name, bool create = false)
    {
        if (create)
        {
            if (Native.mkdirat(Fd, name, 0x1ed) == 0)
            {
                Sync();
            }
            else if (Marshal.GetLastPInvokeError() != 17)
            {
                throw Error("Cannot create staging directory");
            }
        }

        return OpenChild(name, allowMissing: false)!;
    }

    private UnixDirectory? OpenChild(string name, bool allowMissing)
    {
        var fd = Native.openat(Fd, name, DirectoryFlag | NoFollow | CloseExec, 0);
        return fd < 0 && allowMissing && Marshal.GetLastPInvokeError() == Missing
            ? null
            : new UnixDirectory(fd);
    }

    public UnixDirectory CreateChild(string name) => CreateChild(name, 0x1ed);

    private UnixDirectory CreateChild(string name, int mode)
    {
        if (Native.mkdirat(Fd, name, mode) != 0)
        {
            throw Error("Cannot exclusively create directory");
        }

        Sync();
        return Child(name);
    }

    public UnixDirectory OpenOrCreatePrivateChild(string name) =>
        Exists(name) ? Child(name) : CreateChild(name, 0x1c0);

    public IReadOnlyList<string> Names()
    {
        var fd = Native.openat(Fd, ".", DirectoryFlag | NoFollow | CloseExec, 0);
        if (fd < 0)
        {
            throw Error("Cannot open directory for enumeration");
        }

        var stream = Native.fdopendir(fd);
        if (stream == IntPtr.Zero)
        {
            using var handle = new SafeFileHandle(fd, ownsHandle: true);
            throw Error("Cannot enumerate directory");
        }

        try
        {
            var result = new List<string>();
            while (true)
            {
                Marshal.SetLastPInvokeError(0);
                var entry = Native.readdir(stream);
                if (entry == IntPtr.Zero)
                {
                    if (Marshal.GetLastPInvokeError() != 0)
                    {
                        throw Error("Directory enumeration failed");
                    }

                    return result;
                }

                var name = Marshal.PtrToStringUTF8(entry + (Mac ? 21 : 19))!;
                if (name is not ("." or ".."))
                {
                    result.Add(name);
                    if (result.Count > 100_000)
                    {
                        throw new IOException("Directory enumeration exceeds 100000 entries.");
                    }
                }
            }
        }
        finally
        {
            Native.closedir(stream);
        }
    }

    public bool Exists(string name)
    {
        var result = Native.faccessat(Fd, name, 0, Mac ? 0x20 : 0x100);
        if (result == 0)
        {
            return true;
        }

        if (Marshal.GetLastPInvokeError() == Missing)
        {
            return false;
        }

        throw Error("Cannot inspect staging entry");
    }

    public bool RegularEntryExists(string name)
    {
        using var handle = OpenEntry(name, allowMissing: true);
        if (handle is null)
        {
            return false;
        }

        _ = IsDirectory(handle);
        return true;
    }

    public bool IsDirectory(string name)
    {
        using var handle = OpenEntry(name);
        return IsDirectory(handle);
    }

    private static bool IsDirectory(SafeFileHandle handle)
    {
        var (type, _) = Stat(handle);
        if (type is not (0x8000 or 0x4000))
        {
            throw new IOException(
                "Source or staging path contains a nonregular file (symlink, device, socket or FIFO)."
            );
        }

        return type == 0x4000;
    }

    public (bool Directory, string Identity) EntryIdentity(string name)
    {
        using var handle = OpenEntry(name);
        var (type, identity) = Stat(handle);
        if (type is not (0x8000 or 0x4000))
        {
            throw new IOException("Completed payload contains a nonregular entry.");
        }

        return (type == 0x4000, identity[..identity.IndexOf(':', identity.IndexOf(':') + 1)]);
    }

    public string DirectoryIdentity
    {
        get
        {
            var identity = Stat(_handle).Identity;
            return identity[..identity.IndexOf(':', identity.IndexOf(':') + 1)];
        }
    }

    public void RequireWritable()
    {
        if (Native.faccessat(Fd, ".", 3, Mac ? 0x10 : 0x200) != 0)
        {
            throw Error("Completed storage directory is not writable/traversable by Proxyarr");
        }
    }

    public string FileIdentity(string name)
    {
        using var handle = OpenEntry(name);
        var (type, identity) = Stat(handle);
        if (type != 0x8000)
        {
            throw new IOException("Source contains a nonregular file.");
        }

        return identity;
    }

    private SafeFileHandle OpenEntry(string name) => OpenEntry(name, allowMissing: false)!;

    private SafeFileHandle? OpenEntry(string name, bool allowMissing)
    {
        var fd = Native.openat(Fd, name, NoFollow | CloseExec | NonBlock, 0);
        if (fd < 0)
        {
            if (allowMissing && Marshal.GetLastPInvokeError() == Missing)
            {
                return null;
            }

            throw Error("Cannot open source/staging entry without following links");
        }

        return new SafeFileHandle(fd, ownsHandle: true);
    }

    private static (int Type, string Identity) Stat(SafeFileHandle handle)
    {
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            if (Native.fstat(handle.DangerousGetHandle().ToInt32(), buffer) != 0)
            {
                throw Error("Cannot stat staging source");
            }

            var mode = Mac
                ? (ushort)Marshal.ReadInt16(buffer, 4)
                : Marshal.ReadInt32(
                    buffer,
                    RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 16 : 24
                );
            var device = Mac ? (uint)Marshal.ReadInt32(buffer) : (ulong)Marshal.ReadInt64(buffer);
            var inode = Marshal.ReadInt64(buffer, 8);
            var size = Marshal.ReadInt64(buffer, Mac ? 96 : 48);
            var modified = Marshal.ReadInt64(buffer, Mac ? 48 : 88);
            var nanos = Marshal.ReadInt64(buffer, Mac ? 56 : 96);
            return (mode & 0xf000, $"{device}:{inode}:{size}:{modified}:{nanos}");
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public void Link(string name, UnixDirectory destination, string target, string identity)
    {
        if (FileIdentity(name) != identity)
        {
            throw new IOException("Source changed before hardlink creation.");
        }

        if (Native.linkat(Fd, name, destination.Fd, target, 0) != 0)
        {
            throw Error(
                "Hardlink creation failed; check the shared filesystem/mount and run SABnzbd, Proxyarr and Arr under the same UID"
            );
        }

        if (destination.FileIdentity(target) != identity || FileIdentity(name) != identity)
        {
            destination.Unlink(target);
            throw new IOException("Source substituted/changed during hardlink creation.");
        }
    }

    public void WriteNew(string name, string value)
    {
        var fd = CreateEntry(name, 1 | Create | Exclusive | NoFollow | CloseExec);
        if (fd < 0)
        {
            throw Error("Cannot create durable staging receipt");
        }

        using var handle = new SafeFileHandle(fd, ownsHandle: true);
        RandomAccess.Write(handle, Encoding.UTF8.GetBytes(value), 0);
        if (Native.fsync(fd) != 0)
        {
            throw Error("Cannot flush staging receipt");
        }

        Sync();
    }

    public string? ReadOptional(string name)
    {
        if (!Exists(name))
        {
            return null;
        }

        using var handle = OpenEntry(name);
        if (Stat(handle).Type != 0x8000 || RandomAccess.GetLength(handle) > 16_384)
        {
            throw new IOException("Invalid staging marker.");
        }

        var bytes = new byte[16_385];
        var count = 0;
        while (count < bytes.Length)
        {
            var read = RandomAccess.Read(handle, bytes.AsSpan(count), count);
            if (read == 0)
            {
                break;
            }

            count += read;
        }

        if (count > 16_384)
        {
            throw new IOException("Staging marker changed/exceeded its size bound.");
        }

        return Encoding.UTF8.GetString(bytes, 0, count);
    }

    public IDisposable CreateLease(string name)
    {
        var fd = CreateEntry(name, 2 | Create | NoFollow | CloseExec);
        if (fd < 0)
        {
            throw Error("Cannot open staging lease");
        }

        var handle = new SafeFileHandle(fd, ownsHandle: true);
        if (Stat(handle).Type != 0x8000 || Native.flock(fd, 2 | 4) != 0)
        {
            handle.Dispose();
            throw new IOException(
                "Staging/database is already owned by another Proxyarr process, or its lock is unsafe."
            );
        }

        return handle;
    }

    /// <summary>Darwin arm64 passes openat's variadic mode on the stack, after the eight argument registers.</summary>
    private int CreateEntry(string name, int flags) =>
        Mac && RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? Native.openat_arm64(Fd, name, flags, 0, 0, 0, 0, 0, 0x1a4)
            : Native.openat(Fd, name, flags, 0x1a4);

    public void MoveIntoEmptyDirectory(string name, UnixDirectory destination, string target)
    {
        if (destination.Names().Count != 0)
        {
            throw new IOException("Quarantine directory is not empty; refusing to move original.");
        }

        if (Native.renameat(Fd, name, destination.Fd, target) != 0)
        {
            throw Error("Cannot quarantine completed storage");
        }

        destination.Sync();
        Sync();
    }

    public void Unlink(string name)
    {
        if (Native.unlinkat(Fd, name, 0) != 0 && Marshal.GetLastPInvokeError() != Missing)
        {
            throw Error("Cannot unlink owned staging file");
        }
    }

    public bool SameDirectory(UnixDirectory other) => DirectoryIdentity == other.DirectoryIdentity;

    public bool RemoveEmpty(string name, UnixDirectory expected, bool keepNonempty = false)
    {
        using var directory = Child(name);
        if (!directory.SameDirectory(expected))
        {
            throw new IOException("Directory substituted before removal.");
        }

        var result = Native.unlinkat(Fd, name, Mac ? 0x80 : 0x200);
        var error = Marshal.GetLastPInvokeError();
        if (result == 0 || error == Missing)
        {
            return true;
        }

        if (keepNonempty && (error == 17 || error == (Mac ? 66 : 39)))
        {
            return false;
        }

        throw Error("Cannot remove owned staging directory");
    }

    public void RemoveTree(
        string name,
        int depth = 0,
        UnixDirectory? expected = null,
        string? keepLast = null
    )
    {
        if (depth > 80)
        {
            throw new IOException("Owned staging cleanup exceeded maximum depth.");
        }

        using var directory = Child(name);
        if (expected is not null && !directory.SameDirectory(expected))
        {
            throw new IOException("Owned staging directory substituted before cleanup.");
        }

        foreach (var child in directory.Names().Where(child => child != keepLast))
        {
            var fd = Native.openat(directory.Fd, child, DirectoryFlag | NoFollow | CloseExec, 0);
            if (fd >= 0)
            {
                using var handle = new SafeFileHandle(fd, ownsHandle: true);
                directory.RemoveTree(child, depth + 1);
            }
            else
            {
                directory.Unlink(child);
            }
        }

        if (keepLast is not null)
        {
            directory.Sync();
            directory.Unlink(keepLast);
            directory.Sync();
        }

        RemoveEmpty(name, directory);
    }

    public void Sync()
    {
        if (Native.fsync(Fd) != 0)
        {
            throw Error("Cannot flush staging directory");
        }
    }

    public void Dispose() => _handle.Dispose();

    private static IOException Error(string operation) =>
        new($"{operation}: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}.");

    private static class Native
    {
        [DllImport("libc")]
        internal static extern uint geteuid();

        [DllImport("libc", SetLastError = true)]
        internal static extern int open(string path, int flags);

        [DllImport("libc", SetLastError = true)]
        internal static extern int openat(int fd, string path, int flags, int mode);

        [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
        internal static extern int openat_arm64(
            int fd,
            string path,
            int flags,
            long pad1,
            long pad2,
            long pad3,
            long pad4,
            long pad5,
            int mode
        );

        [DllImport("libc", SetLastError = true)]
        internal static extern int mkdirat(int fd, string path, int mode);

        [DllImport("libc", SetLastError = true)]
        internal static extern int linkat(
            int oldfd,
            string oldpath,
            int newfd,
            string newpath,
            int flags
        );

        [DllImport("libc", SetLastError = true)]
        internal static extern int unlinkat(int fd, string path, int flags);

        [DllImport("libc", SetLastError = true)]
        internal static extern int renameat(int oldfd, string oldpath, int newfd, string newpath);

        [DllImport("libc", SetLastError = true)]
        internal static extern int fstat(int fd, IntPtr buffer);

        [DllImport("libc", SetLastError = true)]
        internal static extern int faccessat(int fd, string path, int mode, int flags);

        [DllImport("libc", SetLastError = true)]
        internal static extern int flock(int fd, int operation);

        [DllImport("libc", SetLastError = true)]
        internal static extern int fsync(int fd);

        [DllImport("libc", SetLastError = true)]
        internal static extern IntPtr fdopendir(int fd);

        [DllImport("libc", SetLastError = true)]
        internal static extern IntPtr readdir(IntPtr stream);

        [DllImport("libc", SetLastError = true)]
        internal static extern int closedir(IntPtr stream);
    }
}
