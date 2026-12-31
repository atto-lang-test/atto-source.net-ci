// The whole class library of a native actor image: only the types the C#
// compiler and .NET's native compiler insist on. Leaving out the real one is
// what keeps the .NET runtime, its heap and its threads out of the image.
// Generated actor code can use nothing but integers, pointers and constant text.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace System
{
    public class Object { }
    public abstract class ValueType { }
    public abstract class Enum : ValueType { }
    public struct Void { }
    public struct Boolean { }
    public struct Char { }
    public struct SByte { }
    public struct Byte { }
    public struct Int16 { }
    public struct UInt16 { }
    public struct Int32 { }
    public struct UInt32 { }
    public struct Int64 { }
    public struct UInt64 { }
    public struct IntPtr { }
    public struct UIntPtr { }
    public struct Single { }
    public struct Double { }
    public class String { public readonly int Length; }
    public abstract class Array { }
    public abstract class Delegate { }
    public abstract class MulticastDelegate : Delegate { }
    public class Attribute { }
    public class Type { }
    public class Exception { }
    public struct Nullable<T> where T : struct { }
    public struct RuntimeTypeHandle { }
    public struct RuntimeMethodHandle { }
    public struct RuntimeFieldHandle { }
    public enum AttributeTargets { All = 0x7fff }

    public sealed class AttributeUsageAttribute : Attribute
    {
        public AttributeUsageAttribute(AttributeTargets targets) { }
        public bool AllowMultiple { get; set; }
        public bool Inherited { get; set; }
    }

    public class ParamArrayAttribute : Attribute { }

    /// <summary>Only what a <c>"..."u8</c> constant needs. The array constructors are never called.</summary>
    public readonly unsafe ref struct ReadOnlySpan<T>
    {
        private readonly void* _pointer;
        private readonly int _length;
        public ReadOnlySpan(void* pointer, int length) { _pointer = pointer; _length = length; }
        public ReadOnlySpan(T[] array) { _pointer = null; _length = 0; }
        public ReadOnlySpan(T[] array, int start, int length) { _pointer = null; _length = 0; }
        public int Length => _length;
        public byte* Pointer => (byte*)_pointer;
    }
}

namespace System.Runtime.InteropServices
{
    public sealed class UnmanagedCallersOnlyAttribute : Attribute
    {
        public string EntryPoint;
        public Type[] CallConvs;
    }

    public enum LayoutKind { Sequential = 0 }

    public sealed class StructLayoutAttribute : Attribute
    {
        public StructLayoutAttribute(LayoutKind kind) { }
    }
}

namespace System.Runtime.CompilerServices
{
    public class RuntimeHelpers { }
    public static class RuntimeFeature { public const string UnmanagedSignatureCallingConvention = "UnmanagedSignatureCallingConvention"; }
    public class CallConvCdecl { }
    public class CallConvSuppressGCTransition { }
    public sealed class IsReadOnlyAttribute : Attribute { }
    public sealed class IsByRefLikeAttribute : Attribute { }
}

namespace Atto.Generated
{
    /// <summary>
    /// What the program lets an actor do in one turn. Mirrors ActorImageV1.Host.
    /// Zero is success; after anything else the actor returns at once.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct AttoActorHost
    {
        public delegate* unmanaged[Cdecl, SuppressGCTransition]<void*, long, long, long*, int> AddInt64;
    }
}
