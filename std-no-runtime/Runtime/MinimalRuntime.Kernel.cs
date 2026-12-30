using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

#pragma warning disable CS8500 // the runtime takes pointers to managed types by design

namespace Internal.Runtime
{
    internal struct MethodTable { }
}

namespace System.Runtime.CompilerServices
{
    // Helper class for unsafe pinning / raw-address access to the payload
    // of an arbitrary boxed object. ILC's GenericUnboxingThunk.EmitIL()
    // looks up this exact type + the `Data` field by name in SystemModule
    // (= OS for kernel, the app assembly for PE apps) via
    // `Context.SystemModule.GetKnownType("System.Runtime.CompilerServices",
    //  "RawData").GetField("Data")` (BoxedTypes.cs:451/544). Layout:
    // a single byte field places `Data` immediately after the inherited
    // Object header (m_pEEType @ 0), giving thunk emitters a `ref byte`
    // handle to the boxed value-type payload via `ldflda RawData::Data`.
    // Upstream copy lives at
    //   src/coreclr/nativeaot/Runtime.Base/src/System/Runtime/CompilerServices/RawData.cs
    internal class RawData
    {
        public byte Data;
    }
}

namespace System
{
    public unsafe class Object
    {
#pragma warning disable 169
        // The layout of object is a contract with the compiler. Field name
        // is `m_pEEType` (not `m_pMethodTable`) — NativeAOT ILC's
        // GenericUnboxingThunk.EmitIL() looks it up by exact name via
        // GetKnownField(Object, "m_pEEType"). Trips when generic
        // IEnumerator<T> from Iced (or any other lifted BCL with boxed
        // enumerators) lands a `Boxed_Enumerator<__Canon>.Dispose_Unbox()`
        // thunk into the compiled set.
        private IntPtr m_pEEType;
#pragma warning restore 169

        // Reference-equality default. Value types override with value comparison;
        // reference types where object-identity is the right semantic use as is.
        public virtual bool Equals(object obj) => ReferenceEquals(this, obj);

        // BCL's: a shallow copy of this object (std/Runtime/MemberwiseClone.cs).
        protected object MemberwiseClone() => SharpOS.Std.ObjectCloning.MemberwiseClone(this);

        // Address-derived hash. Stable because our GC is non-moving. Not cryptographic,
        // good enough for bucket selection. Value types override with value hashing.
        public virtual int GetHashCode()
        {
            object self = this;
            nint addr = *(nint*)&self;
            return (int)addr ^ (int)((long)addr >> 32);
        }

        /// <summary>
        /// A placeholder, because a type name needs metadata this runtime does
        /// not carry.
        /// </summary>
        /// <remarks>
        /// It used to return null, and that is the wrong answer to give: every
        /// caller writes `x.ToString()` expecting text, and a null travels
        /// quietly until something indexes it. A visible placeholder says "no
        /// name available" where an empty string would read as "no text".
        /// </remarks>
        public virtual string ToString() => "(object)";

        /// <summary>The exact type: its MethodTable (Type is that pointer here). Names: std Runtime/Type.Statics.cs.</summary>
        public Type GetType() => new RuntimeType(m_pEEType);

        public static bool Equals(object objA, object objB)
        {
            if (ReferenceEquals(objA, objB)) return true;
            if (objA == null || objB == null) return false;
            return objA.Equals(objB);
        }

        public static bool ReferenceEquals(object objA, object objB) => objA == objB;

        // The object's MethodTable as an EETypePtr. NativeAOT S.P.CoreLib
        // exposes this as an instance method on Object; Delegate/
        // MulticastDelegate use it for type-identity (InternalEqualTypes,
        // NewMulticastDelegate allocation). m_pEEType is the header word @0.
        internal EETypePtr GetEETypePtr() =>
            new EETypePtr((Internal.Runtime.MethodTable*)m_pEEType);
    }

    public struct Void { }

