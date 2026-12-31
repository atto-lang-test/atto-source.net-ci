using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Ores.Net.Runtime.Deploy;

/// <summary>
/// One source actor compiled ahead of time into its own native shared library,
/// loaded into a running program to upgrade its actors (atto-spec ch. 27,
/// section 3.0). Loading compiles nothing, so it works under NativeAOT and
/// without a JIT.
///
/// <para>The image has no .NET runtime, garbage collector or thread of its
/// own. It never sees a managed reference: it changes actor state only through
/// the host functions it is handed for one turn, which run the same checks as
/// code linked into the program.</para>
///
/// <para>The SHA-256 the operator names proves which image it is, not that it
/// is safe. An image is trusted code with the authority of the process. Tenant
/// code must not be loaded this way.</para>
///
/// <para>The library stays loaded while any route, cohort or caller can still
/// reach the generation, and is unloaded by the garbage collector after that.
/// There is no manual unload, so code cannot be unloaded under a live
/// actor.</para>
/// </summary>
public sealed class ActorImageV1
{
    /// <summary>First line of an image's description. It names the whole contract, host functions included.</summary>
    public const string Header = "atto.net.actor.image.v1";
    /// <summary><c>const char *(int64_t *length)</c>: header, state, defaults, protocol, control; one line each.</summary>
    public const string DescribeSymbol = "atto_net_actor_image_describe_v1";
    /// <summary><c>int (const Host *host, void *turn, int64_t *reply)</c>: receive one message; 0 is success.</summary>
    public const string ReceiveSymbol = "atto_net_actor_image_receive_v1";

    private const int MaxBytes = 16 << 20;
    private const int MaxDescription = 1 << 16;
    private const int MaxFields = 16;

    /// <summary>Mirrors AttoActorHost in native/actor-image/System.cs.</summary>
    private unsafe struct Host
    {
        public delegate* unmanaged[Cdecl]<nint, long, long, long*, int> AddInt64;
    }

    private sealed class Turn(OresVmHost.ActorDispatchScope scope)
    {
        public readonly OresVmHost.ActorDispatchScope Scope = scope;
        public ExceptionDispatchInfo? Failure;
    }

    private static readonly unsafe Host* s_host = CreateHost();

    private readonly nint _library;
    private readonly unsafe delegate* unmanaged[Cdecl]<Host*, nint, long*, int> _receive;

    private unsafe ActorImageV1(nint library, nint receive)
    {
        _library = library;
        _receive = (delegate* unmanaged[Cdecl]<Host*, nint, long*, int>)receive;
    }

    ~ActorImageV1() => NativeLibrary.Free(_library);

    /// <summary>
    /// Load the image at <paramref name="path"/>, or throw
    /// <see cref="InvalidDataException"/> before any actor changes. Pass the
    /// result to <see cref="ActorCodeRouteV1.Upgrade"/> or a cohort. File reads
    /// and writes are asynchronous; mapping the small library is not.
    /// </summary>
    /// <param name="path">The file scripts/build-actor-image.sh wrote.</param>
    /// <param name="expectedSha256">Its SHA-256 in lowercase hexadecimal.</param>
    /// <param name="cancellation">Stops before the library is loaded.</param>
    public static async Task<ActorCodeGenerationV1> LoadAsync(string path, string expectedSha256,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(expectedSha256);
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("actor images are built for Linux and macOS only");
        var bytes = await ReadBoundedAsync(path, cancellation).ConfigureAwait(false);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (!string.Equals(sha256, expectedSha256, StringComparison.Ordinal))
            throw Refused($"SHA-256 is {sha256}, expected {expectedSha256}");
        if (IsCutElf(bytes)) throw Refused("not a native library for this system: the file is cut short");
        return Open(await LoadPrivateCopyAsync(bytes, cancellation).ConfigureAwait(false), sha256);
    }

    private static unsafe ActorCodeGenerationV1 Open(nint library, string sha256)
    {
        if (!NativeLibrary.TryGetExport(library, DescribeSymbol, out var describe) ||
            !NativeLibrary.TryGetExport(library, ReceiveSymbol, out var receive))
        {
            NativeLibrary.Free(library);
            throw Refused("not a v1 actor image");
        }
        // From here the finalizer frees the library, also when the image is refused.
        var image = new ActorImageV1(library, receive);
        long length;
        var text = ((delegate* unmanaged[Cdecl]<long*, byte*>)describe)(&length);
        if (text == null || length is < 1 or > MaxDescription) throw Refused("unreadable description");
        var description = Encoding.UTF8.GetString(text, (int)length);
        GC.KeepAlive(image);
        return Describe(description, sha256, image.Dispatch);
    }

