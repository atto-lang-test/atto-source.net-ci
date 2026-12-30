using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace Ores.Net.Runtime.Http;

/// <summary>Trusted launch snapshot for the bounded source CLI profile.
/// Application arguments after the separator cannot grant file authority.
/// The granted objects are exact regular paths opened without following
/// symbolic links in any component.</summary>
public static class SourceProcessLaunch
{
    private sealed record LaunchPolicy(string Root, string[] Arguments, HashSet<string> Allowed, HashSet<string> Denied);
    private static readonly Lazy<LaunchPolicy> Policy = new(ParseLaunch);
    public static long ArgumentCount => Policy.Value.Arguments.LongLength;
    public static string Argument(long index) => index >= 0 && index < ArgumentCount
        ? Policy.Value.Arguments[(int)index] : throw new IndexOutOfRangeException("process argument index");

    private static LaunchPolicy ParseLaunch()
    {
        string root = Directory.GetCurrentDirectory();
        string[] arguments = Environment.GetCommandLineArgs()[1..];
        int separator = Array.IndexOf(arguments, "--");
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        var denied = new HashSet<string>(StringComparer.Ordinal);
        if (separator < 0) return new(root, arguments, allowed, denied);
        for (int at = 0; at < separator; at++)
        {
            string option = arguments[at];
            string flag, scope;
            int equals = option.IndexOf('=');
            if (equals >= 0)
            {
                flag = option[..equals];
                scope = option[(equals + 1)..];
            }
            else
            {
                flag = option;
                if (++at >= separator) throw new ArgumentException("A read grant requires an exact path");
                scope = arguments[at];
            }
            HashSet<string> destination = flag switch
            {
                "--allow-read" => allowed,
                "--deny-read" => denied,
                _ => throw new ArgumentException("Unsupported source CLI launcher permission option")
            };
            foreach (string path in scope.Split(','))
                destination.Add(Normalize(path, root));
        }
        return new(root, arguments[(separator + 1)..], allowed, denied);
    }

    private static string Normalize(string path, string root)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length is < 1 or > 4096 || path.Contains('\0') || path.Split('/').Contains("..", StringComparer.Ordinal))
            throw new UnauthorizedAccessException("Invalid source file path");
        return Path.GetFullPath(path, root);
    }

    internal static string AuthorizeRead(string path)
    {
        LaunchPolicy policy = Policy.Value;
        string authorized = Normalize(path, policy.Root);
        if (!policy.Allowed.Contains(authorized) || policy.Denied.Contains(authorized))
            throw new UnauthorizedAccessException("Source file read was not granted");
        return authorized;
    }
}

/// <summary>Descriptor-relative regular-file access for exact source grants.
/// File handles remain runtime-owned and no raw descriptor reaches a guest.</summary>
internal static unsafe partial class SourceReadFile
{
    internal readonly record struct Identity(ulong Device, ulong Inode);

    internal static SafeFileHandle Open(string path, out Identity identity)
    {
        string authorized = SourceProcessLaunch.AuthorizeRead(path);
        bool darwin = OperatingSystem.IsMacOS();
        if (!darwin && !OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Source file admission requires POSIX descriptors");
        int directory = darwin ? 0x100000 : 0x10000;
        int nofollow = darwin ? 0x100 : 0x20000;
        int nonblock = darwin ? 0x4 : 0x800;
        int cloexec = darwin ? 0x1000000 : 0x80000;
        string[] parts = authorized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Length > 128) throw new UnauthorizedAccessException("Invalid source file path");
        SafeFileHandle current = OpenAtChecked(-1, "/", directory | nofollow | cloexec);
        try
        {
            for (int at = 0; at < parts.Length - 1; at++)
            {
                SafeFileHandle next = OpenAtChecked(current.DangerousGetHandle().ToInt32(), parts[at], directory | nofollow | cloexec);
                current.Dispose();
                current = next;
            }
            SafeFileHandle file = OpenAtChecked(current.DangerousGetHandle().ToInt32(), parts[^1], nofollow | nonblock | cloexec);
            try
            {
                identity = Identify(file);
                return file;
            }
            catch { file.Dispose(); throw; }
        }
        finally { current.Dispose(); }
    }

    private static SafeFileHandle OpenAtChecked(int directory, string component, int flags)
    {
        int fd = OpenAt(directory, component, flags);
        if (fd < 0) throw new IOException("Unable to open an authorized source file component");
        return new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
    }

    internal static Identity Identify(SafeFileHandle handle)
    {
        // These are the platform stat ABI layouts for the source CLI profile.
        // Unsupported architectures fail before inspecting the buffer.
        bool darwin = OperatingSystem.IsMacOS();
        Architecture architecture = RuntimeInformation.ProcessArchitecture;
        if (architecture is not (Architecture.X64 or Architecture.Arm64) ||
            (!darwin && !OperatingSystem.IsLinux()))
            throw new PlatformNotSupportedException("Unsupported source stat ABI");
        byte* data = stackalloc byte[256];
        if (Fstat(handle.DangerousGetHandle().ToInt32(), data) != 0)
            throw new IOException("Unable to inspect authorized source file");
        uint mode;
        ulong links, device;
        if (darwin)
        {
            device = *(uint*)data;
            mode = *(ushort*)(data + 4);
            links = *(ushort*)(data + 6);
        }
        else if (architecture == Architecture.X64)
        {
            device = *(ulong*)data;
            links = *(ulong*)(data + 16);
            mode = *(uint*)(data + 24);
        }
        else
        {
            device = *(ulong*)data;
            mode = *(uint*)(data + 16);
            links = *(uint*)(data + 20);
        }
        if ((mode & 0xF000) != 0x8000 || links != 1)
            throw new UnauthorizedAccessException("Source read requires a regular singly linked file");
        return new Identity(device, *(ulong*)(data + 8));
    }

    [LibraryImport("libc", EntryPoint = "openat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int OpenAt(int directory, string path, int flags);
    [LibraryImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static partial int Fstat(int file, byte* data);
}