    // Primitive types. The recursive `<primitive> _value;` field is the BCL
    // convention — the compiler special-cases these types (their namespace
    // + name triggers intrinsic element-type flags in the MT) so the nested
    // self-reference is legal and gets laid out as the primitive's natural
    // size. The field lets us define `Equals(T)` / `GetHashCode()` bodies
    // that compare the raw value without going through Object.Equals
    // reference-equality on boxes.
    //
    // Only the subset that participates in IEquatable<T> dispatch through
    // our collection framework has the backing field + interface wired; the
    // rest stay shapeless until a caller needs them.

    public partial struct Boolean : IEquatable<bool>, IComparable<bool>, IComparable
    {
        private bool _value;
        public bool Equals(bool other) => _value == other;
        public override bool Equals(object obj) => obj is bool b && _value == b;
        public override int GetHashCode() => _value ? 1 : 0;
        public int CompareTo(bool other) => _value == other ? 0 : (!_value ? -1 : 1);
        public int CompareTo(object obj) => obj is bool b ? CompareTo(b) : 1;
        public override string ToString() => _value ? "True" : "False";
    }

    // Partial so the BCL-shaped statics (char.IsDigit, char.ToUpper, the
    // surrogate helpers) can live in shared std rather than being duplicated
    // per tier — see std-no-runtime/Char.Statics.cs.
    public partial struct Char : IEquatable<char>, IComparable<char>, IComparable
    {
        // Canonical BCL values.
        public const char MaxValue = (char)0xFFFF;
        public const char MinValue = (char)0x00;

        private char _value;
        public bool Equals(char other) => _value == other;
        public override bool Equals(object obj) => obj is char c && _value == c;
        public override int GetHashCode() => _value;
        public int CompareTo(char other) => _value - other;
        public int CompareTo(object obj) => obj is char c ? CompareTo(c) : 1;
        public override string ToString() => new string(new char[] { _value });
    }

    // Formatting (ToString overloads, IFormattable, ISpanFormattable) and the
    // IEEE classification statics of the numeric primitives live in
    // std-no-runtime/Number/Primitives.Formatting.cs, shared by both tiers.
    public partial struct SByte : IEquatable<sbyte>, IComparable<sbyte>, IComparable
    {
        public const sbyte MaxValue = (sbyte)0x7F;
        public const sbyte MinValue = unchecked((sbyte)0x80);

        private sbyte _value;
        public bool Equals(sbyte other) => _value == other;
        public override bool Equals(object obj) => obj is sbyte v && _value == v;
        public override int GetHashCode() => _value;
        public int CompareTo(sbyte other) => _value - other;
        public int CompareTo(object obj) => obj is sbyte v ? CompareTo(v) : 1;
    }

    public partial struct Byte : IEquatable<byte>, IComparable<byte>, IComparable
    {
        public const byte MaxValue = (byte)0xFF;
        public const byte MinValue = 0;

        private byte _value;
        public bool Equals(byte other) => _value == other;
        public override bool Equals(object obj) => obj is byte v && _value == v;
        public override int GetHashCode() => _value;
        public int CompareTo(byte other) => _value - other;
        public int CompareTo(object obj) => obj is byte v ? CompareTo(v) : 1;
    }

    public partial struct Int16 : IEquatable<short>, IComparable<short>, IComparable
    {
        public const short MaxValue = (short)0x7FFF;
        public const short MinValue = unchecked((short)0x8000);

        private short _value;
        public bool Equals(short other) => _value == other;
        public override bool Equals(object obj) => obj is short v && _value == v;
        public override int GetHashCode() => _value;
        public int CompareTo(short other) => _value - other;
        public int CompareTo(object obj) => obj is short v ? CompareTo(v) : 1;
    }

    public partial struct UInt16 : IEquatable<ushort>, IComparable<ushort>, IComparable
    {
        public const ushort MaxValue = (ushort)0xFFFF;
        public const ushort MinValue = 0;

        private ushort _value;
        public bool Equals(ushort other) => _value == other;
        public override bool Equals(object obj) => obj is ushort v && _value == v;
        public override int GetHashCode() => _value;
        public int CompareTo(ushort other) => _value - other;
        public int CompareTo(object obj) => obj is ushort v ? CompareTo(v) : 1;
    }