    private static ActorCodeGenerationV1 Describe(string description, string sha256,
        Func<OresVmHost.ActorDispatchScope, long> dispatch)
    {
        var lines = description.Split('\n');
        if (lines.Length != 5 || lines[0] != Header) throw Refused("unknown description");
        var (state, defaults) = (lines[1].Split('|'), lines[2].Split(','));
        // atto.actor.state.v1|Name|0:field:int:mut|...|
        var count = state.Length - 3;
        if (count is < 1 or > MaxFields || state[0] != "atto.actor.state.v1" || state[^1].Length != 0 ||
            defaults.Length != count)
            throw Refused("unreadable state");
        var fields = new OresVmHost.ActorStateField[count];
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var parts = state[i + 2].Split(':');
            if (parts.Length != 4 || parts[0] != i.ToString(CultureInfo.InvariantCulture) || !names.Add(parts[1]))
                throw Refused($"unreadable state field {i}");
            fields[i] = (parts[2], defaults[i]) switch
            {
                ("int", var value) when long.TryParse(value, NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out var number)
                    => new(OresVmHost.ActorStateScalarKind.Int64, Int64Default: number),
                ("bool", "true" or "false")
                    => new(OresVmHost.ActorStateScalarKind.Boolean, BooleanDefault: defaults[i] == "true"),
                _ => throw Refused($"unreadable default of field {parts[1]}"),
            };
        }
        var layout = ActorCodeRouteV1.LayoutIdentityOf(lines[1], fields) ?? throw Refused("unreadable state");
        return new ActorCodeGenerationV1(sha256, lines[1], layout, lines[3], lines[4], dispatch, fields, names);
    }

    private unsafe long Dispatch(OresVmHost.ActorDispatchScope scope)
    {
        var turn = new Turn(scope);
        var handle = GCHandle.Alloc(turn);
        try
        {
            long reply;
            var status = _receive(s_host, GCHandle.ToIntPtr(handle), &reply);
            // A failed host call ends the turn even if the image ignored its status.
            turn.Failure?.Throw();
            return status == 0 ? reply : throw new InvalidOperationException("actor image reported a failure");
        }
        finally
        {
            handle.Free();
            GC.KeepAlive(this); // the library must outlive the call
        }
    }

    /// <summary>An exception must not unwind through native frames, so it waits in the turn.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int AddInt64(nint handle, long field, long delta, long* result)
    {
        var turn = (Turn)GCHandle.FromIntPtr(handle).Target!;
        if (turn.Failure is not null) return 1;
        try
        {
            *result = turn.Scope.AddInt64(checked((int)field), delta);
            return 0;
        }
        catch (Exception failure)
        {
            turn.Failure = ExceptionDispatchInfo.Capture(failure);
            return 1;
        }
    }

    private static unsafe Host* CreateHost()
    {
        var host = (Host*)NativeMemory.Alloc((nuint)sizeof(Host)); // lives as long as the process
        host->AddInt64 = &AddInt64;
        return host;
    }

    private static async Task<byte[]> ReadBoundedAsync(string path, CancellationToken cancellation)
    {
        using var file = File.OpenHandle(path, options: FileOptions.Asynchronous | FileOptions.SequentialScan);
        var bytes = new byte[65536];
        for (var length = 0; ;)
        {
            var read = await RandomAccess.ReadAsync(file, bytes.AsMemory(length), length, cancellation).ConfigureAwait(false);
            if (read == 0) return bytes[..length];
            length += read;
            if (length > MaxBytes) throw Refused($"larger than {MaxBytes} bytes");
            if (length == bytes.Length) Array.Resize(ref bytes, length * 2);
        }
    }

    /// <summary>
    /// Linux maps an ELF file without comparing its segments with the file's
    /// length, and then kills the process when it reads past the end.
    /// </summary>
    private static bool IsCutElf(ReadOnlySpan<byte> file)
    {
        if (!file.StartsWith("\u007fELF\u0002\u0001"u8)) return false; // not 64-bit little-endian ELF: the system decides
        if (file.Length < 64) return true;
        var table = BinaryPrimitives.ReadUInt64LittleEndian(file[32..]);
        int size = BinaryPrimitives.ReadUInt16LittleEndian(file[54..]), count = BinaryPrimitives.ReadUInt16LittleEndian(file[56..]);
        var length = (ulong)file.Length;
        if (size < 56 || table > length || (ulong)(size * count) > length - table) return true;
        for (var i = 0; i < count; i++)
        {
            var segment = file[((int)table + i * size)..];
            var offset = BinaryPrimitives.ReadUInt64LittleEndian(segment[8..]);
            if (offset > length || BinaryPrimitives.ReadUInt64LittleEndian(segment[32..]) > length - offset) return true;
        }
        return false;
    }

    /// <summary>Load exactly the checked bytes, so replacing the operator's file has no effect.</summary>
    private static async Task<nint> LoadPrivateCopyAsync(byte[] bytes, CancellationToken cancellation)
    {
        var folder = Directory.CreateTempSubdirectory("atto-actor-image-"); // only this user can open it
        try
        {
            var copy = Path.Combine(folder.FullName, "image");
            using (var file = File.OpenHandle(copy, FileMode.CreateNew, FileAccess.Write, options: FileOptions.Asynchronous))
                await RandomAccess.WriteAsync(file, bytes, 0, cancellation).ConfigureAwait(false);
            return NativeLibrary.Load(copy);
        }
        catch (Exception failure) when (failure is DllNotFoundException or BadImageFormatException)
        {
            throw Refused("not a native library for this system: " + failure.Message);
        }
        finally
        {
            folder.Delete(recursive: true); // the mapping does not need the file
        }
    }

    private static InvalidDataException Refused(string reason) => new("E_ACTOR_IMAGE_REFUSED: " + reason);
}
