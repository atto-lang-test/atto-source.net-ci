using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;

namespace Ores.Net.Runtime.Deploy;

/// <summary>
/// One source actor version compiled to a loadable CIL image, plus the
/// identities a hot upgrade compares. <see cref="ImageId"/> is a SHA-256 over
/// the image bytes and all of that metadata, and is checked again on load, so
/// it detects corruption. It is not a signature and says nothing about who
/// built the image: load only images from a trusted compiler.
/// </summary>
public sealed class ActorGenerationImageV1
{
    /// <summary>Type and method every compiled actor image exports.</summary>
    public const string EntryTypeName = "AttoActorGeneration";
    public const string EntryMethodName = "Dispatch";

    private readonly byte[] _image;
    private readonly OresVmHost.ActorStateField[] _fields;

    public ActorGenerationImageV1(byte[] image, string stateDescriptor, string protocolCanonical,
        string controlCanonical, OresVmHost.ActorStateField[] fields,
        IReadOnlySet<string> constantInitialized)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(constantInitialized);
        _image = (byte[])image.Clone();
        _fields = (OresVmHost.ActorStateField[])fields.Clone();
        StateDescriptor = stateDescriptor ?? throw new ArgumentNullException(nameof(stateDescriptor));
        ProtocolCanonical = protocolCanonical ?? throw new ArgumentNullException(nameof(protocolCanonical));
        ControlCanonical = controlCanonical ?? throw new ArgumentNullException(nameof(controlCanonical));
        ConstantInitialized = new HashSet<string>(constantInitialized, StringComparer.Ordinal);
        LayoutIdentity = ActorCodeRouteV1.LayoutIdentityOf(stateDescriptor, _fields)
            ?? throw new ArgumentException("state descriptor is not canonical", nameof(stateDescriptor));
        ImageId = ComputeId();
    }

    public string ImageId { get; }
    public string StateDescriptor { get; }
    public string LayoutIdentity { get; }
    public string ProtocolCanonical { get; }
    public string ControlCanonical { get; }
    public IReadOnlySet<string> ConstantInitialized { get; }
    public byte[] ImageBytes() => (byte[])_image.Clone();
    public OresVmHost.ActorStateField[] Fields() => (OresVmHost.ActorStateField[])_fields.Clone();

    private string ComputeId()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(ReadOnlySpan<byte> part)
        {
            Span<byte> length = stackalloc byte[sizeof(int)];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(length, part.Length);
            hash.AppendData(length);
            hash.AppendData(part);
        }
        Add("atto.net.actor.image.v1"u8);
        Add(_image);
        foreach (var text in new[] { StateDescriptor, ProtocolCanonical, ControlCanonical })
            Add(Encoding.UTF8.GetBytes(text));
        foreach (var field in _fields)
            Add(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture,
                $"{(int)field.Kind}:{field.Int64Default}:{(field.BooleanDefault ? 1 : 0)}")));
        foreach (var name in ConstantInitialized.Order(StringComparer.Ordinal))
            Add(Encoding.UTF8.GetBytes(name));
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>
    /// Load into a private collectible context. JIT hosts only: NativeAOT has
    /// no runtime code loading, so versions there are linked ahead of time.
    /// </summary>
    [RequiresUnreferencedCode("Loads a compiled actor image that trimming cannot see.")]
    public LoadedActorGenerationV1 Load(string expectedImageId)
    {
        if (!RuntimeFeature.IsDynamicCodeSupported)
            throw new PlatformNotSupportedException("compiled actor images need a JIT host");
        if (!string.Equals(expectedImageId, ImageId, StringComparison.Ordinal))
            throw new InvalidOperationException("actor image does not match the expected image id");
        var context = new AssemblyLoadContext("atto-actor-" + ImageId[..12], isCollectible: true);
        try
        {
            using var stream = new MemoryStream(_image, writable: false);
            var entry = context.LoadFromStream(stream).GetType(EntryTypeName, throwOnError: true)!
                .GetMethod(EntryMethodName, BindingFlags.Public | BindingFlags.Static,
                    [typeof(OresVmHost.ActorDispatchScope)])
                ?? throw new InvalidOperationException("actor image has no dispatch entry");
            var dispatch = entry.CreateDelegate<Func<OresVmHost.ActorDispatchScope, long>>();
            return new LoadedActorGenerationV1(context, new ActorCodeGenerationV1(ImageId,
                StateDescriptor, LayoutIdentity, ProtocolCanonical, ControlCanonical, dispatch,
                Fields(), ConstantInitialized));
        }
        catch
        {
            context.Unload();
            throw;
        }
    }
}

/// <summary>
/// A loaded image and its private load context. Call <see cref="Unload"/>
/// after the version is retired and its code lease has drained. Unloading is
/// cooperative: the runtime frees the code only once nothing references the
/// generation, so an early call cannot pull code from under a running actor.
/// </summary>
public sealed class LoadedActorGenerationV1
{
    private readonly object _gate = new();
    private AssemblyLoadContext? _context;
    private ActorCodeGenerationV1? _generation;

    internal LoadedActorGenerationV1(AssemblyLoadContext context, ActorCodeGenerationV1 generation)
    {
        _context = context;
        _generation = generation;
        Context = new WeakReference(context);
    }

    /// <summary>Turns dead once the code has actually been freed.</summary>
    public WeakReference Context { get; }

    public ActorCodeGenerationV1 Generation
    {
        get
        {
            lock (_gate)
                return _generation ?? throw new ObjectDisposedException(nameof(LoadedActorGenerationV1));
        }
    }

    /// <summary>Drop this handle's references and start the unload. Repeat calls do nothing.</summary>
    public void Unload()
    {
        AssemblyLoadContext? context;
        lock (_gate)
        {
            context = _context;
            _context = null;
            _generation = null;
        }
        context?.Unload();
    }
}