    public partial struct Int32 : IEquatable<int>, IComparable<int>, IComparable
    {
        public const int MaxValue = 0x7FFFFFFF;
        public const int MinValue = unchecked((int)0x80000000);

        private int _value;
        public bool Equals(int other) => _value == other;
        public override bool Equals(object obj) => obj is int v && _value == v;
        public override int GetHashCode() => _value;
        public int CompareTo(int other) => _value < other ? -1 : (_value > other ? 1 : 0);
        public int CompareTo(object obj) => obj is int v ? CompareTo(v) : 1;

        // Parse / TryParse: std-no-runtime/Number/Primitives.Parsing.Integer.cs (BCL port).
    }

    public partial struct UInt32 : IEquatable<uint>, IComparable<uint>, IComparable
    {
        public const uint MaxValue = 0xFFFFFFFFu;
        public const uint MinValue = 0u;

        private uint _value;
        public bool Equals(uint other) => _value == other;
        public override bool Equals(object obj) => obj is uint v && _value == v;
        public override int GetHashCode() => (int)_value;
        public int CompareTo(uint other) => _value < other ? -1 : (_value > other ? 1 : 0);
        public int CompareTo(object obj) => obj is uint v ? CompareTo(v) : 1;
    }

    public partial struct Int64 : IEquatable<long>, IComparable<long>, IComparable
    {
        public const long MaxValue = 0x7FFFFFFFFFFFFFFFL;
        public const long MinValue = unchecked((long)0x8000000000000000L);

        private long _value;
        public bool Equals(long other) => _value == other;
        public override bool Equals(object obj) => obj is long v && _value == v;
        public override int GetHashCode() => (int)_value ^ (int)(_value >> 32);
        public int CompareTo(long other) => _value < other ? -1 : (_value > other ? 1 : 0);
        public int CompareTo(object obj) => obj is long v ? CompareTo(v) : 1;

        // Parse / TryParse: std-no-runtime/Number/Primitives.Parsing.Integer.cs (BCL port).
    }

    public partial struct UInt64 : IEquatable<ulong>, IComparable<ulong>, IComparable
    {
        public const ulong MaxValue = 0xFFFFFFFFFFFFFFFFuL;
        public const ulong MinValue = 0uL;

        private ulong _value;
        public bool Equals(ulong other) => _value == other;
        public override bool Equals(object obj) => obj is ulong v && _value == v;
        public override int GetHashCode() => (int)_value ^ (int)(_value >> 32);
        public int CompareTo(ulong other) => _value < other ? -1 : (_value > other ? 1 : 0);
        public int CompareTo(object obj) => obj is ulong v ? CompareTo(v) : 1;
    }

    // IntPtr / UIntPtr = native-sized integer (8 bytes on x64, 4 on x86).
    // BCL defines explicit conversion operators (to/from int, long, void*)
    // which the C# compiler emits calls to whenever you cast. We give the
    // same operator surface so verbatim BCL code (Unsafe, Span, etc.) that
    // does `(IntPtr)someLong` or `(IntPtr)somePtr` compiles. The underlying
    // storage is a recursive `nint` — ILC special-cases primitives by
    // namespace+name, same trick as Int32._value.
    public readonly partial struct IntPtr
    {
        private readonly nint _value;

        public IntPtr(int value) { _value = (nint)value; }
        public IntPtr(long value) { _value = (nint)value; }
        public unsafe IntPtr(void* value) { _value = (nint)value; }

        public static readonly IntPtr Zero;

        public static unsafe int Size => sizeof(nint);

        public static IntPtr MaxValue => (IntPtr)long.MaxValue;
        public static IntPtr MinValue => (IntPtr)long.MinValue;

        public int ToInt32() => (int)_value;
        public long ToInt64() => (long)_value;
        public unsafe void* ToPointer() => (void*)_value;

        public static explicit operator IntPtr(int value) => new IntPtr(value);
        public static explicit operator IntPtr(long value) => new IntPtr(value);
        public static unsafe explicit operator IntPtr(void* value) => new IntPtr(value);
        public static explicit operator int(IntPtr value) => (int)value._value;
        public static explicit operator long(IntPtr value) => (long)value._value;
        public static unsafe explicit operator void*(IntPtr value) => (void*)value._value;

        public static bool operator ==(IntPtr value1, IntPtr value2) => value1._value == value2._value;
        public static bool operator !=(IntPtr value1, IntPtr value2) => value1._value != value2._value;

        public static IntPtr operator +(IntPtr pointer, int offset) => new IntPtr((long)(pointer._value + offset));
        public static IntPtr operator -(IntPtr pointer, int offset) => new IntPtr((long)(pointer._value - offset));
        public static IntPtr Add(IntPtr pointer, int offset) => pointer + offset;
        public static IntPtr Subtract(IntPtr pointer, int offset) => pointer - offset;

        public override bool Equals(object obj) => obj is IntPtr p && p._value == _value;
        public override int GetHashCode() => (int)_value ^ (int)(_value >> 32);
    }

