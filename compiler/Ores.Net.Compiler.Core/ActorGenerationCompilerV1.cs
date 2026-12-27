using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using Ores.Net.Runtime;
using Ores.Net.Runtime.Deploy;

namespace Ores.Net.Compiler;

/// <summary>
/// Compiles one verified synchronous source actor to a loadable CIL image for
/// in-place hot upgrade. It accepts the same checked IR as
/// <see cref="ActorIncrementSourceEmitter"/> in its zero-argument form; the
/// hosted dispatch scope carries no payload, so typed mail is refused. Output
/// bytes are deterministic, and nothing is loaded or executed here.
/// </summary>
public static class ActorGenerationCompilerV1
{
    public static ActorGenerationImageV1 Compile(string source)
        => Compile(OresParser.InspectSynchronousActorIncrement(source));

    public static ActorGenerationImageV1 Compile(VerifiedActorIncrement method)
    {
        ArgumentNullException.ThrowIfNull(method);
        var schema = method.Schema;
        var layout = ActorStateLayoutPlan.FromSchema(schema);
        if (method.ScalarMailParameter is not null)
            throw new NotSupportedException("typed actor mail has no hosted dispatch payload yet");
        if (method.Delta != 1 || method.FieldIndex < 0 || method.FieldIndex >= schema.Fields.Count ||
            schema.Fields[method.FieldIndex].Name != method.FieldName ||
            schema.Fields[method.FieldIndex].Kind != ActorStateFieldKind.Int64)
            throw new InvalidOperationException("Unverified actor increment IR");

        var descriptor = new StringBuilder("atto.actor.state.v1|").Append(schema.ActorName).Append('|');
        var fields = new OresVmHost.ActorStateField[schema.Fields.Count];
        var initialized = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < fields.Length; i++)
        {
            var field = schema.Fields[i];
            var isInt = field.Kind == ActorStateFieldKind.Int64;
            // State block fields are assignable, and their grammar requires a
            // literal default, so every one is `mut` and constant-initialized.
            descriptor.Append(i.ToString(CultureInfo.InvariantCulture)).Append(':').Append(field.Name)
                .Append(isInt ? ":int:mut|" : ":bool:mut|");
            fields[i] = isInt
                ? new(OresVmHost.ActorStateScalarKind.Int64, Int64Default: field.Int64Default)
                : new(OresVmHost.ActorStateScalarKind.Boolean, BooleanDefault: field.BooleanDefault);
            initialized.Add(field.Name);
        }
        var image = new ActorGenerationImageV1(
            BuildImage(schema.ActorName, method.FieldIndex, method.Delta),
            descriptor.ToString(),
            $"atto.actor.protocol.v1|{schema.ActorName}|on_message()->int",
            $"atto.actor.control.v1|parent=runtime-root|child={schema.ActorName}"
                + "|emits=ready,stopped,panic|accepts=init,stop|restart=new-incarnation",
            fields, initialized);
        if (image.LayoutIdentity != layout.LayoutIdentity)
            throw new InvalidOperationException("actor image layout diverged from the state plan");
        return image;
    }

    /// <summary><c>static long Dispatch(ActorDispatchScope s) => s.AddInt64(field, delta);</c></summary>
    private static byte[] BuildImage(string actorName, int fieldIndex, long delta)
    {
        var metadata = new MetadataBuilder();
        var bodyStream = new BlobBuilder();
        var bodies = new MethodBodyStreamEncoder(bodyStream);
        var name = metadata.GetOrAddString("Atto.Actor." + actorName);
        var seed = SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture,
            $"atto.net.actor.cil.v1|{actorName}|{fieldIndex}|{delta}")));
        metadata.AddModule(0, name, metadata.GetOrAddGuid(new Guid(seed.AsSpan(0, 16))), default, default);
        metadata.AddAssembly(name, new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.None);

        // The public facade, not the private core library this compiler runs on.
        var core = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"),
            typeof(object).Assembly.GetName().Version!, default,
            metadata.GetOrAddBlob(new byte[] { 0xb0, 0x3f, 0x5f, 0x7f, 0x11, 0xd5, 0x0a, 0x3a }), 0, default);
        var runtime = Reference(metadata, typeof(OresVmHost).Assembly.GetName());
        var systemObject = metadata.AddTypeReference(core,
            metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
        var host = metadata.AddTypeReference(runtime,
            metadata.GetOrAddString("Ores.Net.Runtime"), metadata.GetOrAddString(nameof(OresVmHost)));
        var scope = metadata.AddTypeReference(host, default,
            metadata.GetOrAddString(nameof(OresVmHost.ActorDispatchScope)));

        var addSignature = new BlobBuilder();
        new BlobEncoder(addSignature).MethodSignature(isInstanceMethod: true).Parameters(2,
            returns => returns.Type().Int64(),
            parameters => { parameters.AddParameter().Type().Int32(); parameters.AddParameter().Type().Int64(); });
        var add = metadata.AddMemberReference(scope,
            metadata.GetOrAddString(nameof(OresVmHost.ActorDispatchScope.AddInt64)),
            metadata.GetOrAddBlob(addSignature));

        var il = new InstructionEncoder(new BlobBuilder());
        il.LoadArgument(0);
        il.LoadConstantI4(fieldIndex);
        il.LoadConstantI8(delta);
        il.OpCode(ILOpCode.Callvirt);
        il.Token(add);
        il.OpCode(ILOpCode.Ret);
        var body = bodies.AddMethodBody(il, maxStack: 3);

        var dispatchSignature = new BlobBuilder();
        new BlobEncoder(dispatchSignature).MethodSignature().Parameters(1,
            returns => returns.Type().Int64(),
            parameters => parameters.AddParameter().Type().Type(scope, isValueType: false));
        var dispatch = metadata.AddMethodDefinition(
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            MethodImplAttributes.IL, metadata.GetOrAddString(ActorGenerationImageV1.EntryMethodName),
            metadata.GetOrAddBlob(dispatchSignature), body, MetadataTokens.ParameterHandle(1));
        metadata.AddTypeDefinition(default, default, metadata.GetOrAddString("<Module>"), default,
            MetadataTokens.FieldDefinitionHandle(1), dispatch);
        metadata.AddTypeDefinition(
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            default, metadata.GetOrAddString(ActorGenerationImageV1.EntryTypeName), systemObject,
            MetadataTokens.FieldDefinitionHandle(1), dispatch);

        var output = new BlobBuilder();
        new ManagedPEBuilder(
            new PEHeaderBuilder(imageCharacteristics: Characteristics.ExecutableImage | Characteristics.Dll),
            new MetadataRootBuilder(metadata), bodyStream,
            deterministicIdProvider: _ => BlobContentId.FromHash(seed)).Serialize(output);
        return output.ToArray();
    }

    private static AssemblyReferenceHandle Reference(MetadataBuilder metadata, AssemblyName assembly)
    {
        var token = assembly.GetPublicKeyToken();
        return metadata.AddAssemblyReference(metadata.GetOrAddString(assembly.Name!), assembly.Version!,
            default, token is { Length: > 0 } ? metadata.GetOrAddBlob(token) : default, 0, default);
    }
}
