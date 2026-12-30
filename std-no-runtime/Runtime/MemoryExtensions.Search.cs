// System.MemoryExtensions — more of the BCL surface, for the vendored
// System.Text.Json (std-no-runtime/Text/Json) and the floating-point
// parser (Number/Number.Parsing.cs). Signatures and results are the BCL's
// (dotnet/runtime src/libraries/System.Private.CoreLib/src/System/MemoryExtensions.cs,
// MemoryExtensions.Trim.cs, MIT); the bodies are scalar loops instead of the BCL's
// SpanHelpers/Vector128 searches, like the rest of this file's first half
// (MemoryExtensions.cs).
//
//   IndexOfAny(value0, value1[, value2]) / IndexOfAny(values)   Span + ReadOnlySpan
//   IndexOfAnyExcept(value) / LastIndexOfAnyExcept(value)       Span + ReadOnlySpan
//   Count(value)                                                Span + ReadOnlySpan
//   Trim / TrimStart / TrimEnd (ReadOnlySpan<char>, whitespace)
//   EqualsOrdinalIgnoreCase (internal, as in the BCL)
//   AsMemory<T>(T[] [, start [, length]])

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace System
{
    public static partial class MemoryExtensions
    {
        // ---- IndexOfAny ----

        public static int IndexOfAny<T>(this Span<T> span, T value0, T value1) where T : IEquatable<T>
            => IndexOfAny((ReadOnlySpan<T>)span, value0, value1);

        public static int IndexOfAny<T>(this ReadOnlySpan<T> span, T value0, T value1) where T : IEquatable<T>
        {
            for (int i = 0; i < span.Length; i++)
            {
                T item = span[i];
                if (value0.Equals(item) || value1.Equals(item)) return i;
            }
            return -1;
        }

        public static int IndexOfAny<T>(this Span<T> span, T value0, T value1, T value2) where T : IEquatable<T>
            => IndexOfAny((ReadOnlySpan<T>)span, value0, value1, value2);

        public static int IndexOfAny<T>(this ReadOnlySpan<T> span, T value0, T value1, T value2) where T : IEquatable<T>
        {
            for (int i = 0; i < span.Length; i++)
            {
                T item = span[i];
                if (value0.Equals(item) || value1.Equals(item) || value2.Equals(item)) return i;
            }
            return -1;
        }

        public static int IndexOfAny<T>(this Span<T> span, ReadOnlySpan<T> values) where T : IEquatable<T>
            => IndexOfAny((ReadOnlySpan<T>)span, values);

        public static int IndexOfAny<T>(this ReadOnlySpan<T> span, ReadOnlySpan<T> values) where T : IEquatable<T>
        {
            for (int i = 0; i < span.Length; i++)
            {
                T item = span[i];
                for (int j = 0; j < values.Length; j++)
                {
                    if (values[j].Equals(item)) return i;
                }
            }
            return -1;
        }

        // ---- IndexOfAnyExcept / LastIndexOfAnyExcept ----

        public static int IndexOfAnyExcept<T>(this Span<T> span, T value) where T : IEquatable<T>
            => IndexOfAnyExcept((ReadOnlySpan<T>)span, value);

        public static int IndexOfAnyExcept<T>(this ReadOnlySpan<T> span, T value) where T : IEquatable<T>
        {
            for (int i = 0; i < span.Length; i++)
            {
                if (!value.Equals(span[i])) return i;
            }
            return -1;
        }

        // LastIndexOfAny(value0, value1) and StartsWith/EndsWith(value) (.NET 9)
        // (step259: Meziantou.Framework.Language).
        public static int LastIndexOfAny<T>(this ReadOnlySpan<T> span, T value0, T value1) where T : IEquatable<T>
        {
            for (int i = span.Length - 1; i >= 0; i--)
            {
                T item = span[i];
                if (item.Equals(value0) || item.Equals(value1)) return i;
            }
            return -1;
        }

        public static int LastIndexOfAny<T>(this Span<T> span, T value0, T value1) where T : IEquatable<T> =>
            LastIndexOfAny((ReadOnlySpan<T>)span, value0, value1);

        public static bool StartsWith<T>(this ReadOnlySpan<T> span, T value) where T : IEquatable<T>? =>
            span.Length != 0 && (span[0]?.Equals(value) ?? (object?)value is null);

        public static bool EndsWith<T>(this ReadOnlySpan<T> span, T value) where T : IEquatable<T>? =>
            span.Length != 0 && (span[^1]?.Equals(value) ?? (object?)value is null);

        public static int LastIndexOfAny<T>(this ReadOnlySpan<T> span, T value0, T value1, T value2) where T : IEquatable<T>
        {
            for (int i = span.Length - 1; i >= 0; i--)
            {
                T item = span[i];
                if (item.Equals(value0) || item.Equals(value1) || item.Equals(value2)) return i;
            }
            return -1;
        }

        public static int LastIndexOfAny<T>(this Span<T> span, T value0, T value1, T value2) where T : IEquatable<T> =>
            LastIndexOfAny((ReadOnlySpan<T>)span, value0, value1, value2);

        // LastIndexOfAny over a set of values (release 0.1, the archive ports).
        public static int LastIndexOfAny<T>(this Span<T> span, ReadOnlySpan<T> values) where T : IEquatable<T>
            => LastIndexOfAny((ReadOnlySpan<T>)span, values);

        public static int LastIndexOfAny<T>(this ReadOnlySpan<T> span, ReadOnlySpan<T> values) where T : IEquatable<T>
        {
            for (int i = span.Length - 1; i >= 0; i--)
            {
                T item = span[i];
                for (int j = 0; j < values.Length; j++)
                {
                    if (values[j].Equals(item)) return i;
                }
            }
            return -1;
        }

        // Two values (release 0.1, the archive ports).
        public static int IndexOfAnyExcept<T>(this Span<T> span, T value0, T value1) where T : IEquatable<T>
            => IndexOfAnyExcept((ReadOnlySpan<T>)span, value0, value1);

        public static int IndexOfAnyExcept<T>(this ReadOnlySpan<T> span, T value0, T value1) where T : IEquatable<T>
        {
            for (int i = 0; i < span.Length; i++)
            {
                if (!value0.Equals(span[i]) && !value1.Equals(span[i])) return i;
            }
            return -1;
        }

        // ContainsAnyExcept (step198, ConcurrentDictionary): as BCL, IndexOfAnyExcept >= 0.
        public static bool ContainsAnyExcept<T>(this Span<T> span, T value) where T : IEquatable<T>
            => IndexOfAnyExcept((ReadOnlySpan<T>)span, value) >= 0;

        public static bool ContainsAnyExcept<T>(this ReadOnlySpan<T> span, T value) where T : IEquatable<T>
            => IndexOfAnyExcept(span, value) >= 0;

        // The other overloads, as BCL (step256, TurboXml 2.2.0): IndexOfAnyExcept >= 0.
        public static bool ContainsAnyExcept<T>(this Span<T> span, T value0, T value1) where T : IEquatable<T>
            => IndexOfAnyExcept((ReadOnlySpan<T>)span, value0, value1) >= 0;

        public static bool ContainsAnyExcept<T>(this ReadOnlySpan<T> span, T value0, T value1) where T : IEquatable<T>
            => IndexOfAnyExcept(span, value0, value1) >= 0;

        public static bool ContainsAnyExcept<T>(this Span<T> span, T value0, T value1, T value2) where T : IEquatable<T>
            => IndexOfAnyExcept((ReadOnlySpan<T>)span, value0, value1, value2) >= 0;

        public static bool ContainsAnyExcept<T>(this ReadOnlySpan<T> span, T value0, T value1, T value2) where T : IEquatable<T>
            => IndexOfAnyExcept(span, value0, value1, value2) >= 0;

        public static bool ContainsAnyExcept<T>(this Span<T> span, ReadOnlySpan<T> values) where T : IEquatable<T>
            => IndexOfAnyExcept((ReadOnlySpan<T>)span, values) >= 0;

        public static bool ContainsAnyExcept<T>(this ReadOnlySpan<T> span, ReadOnlySpan<T> values) where T : IEquatable<T>
            => IndexOfAnyExcept(span, values) >= 0;

        public static int LastIndexOfAnyExcept<T>(this Span<T> span, T value) where T : IEquatable<T>
            => LastIndexOfAnyExcept((ReadOnlySpan<T>)span, value);

        public static int LastIndexOfAnyExcept<T>(this ReadOnlySpan<T> span, T value) where T : IEquatable<T>
        {
            for (int i = span.Length - 1; i >= 0; i--)
            {
                if (!value.Equals(span[i])) return i;
            }
            return -1;
        }

        // ---- Count ----

        public static int Count<T>(this Span<T> span, T value) where T : IEquatable<T>
            => Count((ReadOnlySpan<T>)span, value);

        public static int Count<T>(this ReadOnlySpan<T> span, T value) where T : IEquatable<T>
        {
            int count = 0;
            for (int i = 0; i < span.Length; i++)
            {
                if (value.Equals(span[i])) count++;
            }
            return count;
        }

        public static bool IsWhiteSpace(this ReadOnlySpan<char> span)
        {
            for (int i = 0; i < span.Length; i++)
                if (!char.IsWhiteSpace(span[i])) return false;
            return true;
        }

        // ---- Trim (whitespace, char.IsWhiteSpace) ----

        public static ReadOnlySpan<char> Trim(this ReadOnlySpan<char> span)
        {
            int start = 0;
            for (; start < span.Length; start++)
            {
                if (!char.IsWhiteSpace(span[start])) break;
            }

            int end = span.Length - 1;
            for (; end > start; end--)
            {
                if (!char.IsWhiteSpace(span[end])) break;
            }

            return span.Slice(start, end - start + 1);
        }

        public static ReadOnlySpan<char> TrimStart(this ReadOnlySpan<char> span)
        {
            int start = 0;
            for (; start < span.Length; start++)
            {
                if (!char.IsWhiteSpace(span[start])) break;
            }
            return span.Slice(start);
        }

        public static ReadOnlySpan<char> TrimEnd(this ReadOnlySpan<char> span)
        {
            int end = span.Length - 1;
            for (; end >= 0; end--)
            {
                if (!char.IsWhiteSpace(span[end])) break;
            }
            return span.Slice(0, end + 1);
        }

        // ---- Trim (a set of characters; empty set — white space), the BCL's
        // MemoryExtensions.Trim.cs, step230: System.Xml's XmlConvert ----

        public static ReadOnlySpan<char> Trim(this ReadOnlySpan<char> span, ReadOnlySpan<char> trimChars)
            => span.TrimStart(trimChars).TrimEnd(trimChars);

        public static ReadOnlySpan<char> TrimStart(this ReadOnlySpan<char> span, ReadOnlySpan<char> trimChars)
        {
            if (trimChars.IsEmpty)
            {
                return span.TrimStart();
            }

            int start = 0;
            for (; start < span.Length; start++)
            {
                for (int i = 0; i < trimChars.Length; i++)
                {
                    if (span[start] == trimChars[i])
                    {
                        goto Next;
                    }
                }

                break;
            Next:
                ;
            }

            return span.Slice(start);
        }

        public static ReadOnlySpan<char> TrimEnd(this ReadOnlySpan<char> span, ReadOnlySpan<char> trimChars)
        {
            if (trimChars.IsEmpty)
            {
                return span.TrimEnd();
            }

            int end = span.Length - 1;
            for (; end >= 0; end--)
            {
                for (int i = 0; i < trimChars.Length; i++)
                {
                    if (span[end] == trimChars[i])
                    {
                        goto Next;
                    }
                }

                break;
            Next:
                ;
            }

            return span.Slice(0, end + 1);
        }

        // ---- EqualsOrdinalIgnoreCase (internal in the BCL too) ----

        internal static bool EqualsOrdinalIgnoreCase(this ReadOnlySpan<char> span, ReadOnlySpan<char> value)
            => EqualsCore(span, value, ignoreCase: true);

        // BCL (MemoryExtensions.Globalization.cs, internal): verbatim.
        internal static bool EqualsOrdinal(this ReadOnlySpan<char> span, ReadOnlySpan<char> value)
        {
            if (span.Length != value.Length)
                return false;
            if (value.Length == 0)  // span.Length == value.Length == 0
                return true;
            return span.SequenceEqual(value);
        }

        // ---- AsMemory ----

        public static Memory<T> AsMemory<T>(this T[]? array)
            => array == null ? default : new Memory<T>(array);

        public static Memory<T> AsMemory<T>(this T[]? array, int start)
        {
            if (array == null)
            {
                if (start != 0) throw new ArgumentOutOfRangeException(nameof(start));
                return default;
            }
            if ((uint)start > (uint)array.Length) throw new ArgumentOutOfRangeException(nameof(start));
            return new Memory<T>(array, start, array.Length - start);
        }

        public static Memory<T> AsMemory<T>(this T[]? array, int start, int length)
        {
            if (array == null)
            {
                if (start != 0 || length != 0) throw new ArgumentOutOfRangeException(nameof(start));
                return default;
            }
            return new Memory<T>(array, start, length);
        }

        // ArraySegment overloads (MemoryExtensions.cs, MIT; step198 System.Text.Json).
        public static Memory<T> AsMemory<T>(this ArraySegment<T> segment) =>
            new Memory<T>(segment.Array!, segment.Offset, segment.Count);

        public static Memory<T> AsMemory<T>(this ArraySegment<T> segment, int start)
        {
            if ((uint)start > (uint)segment.Count) throw new ArgumentOutOfRangeException(nameof(start));
            return new Memory<T>(segment.Array!, segment.Offset + start, segment.Count - start);
        }

        public static Span<T> AsSpan<T>(this ArraySegment<T> segment) =>
            new Span<T>(segment.Array!, segment.Offset, segment.Count);

        public static Span<T> AsSpan<T>(this ArraySegment<T> segment, int start)
        {
            if ((uint)start > (uint)segment.Count) throw new ArgumentOutOfRangeException(nameof(start));
            return new Span<T>(segment.Array!, segment.Offset + start, segment.Count - start);
        }

        public static Span<T> AsSpan<T>(this ArraySegment<T> segment, int start, int length)
        {
            if ((uint)start > (uint)segment.Count) throw new ArgumentOutOfRangeException(nameof(start));
            if ((uint)length > (uint)(segment.Count - start)) throw new ArgumentOutOfRangeException(nameof(length));
            return new Span<T>(segment.Array!, segment.Offset + start, length);
        }

        // IndexOfAnyExcept / LastIndexOfAnyExcept over a set of values, and over three
        // (System.Text.RegularExpressions). Scalar, like the rest of this file.
        public static int IndexOfAnyExcept<T>(this Span<T> span, T value0, T value1, T value2) where T : IEquatable<T>
            => IndexOfAnyExcept((ReadOnlySpan<T>)span, value0, value1, value2);

        public static int IndexOfAnyExcept<T>(this ReadOnlySpan<T> span, T value0, T value1, T value2) where T : IEquatable<T>
        {
            for (int i = 0; i < span.Length; i++)
            {
                if (!value0.Equals(span[i]) && !value1.Equals(span[i]) && !value2.Equals(span[i])) return i;
            }
            return -1;
        }

        public static int IndexOfAnyExcept<T>(this Span<T> span, ReadOnlySpan<T> values) where T : IEquatable<T>
            => IndexOfAnyExcept((ReadOnlySpan<T>)span, values);

        public static int IndexOfAnyExcept<T>(this ReadOnlySpan<T> span, ReadOnlySpan<T> values) where T : IEquatable<T>
        {
            if (values.IsEmpty)
            {
                return span.IsEmpty ? -1 : 0;
            }

            for (int i = 0; i < span.Length; i++)
            {
                if (values.IndexOf(span[i]) < 0) return i;
            }
            return -1;
        }

        public static int LastIndexOfAnyExcept<T>(this Span<T> span, ReadOnlySpan<T> values) where T : IEquatable<T>
            => LastIndexOfAnyExcept((ReadOnlySpan<T>)span, values);

        public static int LastIndexOfAnyExcept<T>(this ReadOnlySpan<T> span, ReadOnlySpan<T> values) where T : IEquatable<T>
        {
            if (values.IsEmpty)
            {
                return span.Length - 1;
            }

            for (int i = span.Length - 1; i >= 0; i--)
            {
                if (values.IndexOf(span[i]) < 0) return i;
            }
            return -1;
        }
    }
}