    public readonly partial struct UIntPtr
    {
        private readonly nuint _value;

        public UIntPtr(uint value) { _value = (nuint)value; }
        public UIntPtr(ulong value) { _value = (nuint)value; }
        public unsafe UIntPtr(void* value) { _value = (nuint)value; }

        public static readonly UIntPtr Zero;

        public static unsafe int Size => sizeof(nuint);

        public static UIntPtr MaxValue => (UIntPtr)ulong.MaxValue;
        public static UIntPtr MinValue => (UIntPtr)0UL;

        public uint ToUInt32() => (uint)_value;
        public ulong ToUInt64() => (ulong)_value;
        public unsafe void* ToPointer() => (void*)_value;

        public static explicit operator UIntPtr(uint value) => new UIntPtr(value);
        public static explicit operator UIntPtr(ulong value) => new UIntPtr(value);
        public static unsafe explicit operator UIntPtr(void* value) => new UIntPtr(value);
        public static explicit operator uint(UIntPtr value) => (uint)value._value;
        public static explicit operator ulong(UIntPtr value) => (ulong)value._value;
        public static unsafe explicit operator void*(UIntPtr value) => (void*)value._value;

        public static bool operator ==(UIntPtr value1, UIntPtr value2) => value1._value == value2._value;
        public static bool operator !=(UIntPtr value1, UIntPtr value2) => value1._value != value2._value;

        public static UIntPtr operator +(UIntPtr pointer, int offset) => new UIntPtr((ulong)(pointer._value + (nuint)offset));
        public static UIntPtr operator -(UIntPtr pointer, int offset) => new UIntPtr((ulong)(pointer._value - (nuint)offset));
        public static UIntPtr Add(UIntPtr pointer, int offset) => pointer + offset;
        public static UIntPtr Subtract(UIntPtr pointer, int offset) => pointer - offset;

        public override bool Equals(object obj) => obj is UIntPtr p && p._value == _value;
        public override int GetHashCode() => (int)_value ^ (int)(_value >> 32);
    }
    // Single / Double MUST carry the recursive `_value` instance field — the
    // same BCL convention as Int32/Boolean/Char. Without it the struct is an
    // empty (1-byte) type, so ILC mis-sizes its box: `box (double)x` allocates
    // a box too small for the 8-byte value, and writing the value overruns it
    // into the next heap object's header (surfaced step131 as a heap corruptor
    // in string.Format {0:F2} → bad MT 0xFFFFFFFF00000000). The field gives the
    // type its true 4/8-byte size so the box is correct. Bit patterns of the
    // constants match dotnet/runtime; NaN / Infinity are IEEE-754 const-foldable.
    public partial struct Single
    {
#pragma warning disable 169
        private float _value;
#pragma warning restore 169

        public const float MinValue = -3.40282347E+38F;
        public const float MaxValue = 3.40282347E+38F;
        public const float Epsilon = 1.401298E-45F;
        public const float PositiveInfinity = (float)1.0 / (float)0.0;
        public const float NegativeInfinity = (float)-1.0 / (float)0.0;
        public const float NaN = (float)0.0 / (float)0.0;
    }

    public partial struct Double
    {
        private double _value;

