// System.Collections.Immutable in std, ported as they are from dotnet/runtime
// (.NET 10, the fork dotnet-runtime-sharpos, MIT):
//   src/libraries/System.Collections.Immutable/src/System/Collections/Immutable/
//
// - ImmutableStack<T> (IImmutableStack.cs, ImmutableStack.cs, ImmutableStack_1.cs,
//   ImmutableStack_1.Enumerator.cs). Step232: the highlighting engine of the
//   editor keeps its span stack in one.
// - ImmutableArray<T> and its Builder (ImmutableArray.cs, ImmutableArray_1*.cs,
//   IImmutableArray.cs, IImmutableList.cs, ImmutableExtensions.Minimal.cs) and
//   ImmutableCollectionsMarshal (System/Runtime.InteropServices/). Step259:
//   Meziantou.Framework.Language moved its syntax lists onto ImmutableArray<T>.
// - ImmutableInterlocked (ImmutableInterlocked.cs): the generic and
//   ImmutableArray<T>/ImmutableStack<T> members; those for the dictionary and
//   the queue are cut, the types are not here.
//
// Cuts, each marked "SharpOS cut:" in place:
// - [DebuggerTypeProxy] on ImmutableStack<T> and ImmutableArray<T>.Builder: the
//   proxy types are not ported.
// - [CollectionBuilder(typeof(ImmutableList), ...)] on IImmutableList<T>:
//   ImmutableList is not ported.
// - SortedSet<int> in RemoveRange/RemoveAll (array and builder): SortedIndexSet
//   below, the same ordered set of indices. SortedSet<T> is not in std, and a
//   red-black tree for this one use does not pay.
// - this.IndexOf(item, comparer) in ImmutableArray<T>.Contains: the extension
//   lives on the ImmutableList static class (not ported); its body inlined.
//
// The rest of the library (lists, dictionaries, sets, queues) is not ported.
// What the files need from it, here: Requires (Validation/Requires.cs, the
// methods they call) and the SR keys.

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace System.Collections.Immutable
{
    internal static class Requires
    {
        public static void NotNull<T>([NotNull] T value, string? parameterName)
            where T : class // ensures value-types aren't passed to a null checking method
        {
            if (value == null)
            {
                throw new ArgumentNullException(parameterName);
            }
        }

        public static void Range([DoesNotReturnIf(false)] bool condition, string? parameterName, string? message = null)
        {
            if (!condition)
            {
                FailRange(parameterName, message);
            }
        }

        [DoesNotReturn]
        public static void FailRange(string? parameterName, string? message = null)
        {
            if (string.IsNullOrEmpty(message))
            {
                throw new ArgumentOutOfRangeException(parameterName);
            }
            else
            {
                throw new ArgumentOutOfRangeException(parameterName, message);
            }
        }

        public static void Argument([DoesNotReturnIf(false)] bool condition, string? parameterName, string? message)
        {
            if (!condition)
            {
                throw new ArgumentException(message, parameterName);
            }
        }

        public static void Argument([DoesNotReturnIf(false)] bool condition)
        {
            if (!condition)
            {
                throw new ArgumentException();
            }
        }

        public static void FailObjectDisposed<TDisposed>(TDisposed disposed)
        {
            throw new ObjectDisposedException(disposed!.GetType().FullName);
        }
    }

    internal static class SR
    {
        internal const string InvalidEmptyOperation = "This operation does not apply to an empty instance.";
        internal const string InvalidOperationOnDefaultArray = "This operation cannot be performed on a default instance of ImmutableArray<T>.  Consider initializing the array, or checking the ImmutableArray<T>.IsDefault property.";
        internal const string ArrayInitializedStateNotEqual = "Object is not an array with the same initialization state as the array to compare it to.";
        internal const string ArrayLengthsNotEqual = "Object is not an array with the same number of elements as the array to compare it to.";
        internal const string CapacityMustBeGreaterThanOrEqualToCount = "Capacity was less than the current Count of elements.";
        internal const string CapacityMustEqualCountOnMove = "MoveToImmutable can only be performed when Count equals Capacity.";
        internal const string CannotFindOldValue = "Cannot find the old value";
    }

    /// <summary>
    /// An ordered set of indices: what RemoveRange and RemoveAll keep in a
    /// SortedSet&lt;int&gt; upstream. Add reports whether the index was new;
    /// enumeration is ascending, which RemoveAtRange relies on.
    /// </summary>
    internal sealed class SortedIndexSet : ICollection<int>
    {
        private readonly List<int> _items = new List<int>();

        public int Count => _items.Count;

        public bool IsReadOnly => false;

        public bool Add(int index)
        {
            int position = _items.BinarySearch(index);
            if (position >= 0)
                return false;
            _items.Insert(~position, index);
            return true;
        }

        void ICollection<int>.Add(int item) => Add(item);

        public void Clear() => _items.Clear();

        public bool Contains(int item) => _items.BinarySearch(item) >= 0;

        public void CopyTo(int[] array, int arrayIndex) => _items.CopyTo(array, arrayIndex);

        public bool Remove(int item)
        {
            int position = _items.BinarySearch(item);
            if (position < 0)
                return false;
            _items.RemoveAt(position);
            return true;
        }

        public List<int>.Enumerator GetEnumerator() => _items.GetEnumerator();

        IEnumerator<int> IEnumerable<int>.GetEnumerator() => _items.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => _items.GetEnumerator();
    }
}