        public const double MinValue = -1.7976931348623157E+308;
        public const double MaxValue = 1.7976931348623157E+308;
        public const double Epsilon = 4.9406564584124654E-324;
        public const double PositiveInfinity = 1.0 / 0.0;
        public const double NegativeInfinity = -1.0 / 0.0;
        public const double NaN = 0.0 / 0.0;

        // Bit-pattern classification — avoids the self-comparison idiom
        // (d != d) that trips CS1718 at callsites.
        public static unsafe bool IsNaN(double d)
        {
            ulong bits = *(ulong*)&d;
            return (bits & 0x7FFFFFFFFFFFFFFFul) > 0x7FF0000000000000ul;
        }

        public static unsafe bool IsInfinity(double d)
        {
            ulong bits = *(ulong*)&d;
            return (bits & 0x7FFFFFFFFFFFFFFFul) == 0x7FF0000000000000ul;
        }

    }

    public abstract class ValueType { }
    public abstract partial class Enum : ValueType
    {
        /// <summary>
        /// Whether every bit set in <paramref name="flag"/> is also set here.
        /// </summary>
        /// <remarks>
        /// The real BCL asks reflection for the underlying type and compares at
        /// that width. We have no reflection, so this reads eight bytes of the
        /// boxed payload regardless of whether the enum is a byte or a long.
        ///
        /// That is safe, and for a reason worth writing down rather than
        /// trusting: the smallest object this runtime allocates leaves at least
        /// eight bytes after the method-table pointer, so the read stays inside
        /// the object; and allocations are zero-filled, so the bytes above a
        /// narrow enum are zero in BOTH operands and cannot affect an AND
        /// comparison. Change either of those two facts and this breaks
        /// quietly, which is why they are named here.
        /// </remarks>
        public bool HasFlag(Enum flag)
        {
            if (flag == null)
                throw new ArgumentNullException(nameof(flag));

            ulong other = ReadUnderlyingValue(flag);
            return (ReadUnderlyingValue(this) & other) == other;
        }

        private static unsafe ulong ReadUnderlyingValue(Enum value)
        {
            // Data sits immediately after the object header, which is what
            // RawData exists to express.
            fixed (byte* payload = &System.Runtime.CompilerServices.Unsafe
                       .As<System.Runtime.CompilerServices.RawData>(value).Data)
            {
                return *(ulong*)payload;
            }
        }
    }

    // Ported from dotnet/runtime
    // src/libraries/System.Private.CoreLib/src/System/Nullable.cs
    // Roslyn lowering for `T?` value-type chains (`arr?.Length ?? 0`,
    // `int? x = ...`, `x.HasValue`) calls into specific members via
    // `.Single(predicate)` ctor/method lookup. An empty stub here makes
    // Roslyn crash with "Sequence contains no elements" — was the Iced
    // AssemblerResult build trigger. [Serializable] in upstream dropped
    // (no SerializableAttribute in our std).
    public struct Nullable<T> where T : struct
    {
        private readonly bool hasValue;
        internal T value;

        public Nullable(T value)
        {
            this.value = value;
            this.hasValue = true;
        }

        public readonly bool HasValue => hasValue;
        public readonly T Value
        {
            get
            {
                if (!hasValue) ThrowNoValue();
                return value;
            }
        }

        public readonly T GetValueOrDefault() => value;
        public readonly T GetValueOrDefault(T defaultValue) => hasValue ? value : defaultValue;

        public override bool Equals(object other)
        {
            if (!hasValue) return other == null;
            if (other == null) return false;
            return value.Equals(other);
        }

        public override int GetHashCode() => hasValue ? value.GetHashCode() : 0;

        public override string ToString() => hasValue ? value.ToString() : "";

        public static implicit operator Nullable<T>(T value) => new Nullable<T>(value);
        public static explicit operator T(Nullable<T> value) => value.Value;

        private static void ThrowNoValue()
        {
            throw new InvalidOperationException("Nullable object must have a value.");
        }
    }

    /// <summary>
    /// A type, cut down to what <c>typeof</c> needs — which is identity and
    /// nothing else.
    /// </summary>
    /// <remarks>
    /// This was an empty placeholder until apps started using records. Every
    /// record makes the compiler emit
    /// <c>EqualityContract =&gt; typeof(X)</c> and compare two of them with
    /// <c>==</c>, so a record cannot compile without GetTypeFromHandle and the
    /// equality operator.
    ///
    /// What a type IS here is its MethodTable pointer, and that is the whole
    /// implementation. Two instances describing the same type are equal
    /// without being the same object, which is the property record equality
    /// rests on.
    ///
    /// Everything reflective stays absent: no Name, no members, no
    /// inheritance queries, no Type.GetType(string). Those need metadata the
    /// compiler does not emit for us, and inventing answers reads as real.
    /// </remarks>
    public abstract partial class Type
    {
        // MethodTable*. Unique per type and stable for the life of the image.
        internal readonly IntPtr _handle;

        internal Type(IntPtr handle)
        {
            _handle = handle;
        }

        /// <summary>
        /// What <c>typeof(X)</c> becomes: the compiler emits <c>ldtoken X</c>
        /// and calls this with the resulting handle.
        /// </summary>
        public static Type GetTypeFromHandle(RuntimeTypeHandle handle)
            => new RuntimeType(handle._value);

        public RuntimeTypeHandle TypeHandle
        {
            get
            {
                RuntimeTypeHandle handle = default;
                handle._value = _handle;
                return handle;
            }
        }

        public static bool operator ==(Type? left, Type? right)
        {
            if ((object)left == null) return (object)right == null;
            if ((object)right == null) return false;
            return left._handle == right._handle;
        }

        public static bool operator !=(Type? left, Type? right) => !(left == right);

        // `is` with a concrete type rather than `as`: the cast helper the
        // latter needs is not linked in here.
        public override bool Equals(object obj)
            => obj is Type other && other._handle == _handle;

        public override int GetHashCode() => unchecked((int)(long)_handle);
    }

    public class RuntimeType : Type
    {
        internal RuntimeType(IntPtr handle) : base(handle) { }
    }


    // Base class for all arrays. Length is stored at offset 8 (after the
    // MethodTable pointer) by RhpNewArray and read here via managed field
    // access. Layout matches NativeAOT's convention; same pattern as String.
    //
    // `partial` so std-no-runtime/Runtime/Array.cs can add Copy,
    // Empty<T>() and other BCL-compat statics without editing this file.
    [StructLayout(LayoutKind.Sequential)]
    public abstract partial class Array
    {
        // The field as NativeAOT names it (Array.NativeAot.cs), Length the
        // property over it as in the BCL: the compiler requires the property
        // for list patterns on arrays (step259).
        private readonly int _numComponents;

        public int Length => _numComponents;
    }

    // Each carries one pointer-sized slot so ILC's ldtoken lowering
    // (Internal.Runtime.CompilerHelpers.LdTokenHelpers.GetRuntime*Handle,
    // required by ILC 8+) can pointer-store the token into it. Empty
    // structs would overflow on the store. See LdTokenHelpers.cs.
    public struct RuntimeTypeHandle { internal IntPtr _value; }
    public struct RuntimeMethodHandle { internal IntPtr _value; }
    public struct RuntimeFieldHandle { internal IntPtr _value; }

    public class Attribute { }

    [Flags]
    public enum AttributeTargets
    {
        Assembly = 1,
        Module = 2,
        Class = 4,
        Struct = 8,
        Enum = 16,
        Constructor = 0x20,
        Method = 0x40,
        Property = 128,
        Field = 0x100,
        Event = 512,
        Interface = 1024,
        Parameter = 2048,
        Delegate = 4096,
        ReturnValue = 8192,
        GenericParameter = 16384,
        All = 32767,
    }

    [AttributeUsage(AttributeTargets.Enum, Inherited = false)]
    public sealed class FlagsAttribute : Attribute
    {
        public FlagsAttribute() { }
    }

    [AttributeUsage(AttributeTargets.Parameter, Inherited = true)]
    public sealed class ParamArrayAttribute : Attribute
    {
        public ParamArrayAttribute() { }
    }

    public unsafe struct EETypePtr
    {
        internal Internal.Runtime.MethodTable* _value;

        internal EETypePtr(Internal.Runtime.MethodTable* value)
        {
            _value = value;
        }

        internal Internal.Runtime.MethodTable* ToPointer()
        {
            return _value;
        }

        [Intrinsic]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static EETypePtr EETypePtrOf<T>()
        {
            return default;
        }

        // Type-identity comparison (Delegate.InternalEqualTypes / GetHashCode).
        public static bool operator ==(EETypePtr a, EETypePtr b) => a._value == b._value;
        public static bool operator !=(EETypePtr a, EETypePtr b) => a._value != b._value;
        public override bool Equals(object o) => o is EETypePtr e && _value == e._value;
        public override int GetHashCode() => unchecked((int)(nint)_value);
    }

    public sealed class AttributeUsageAttribute : Attribute
    {
        public AttributeUsageAttribute(AttributeTargets validOn) { }
        public bool AllowMultiple { get; set; }
        public bool Inherited { get; set; }
    }

    public class AppContext
    {
        public static void SetData(string s, object o) { }

        // No runtimeconfig, so no switch and no data is ever set: the caller
        // takes its default, as BCL does for an unknown name. Twin of the
        // app SDK's copy.
        public static bool TryGetSwitch(string switchName, out bool isEnabled)
        {
            if (switchName == null) throw new ArgumentNullException(nameof(switchName));
            isEnabled = false;
            return false;
        }

        public static object? GetData(string name)
        {
            if (name == null) throw new ArgumentNullException(nameof(name));
            return null;
        }
    }

    namespace Runtime.CompilerServices
    {
        public partial class RuntimeHelpers
        {
            public static unsafe int OffsetToStringData => sizeof(IntPtr) + sizeof(int);

            /// <summary>
            /// Hash by object identity, ignoring any GetHashCode the type
            /// declares. Needed by side tables keyed on "this exact object" —
            /// a record, for instance, hashes by value, and two equal records
            /// would collide into one entry.
            /// </summary>
            /// <remarks>
            /// The address is the identity: no collector here moves objects,
            /// so it neither changes under the table nor repeats while the
            /// object is alive. Twin of the app SDK's copy.
            /// </remarks>
            public static unsafe int GetHashCode(object o)
            {
                if (o == null) return 0;

                nint address = *(nint*)Unsafe.AsPointer(ref o);
                return (int)(address >> 4) ^ (int)((long)address >> 32);
            }

            // Roslyn lowers `ReadOnlySpan<T> x = [1,2,3,...]` and similar RVA
            // literals into `ldtoken <field> + call RuntimeHelpers.CreateSpan<T>`.
            // [Intrinsic] tells ILC to fold the pattern into a direct span over
            // the RData blob — the body never executes. Return default to avoid
            // pulling in any exception type for the dead path.
            [Intrinsic]
            public static ReadOnlySpan<T> CreateSpan<T>(RuntimeFieldHandle fldHandle)
                => default;
        }

        public static class RuntimeFeature
        {
            public const string UnmanagedSignatureCallingConvention = nameof(UnmanagedSignatureCallingConvention);
            // Tells the C# compiler the runtime supports `ref T` fields in
            // ref structs (C#11 feature, used by Span<T>'s ByReference<T>
            // storage). Without this const the compiler emits CS9064.
            public const string ByRefFields = nameof(ByRefFields);
            // Static abstract interface members (C# 11). Without it the compiler
            // refuses them with CS8919; ILC 8 compiles them, resolving each call
            // at its exact instantiation. The ported number formatter's
            // IUtfChar<TChar> (char/byte) is the first user.
            public const string VirtualStaticsInInterfaces = nameof(VirtualStaticsInInterfaces);
        }

        public enum MethodImplOptions
        {
            Unmanaged = 0x0004,
            NoInlining = 0x0008,
            ForwardRef = 0x0010,
            Synchronized = 0x0020,
            NoOptimization = 0x0040,
            PreserveSig = 0x0080,
            AggressiveInlining = 0x0100,
            AggressiveOptimization = 0x0200,
            InternalCall = 0x1000,
        }

        [AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor)]
        public sealed class MethodImplAttribute : Attribute
        {
            public MethodImplAttribute(MethodImplOptions methodImplOptions) { }
        }

        // Same targets as upstream. Vector128<T> and friends carry it on the
        // TYPE, which is how ILC knows the struct itself is a machine register
        // rather than two ulong fields it should lay out.
        [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct
            | AttributeTargets.Method | AttributeTargets.Constructor | AttributeTargets.Field,
            Inherited = false)]
        public sealed class IntrinsicAttribute : Attribute
        {
            public IntrinsicAttribute() { }
        }
    }
}

namespace System.Runtime.InteropServices
{
    public class UnmanagedType { }

    public sealed class StructLayoutAttribute : Attribute
    {
        public StructLayoutAttribute(LayoutKind layoutKind) { }
        public int Size;
        public int Pack;
#pragma warning disable CS0649 // set by named arguments where the attribute is applied
        public CharSet CharSet;
#pragma warning restore CS0649
    }

    [AttributeUsage(AttributeTargets.Field)]
    public sealed class FieldOffsetAttribute : Attribute
    {
        public FieldOffsetAttribute(int offset) { }
    }

    [AttributeUsage(AttributeTargets.Method)]
    public sealed class UnmanagedCallersOnlyAttribute : Attribute
    {
        public Type[] CallConvs;
        public string EntryPoint;
    }

    // Phase 6.1.a: P/Invoke into statically-linked C symbols (coreclr_*
    // entry points pulled from coreclr_static.lib). ILC recognizes
    // [DllImport("*")] as "find в self image" — needs the attribute
    // present в System.Runtime.InteropServices namespace.
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class DllImportAttribute : Attribute
    {
        public string EntryPoint;
        public CharSet CharSet;
        public bool SetLastError;
        public bool ExactSpelling;
        public CallingConvention CallingConvention;
        public bool PreserveSig;
        public bool BestFitMapping;
        public bool ThrowOnUnmappableChar;

        public DllImportAttribute(string dllName) { }
    }


    public enum LayoutKind
    {
        Sequential = 0,
        Explicit = 2,
        Auto = 3,
    }

}

namespace System
{
    namespace Runtime
    {
        internal sealed class RuntimeExportAttribute : Attribute
        {
            public RuntimeExportAttribute(string entry) { }
        }
    }

    // System.Array<T> — the SZ-array interface template — lives in
    // std-no-runtime/Runtime/ArrayT.cs (step142; port of the upstream
    // NativeAOT class). The empty placeholder that used to sit here left
    // array MTs with NumInterfaces=0 (limits doc §4).
}

namespace Internal.Runtime.CompilerHelpers
{
    using System.Runtime;

    class StartupCodeHelpers
    {
        [RuntimeExport("RhpReversePInvoke")]
        static void RhpReversePInvoke(IntPtr frame) { }

        [RuntimeExport("RhpReversePInvokeReturn")]
        static void RhpReversePInvokeReturn(IntPtr frame) { }

        [RuntimeExport("RhpPInvoke")]
        static void RhpPInvoke(IntPtr frame) { }

        [RuntimeExport("RhpPInvokeReturn")]
        static void RhpPInvokeReturn(IntPtr frame) { }

        [RuntimeExport("RhpFallbackFailFast")]
        static void RhpFallbackFailFast() { while (true) ; }
    }
}

namespace OS.Boot
{
    using SharpOS.Std.NoRuntime;
    using System.Runtime;

    internal static unsafe class NativeMemoryStubs
    {
        [RuntimeExport("memset")]
        private static void* Memset(void* destination, int value, ulong count)
        {
            return MemoryPrimitives.Memset(destination, (byte)value, count);
        }

        [RuntimeExport("memcpy")]
        private static void* Memcpy(void* destination, void* source, ulong count)
        {
            return MemoryPrimitives.Memcpy(destination, source, count);
        }

        [RuntimeExport("memmove")]
        private static void* Memmove(void* destination, void* source, ulong count)
        {
            return MemoryPrimitives.Memmove(destination, source, count);
        }
    }
}
