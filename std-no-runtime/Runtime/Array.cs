// System.Array — statics needed by BCL-verbatim code. Shape mirrors BCL:
//   Empty<T>() — returns a T[0].
//   Copy(Array, Array, int) + offset-based overload — byte-level copy
//     between two arrays of the same element size.
//
// Implementation notes:
//
// - Empty<T>() in BCL caches the instance. We can't (static lazy field =
//   ClassConstructorRunner trap) so each call allocates. Behavior
//   identical to callers.
// - Copy reads ComponentSize from the source array's MethodTable (first
//   ushort of the MT — verified against our GcMethodTable layout) and
//   copies `length * ComponentSize` bytes starting at offset 16 (after
//   MT* and Length fields). Works as long as src and dst have the same
//   element type; mismatched types would be undefined, which matches
//   BCL's "ArrayTypeMismatchException" response conceptually even
//   though we can't throw.

using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace System
{
    public abstract partial class Array
    {
        // Empty<T>() is per tier: Array.Empty.App.cs / Array.Empty.Kernel.cs.

        /// <summary>The largest length an array may have; BCL value (CoreLib Array.MaxLength).</summary>
        public static int MaxLength => 0x7FFFFFC7;

        // Rank and per-dimension lengths. A single-dimension array carries
        // neither — its MethodTable says rank 1 and Length is the answer — so
        // both read the multidimensional bounds block only when there is one.
        //
        // The block sits at offset 16, where an SzArray keeps its first
        // element: lengths at [0..rank), lower bounds at [rank..2*rank).
        // Written by Internal.Runtime.CompilerHelpers.ArrayHelpers at
        // allocation; see that file for the layout and where it came from.
        public unsafe int Rank
        {
            get
            {
                Array self = this;
                nint mt = *(nint*)(*(nint*)Unsafe.AsPointer(ref self));

                // A parameterized type stores its shape in the MethodTable's
                // base size: everything above the SzArray base size is the
                // bounds block, two Int32s per dimension.
                int boundsSize = (int)*(uint*)((byte*)mt + 4) - SzArrayBaseSize;
                return boundsSize > 0 ? boundsSize / (2 * sizeof(int)) : 1;
            }
        }

        public unsafe int GetLength(int dimension)
        {
            int rank = Rank;
            if ((uint)dimension >= (uint)rank)
                throw new IndexOutOfRangeException();

            if (rank == 1) return Length;

            Array self = this;
            int* bounds = (int*)(*(byte**)Unsafe.AsPointer(ref self) + 16);
            return bounds[dimension];
        }

        // Always zero: arrays with non-zero lower bounds cannot be created
        // here (ArrayHelpers refuses them), so this reports the truth rather
        // than reading a slot nothing ever writes.
        public int GetLowerBound(int dimension)
        {
            if ((uint)dimension >= (uint)Rank)
                throw new IndexOutOfRangeException();
            return 0;
        }

        // Array.GetValue(int) (step200, BabyKusto reads columns through it):
        // the element boxed as BCL boxes it — a value type through RhBox, so
        // T? gives null or a box of T; a reference as it is. Single-dimension
        // only, as the rest of this class.
        public unsafe object GetValue(int index)
        {
            if (Rank != 1) throw new ArgumentException("Only single dimensional arrays are supported for the requested action.");
            if ((uint)index >= (uint)Length) throw new IndexOutOfRangeException();

            Array self = this;
            byte* obj = *(byte**)Unsafe.AsPointer(ref self);
            var mt = *(SharpOS.Std.NoRuntime.GcMethodTable**)obj;
            ushort elementSize = *(ushort*)mt;
            byte* element = obj + 16 + (nuint)index * elementSize;
            SharpOS.Std.NoRuntime.GcMethodTable* elementType = mt->RelatedType;
            if (elementType->IsValueType)
                return SharpOS.Std.NoRuntime.GcRuntimeExports.RhBox((Internal.Runtime.MethodTable*)elementType, ref *element);
            return Unsafe.As<byte, object>(ref *element);
        }

        private const int SzArrayBaseSize = 24;

        // Ported from dotnet/runtime v8.0.27 Array.cs. The compiler binds `array.CopyTo(...)`
        // against System.Array, so the generic System.Array<T>.CopyTo is not enough.
        // Cut: the Rank != 1 check (std has no multidimensional arrays).
        public void CopyTo(Array array, int index)
        {
            Copy(this, 0, array, index, Length);
        }

        public static unsafe void Copy(Array sourceArray, Array destinationArray, int length)
        {
            Copy(sourceArray, 0, destinationArray, 0, length);
        }

        public static unsafe void Copy(Array sourceArray, int sourceIndex, Array destinationArray, int destinationIndex, int length)
        {
            if (length <= 0) return;
            Array src = sourceArray;
            Array dst = destinationArray;

            nint srcObj = *(nint*)Unsafe.AsPointer(ref src);
            nint dstObj = *(nint*)Unsafe.AsPointer(ref dst);

            // ComponentSize lives at offset 0 of the array MethodTable. The
            // array object itself starts with an MT pointer, so dereference
            // object[0] first; reading from srcObj directly would interpret
            // the low bytes of the MT pointer as an element size.
            nint srcMt = *(nint*)srcObj;
            ushort elemSize = *(ushort*)srcMt;
            if (elemSize == 0) return;

            byte* srcStart = (byte*)srcObj + 16 + (uint)sourceIndex * elemSize;
            byte* dstStart = (byte*)dstObj + 16 + (uint)destinationIndex * elemSize;

            nuint bytesToCopy = (nuint)length * elemSize;

            // Into a region: every reference copied must stay inside the
            // destination's block, as for a single store (the write barrier).
            if ((ulong)dstStart - SharpOS.Std.Exchange.ExchangeArena.Bounds.Low < SharpOS.Std.Exchange.ExchangeArena.Bounds.Span
                && SharpOS.Std.Exchange.ObjectLayout.HasPointers((ulong)srcMt))
                CheckRegionCopy((ulong)srcObj, (ulong)srcMt, (ulong)srcStart, (ulong)dstStart, (ulong)bytesToCopy);

            // Use our Memmove for overlap safety — same array src/dst is
            // a legitimate caller pattern (e.g. List<T>.RemoveAt shift).
            SharpOS.Std.MemoryOps.Memmove(ref *dstStart, ref *srcStart, bytesToCopy);
        }

        private static unsafe void CheckRegionCopy(ulong srcObj, ulong srcMt, ulong srcStart, ulong dstStart, ulong bytes)
        {
            var slots = new ulong[SharpOS.Std.Exchange.ObjectLayout.MaxReferences(srcObj, srcMt)];
            int found = SharpOS.Std.Exchange.ObjectLayout.ReferenceSlots(srcObj, srcMt, slots);
            for (int i = 0; i < found; i++)
            {
                ulong slot = slots[i];
                if (slot < srcStart || slot >= srcStart + bytes) continue;
                if (!SharpOS.Std.Exchange.ExchangeArena.StoreAllowed(dstStart + (slot - srcStart), *(ulong*)slot))
                    SharpOS.Std.NoRuntime.GcRuntimeExports.ThrowRegionStore();
            }
        }

        public static unsafe void Copy<T>(T[] sourceArray, T[] destinationArray, int length)
        {
            if (length <= 0) return;
            for (int i = 0; i < length; i++) destinationArray[i] = sourceArray[i];
        }

        // BCL's long overloads (Array.cs): checked down to int, as there.
        public static void Copy(Array sourceArray, Array destinationArray, long length)
            => Copy(sourceArray, destinationArray, checked((int)length));

        public static void Copy(Array sourceArray, long sourceIndex, Array destinationArray, long destinationIndex, long length)
            => Copy(sourceArray, checked((int)sourceIndex), destinationArray, checked((int)destinationIndex), checked((int)length));

        // ---- Clone ----
        // Array.Clone is Object.MemberwiseClone: a new array of the same type
        // and shape, the elements copied as bits (references shared). The
        // bounds block of a multidimensional array sits ahead of the elements
        // and is copied with them.
        public unsafe object Clone()
        {
            Array self = this;
            byte* source = *(byte**)Unsafe.AsPointer(ref self);
            var mt = *(SharpOS.Std.NoRuntime.GcMethodTable**)source;
            void* copy = SharpOS.Std.NoRuntime.GcRuntimeExports.RhpNewArray(mt, Length);
            ulong bytes = (ulong)mt->BaseSize - SzArrayBaseSize + (ulong)(uint)Length * mt->ComponentSize;
            if (bytes != 0)
                SharpOS.Std.MemoryOps.Memmove(ref *((byte*)copy + 16), ref *(source + 16), (nuint)bytes);
            return Unsafe.As<IntPtr, object>(ref *(IntPtr*)&copy);
        }

        // ---- Fill / Clear(Array) ----
        // BCL (Array.cs): every slot, or a range, set to one value.

        public static void Fill<T>(T[] array, T value)
        {
            if (array == null) throw new ArgumentNullException(nameof(array));
            for (int i = 0; i < array.Length; i++) array[i] = value;
        }

        public static void Fill<T>(T[] array, T value, int startIndex, int count)
        {
            if (array == null) throw new ArgumentNullException(nameof(array));
            if ((uint)startIndex > (uint)array.Length) throw new ArgumentOutOfRangeException(nameof(startIndex), "Index was out of range. Must be non-negative and less than or equal to the size of the collection.");
            if ((uint)count > (uint)(array.Length - startIndex)) throw new ArgumentOutOfRangeException(nameof(count), "Count must be positive and count must refer to a location within the string/array/collection.");
            for (int i = startIndex; i < startIndex + count; i++) array[i] = value;
        }

        // Clear(Array): every element to its default — zeroed bits, as
        // Clear(Array, int, int) over the whole array.
        public static unsafe void Clear(Array array)
        {
            if (array == null) throw new ArgumentNullException(nameof(array));
            Array self = array;
            byte* obj = *(byte**)Unsafe.AsPointer(ref self);
            var mt = *(SharpOS.Std.NoRuntime.GcMethodTable**)obj;
            ulong bytes = (ulong)(uint)array.Length * mt->ComponentSize;
            byte* elements = obj + 16 + ((ulong)mt->BaseSize - SzArrayBaseSize);
            for (ulong i = 0; i < bytes; i++) elements[i] = 0;
        }

        // ---- IndexOf / LastIndexOf ----
        // BCL shape: no constraint on T, equality by EqualityComparer<T>.Default
        // (IEquatable<T> when the type has it, Object.Equals otherwise).

        public static bool Exists<T>(T[] array, Predicate<T> match) => FindIndex(array, match) != -1;

        public static T? Find<T>(T[] array, Predicate<T> match)
        {
            int found = FindIndex(array, match);
            return found < 0 ? default : array[found];
        }

        // Array.cs of System.Private.CoreLib (MIT), ThrowHelper spelled out
        // (step259: Meziantou.Framework.Language).
        public static bool TrueForAll<T>(T[] array, Predicate<T> match)
        {
            if (array == null) throw new ArgumentNullException(nameof(array));
            if (match == null) throw new ArgumentNullException(nameof(match));

            for (int i = 0; i < array.Length; i++)
            {
                if (!match(array[i]))
                {
                    return false;
                }
            }
            return true;
        }

        public static int FindIndex<T>(T[] array, Predicate<T> match)
        {
            if (array == null) throw new ArgumentNullException(nameof(array));
            if (match == null) throw new ArgumentNullException(nameof(match));
            for (int i = 0; i < array.Length; i++)
                if (match(array[i])) return i;
            return -1;
        }

        public static int IndexOf<T>(T[] array, T value)
        {
            if (array == null) throw new ArgumentNullException(nameof(array));
            return IndexOf(array, value, 0, array.Length);
        }

        public static int IndexOf<T>(T[] array, T value, int startIndex)
        {
            if (array == null) throw new ArgumentNullException(nameof(array));
            return IndexOf(array, value, startIndex, array.Length - startIndex);
        }

        public static int IndexOf<T>(T[] array, T value, int startIndex, int count)
        {
            if (array == null) throw new ArgumentNullException(nameof(array));
            if ((uint)startIndex > (uint)array.Length) throw new ArgumentOutOfRangeException(nameof(startIndex));
            if ((uint)count > (uint)(array.Length - startIndex)) throw new ArgumentOutOfRangeException(nameof(count));
            EqualityComparer<T> comparer = EqualityComparer<T>.Default;
            int end = startIndex + count;
            for (int i = startIndex; i < end; i++)
            {
                if (comparer.Equals(array[i], value)) return i;
            }
            return -1;
        }

        public static int LastIndexOf<T>(T[] array, T value)
        {
            if (array == null) throw new ArgumentNullException(nameof(array));
            if (array.Length == 0) return -1;
            return LastIndexOf(array, value, array.Length - 1, array.Length);
        }

        public static int LastIndexOf<T>(T[] array, T value, int startIndex)
        {
            if (array == null) throw new ArgumentNullException(nameof(array));
            return LastIndexOf(array, value, startIndex, array.Length == 0 ? 0 : startIndex + 1);
        }

        public static int LastIndexOf<T>(T[] array, T value, int startIndex, int count)
        {
            if (array == null) throw new ArgumentNullException(nameof(array));
            if (array.Length == 0) return -1;
            if ((uint)startIndex >= (uint)array.Length) throw new ArgumentOutOfRangeException(nameof(startIndex));
            if (count < 0 || startIndex - count + 1 < 0) throw new ArgumentOutOfRangeException(nameof(count));
            EqualityComparer<T> comparer = EqualityComparer<T>.Default;
            int end = startIndex - count + 1;
            for (int i = startIndex; i >= end; i--)
            {
                if (comparer.Equals(array[i], value)) return i;
            }
            return -1;
        }

        // ---- Reverse ----

        public static void Reverse<T>(T[] array)
        {
            if (array == null || array.Length <= 1) return;
            Reverse(array, 0, array.Length);
        }

        public static void Reverse<T>(T[] array, int index, int length)
        {
            if (array == null || length <= 1) return;
            if (index < 0 || index + length > array.Length) return;
            int i = index;
            int j = index + length - 1;
            while (i < j)
            {
                T tmp = array[i];
                array[i] = array[j];
                array[j] = tmp;
                i++; j--;
            }
        }

        // ---- Resize ----
        // Allocates a fresh array of the new size, copies min(old, new)
        // elements over, swaps the ref. Mirrors BCL Array.Resize semantics.

        public static void Resize<T>(ref T[] array, int newSize)
        {
            if (newSize < 0) return;
            T[] oldArray = array;
            if (oldArray == null)
            {
                array = new T[newSize];
                return;
            }
            if (oldArray.Length == newSize) return;

            T[] newArray = new T[newSize];
            int copyLen = oldArray.Length < newSize ? oldArray.Length : newSize;
            for (int i = 0; i < copyLen; i++) newArray[i] = oldArray[i];
            array = newArray;
        }

        // ---- Clear ----
        // BCL has Clear(Array, int, int) and Clear<T>(T[], int, int).
        // We provide both shapes, both write `default` per slot.

        public static void Clear<T>(T[] array, int index, int length)
        {
            if (array == null || length <= 0) return;
            if (index < 0 || index + length > array.Length) return;
            int end = index + length;
            for (int i = index; i < end; i++) array[i] = default;
        }

        // ---- Sort ----
        // Ported from dotnet/runtime
        // src/libraries/System.Private.CoreLib/src/System/Collections/
        // Generic/ArraySortHelper.cs (IntrospectiveSort).
        //
        // Introsort = quicksort with two safeguards:
        //   - partitions ≤ 16 elements fall through to insertion sort
        //     (best on small inputs, no recursion overhead),
        //   - recursion depth capped at 2*log2(length); on overflow we
        //     switch to heapsort to enforce O(n log n) worst-case (defeats
        //     adversarial inputs that would otherwise hit quicksort O(n²)).
        // Pivot is median-of-three (first / middle / last). Same algorithm
        // as Array.Sort in shipping .NET — only difference is we drop the
        // ThrowHelper.ThrowInvalidOperationException on comparer-throws
        // (we have no real exception unwind on the kernel tier yet).

        private const int IntrosortSizeThreshold = 16;

        // ---- Overload surface (matches BCL) ----

        // No constraint on T, as in the BCL: the elements are compared by
        // Comparer<T>.Default, which takes IComparable<T> or IComparable
        // (step230: System.Xml sorts its attribute nodes, which have only the
        // latter). A null comparer means the default one, as in the BCL.
        public static void Sort<T>(T[] array) => Sort(array, Comparer<T>.Default);

        public static void Sort<T>(T[] array, int index, int length) => Sort(array, index, length, Comparer<T>.Default);

        public static void Sort<T>(T[] array, IComparer<T> comparer)
        {
            if (array == null || array.Length < 2) return;
            ComparerIntroSort(array, 0, array.Length - 1, 2 * Log2((uint)array.Length), comparer ?? Comparer<T>.Default);
        }

        public static void Sort<T>(T[] array, int index, int length, IComparer<T> comparer)
        {
            if (array == null || length < 2) return;
            if (index < 0 || index + length > array.Length) return;
            ComparerIntroSort(array, index, index + length - 1, 2 * Log2((uint)length), comparer ?? Comparer<T>.Default);
        }

        // ---- BinarySearch (step198) ----
        // Ported from dotnet/runtime v8.0 Array.BinarySearch<T> and
        // ArraySortHelper<T>.InternalBinarySearch: the index of value, or the
        // bitwise complement of where it would go. A null comparer is
        // Comparer<T>.Default. Cut: the non-generic Array overloads.

        public static int BinarySearch<T>(T[] array, T value)
        {
            if (array == null) throw new ArgumentNullException(nameof(array));
            return BinarySearch(array, 0, array.Length, value, null);
        }

        public static int BinarySearch<T>(T[] array, T value, IComparer<T> comparer)
        {
            if (array == null) throw new ArgumentNullException(nameof(array));
            return BinarySearch(array, 0, array.Length, value, comparer);
        }

        public static int BinarySearch<T>(T[] array, int index, int length, T value)
            => BinarySearch(array, index, length, value, null);

        public static int BinarySearch<T>(T[] array, int index, int length, T value, IComparer<T> comparer)
        {
            if (array == null) throw new ArgumentNullException(nameof(array));
            if (index < 0) throw new ArgumentOutOfRangeException(nameof(index), "Non-negative number required.");
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length), "Non-negative number required.");
            if (array.Length - index < length) throw new ArgumentException("Offset and length were out of bounds for the array or count is greater than the number of elements from index to the end of the source collection.");

            comparer ??= Comparer<T>.Default;
            int lo = index;
            int hi = index + length - 1;
            while (lo <= hi)
            {
                int i = lo + ((hi - lo) >> 1);
                int order = comparer.Compare(array[i], value);
                if (order == 0) return i;
                if (order < 0) lo = i + 1;
                else hi = i - 1;
            }
            return ~lo;
        }

        // Comparison<T> overload — wraps the delegate in an IComparer<T>
        // adapter so the engine stays uniform. If ILC can't codegen real
        // managed delegates yet, callers will need to switch to the
        // IComparer<T> overload directly.
        public static void Sort<T>(T[] array, Comparison<T> comparison)
        {
            if (array == null || array.Length < 2) return;
            if (comparison == null) return;
            var cmp = new ComparisonAdapter<T>(comparison);
            ComparerIntroSort(array, 0, array.Length - 1, 2 * Log2((uint)array.Length), cmp);
        }

        // ---- log2 (integer) ----

        private static int Log2(uint n)
        {
            int k = 0;
            while ((n >>= 1) != 0) k++;
            return k;
        }

        // ---- IComparer<T> engine ----

        private static void ComparerIntroSort<T>(T[] keys, int lo, int hi, int depthLimit, IComparer<T> comparer)
        {
            while (hi > lo)
            {
                int partitionSize = hi - lo + 1;
                if (partitionSize <= IntrosortSizeThreshold)
                {
                    if (partitionSize == 1) return;
                    if (partitionSize == 2)
                    {
                        ComparerSwapIfGreater(keys, comparer, lo, hi);
                        return;
                    }
                    if (partitionSize == 3)
                    {
                        ComparerSwapIfGreater(keys, comparer, lo, hi - 1);
                        ComparerSwapIfGreater(keys, comparer, lo, hi);
                        ComparerSwapIfGreater(keys, comparer, hi - 1, hi);
                        return;
                    }
                    ComparerInsertionSort(keys, lo, hi, comparer);
                    return;
                }

                if (depthLimit == 0)
                {
                    ComparerHeapSort(keys, lo, hi, comparer);
                    return;
                }
                depthLimit--;

                int p = ComparerPickPivotAndPartition(keys, lo, hi, comparer);
                ComparerIntroSort(keys, p + 1, hi, depthLimit, comparer);
                hi = p - 1;
            }
        }

        private static int ComparerPickPivotAndPartition<T>(T[] keys, int lo, int hi, IComparer<T> comparer)
        {
            int middle = lo + ((hi - lo) >> 1);
            // median-of-three: arrange lo ≤ middle ≤ hi
            ComparerSwapIfGreater(keys, comparer, lo, middle);
            ComparerSwapIfGreater(keys, comparer, lo, hi);
            ComparerSwapIfGreater(keys, comparer, middle, hi);

            T pivot = keys[middle];
            Swap(keys, middle, hi - 1);
            int left = lo, right = hi - 1;

            while (left < right)
            {
                while (comparer.Compare(keys[++left], pivot) < 0) { }
                while (comparer.Compare(pivot, keys[--right]) < 0) { }
                if (left >= right) break;
                Swap(keys, left, right);
            }
            if (left != hi - 1) Swap(keys, left, hi - 1);
            return left;
        }

        private static void ComparerHeapSort<T>(T[] keys, int lo, int hi, IComparer<T> comparer)
        {
            int n = hi - lo + 1;
            for (int i = n / 2; i >= 1; i--) ComparerDownHeap(keys, i, n, lo, comparer);
            for (int i = n; i > 1; i--)
            {
                Swap(keys, lo, lo + i - 1);
                ComparerDownHeap(keys, 1, i - 1, lo, comparer);
            }
        }

        private static void ComparerDownHeap<T>(T[] keys, int i, int n, int lo, IComparer<T> comparer)
        {
            T d = keys[lo + i - 1];
            while (i <= n / 2)
            {
                int child = 2 * i;
                if (child < n && comparer.Compare(keys[lo + child - 1], keys[lo + child]) < 0) child++;
                if (comparer.Compare(d, keys[lo + child - 1]) >= 0) break;
                keys[lo + i - 1] = keys[lo + child - 1];
                i = child;
            }
            keys[lo + i - 1] = d;
        }

        private static void ComparerInsertionSort<T>(T[] keys, int lo, int hi, IComparer<T> comparer)
        {
            for (int i = lo; i < hi; i++)
            {
                int j = i;
                T t = keys[i + 1];
                while (j >= lo && comparer.Compare(t, keys[j]) < 0)
                {
                    keys[j + 1] = keys[j];
                    j--;
                }
                keys[j + 1] = t;
            }
        }

        private static void ComparerSwapIfGreater<T>(T[] keys, IComparer<T> comparer, int a, int b)
        {
            if (a != b && comparer.Compare(keys[a], keys[b]) > 0)
            {
                T tmp = keys[a];
                keys[a] = keys[b];
                keys[b] = tmp;
            }
        }

        // ---- IComparable<T> engine (no comparer indirection — direct call) ----
        // Duplicated to keep the IComparable<T> path comparer-free; lets
        // primitive-element sorts avoid a virtual call per compare and
        // dodges the IComparer<T> wrapper allocation for the no-arg
        // Sort<T>(T[]) overload entirely.

        private static void ComparableIntroSort<T>(T[] keys, int lo, int hi, int depthLimit) where T : IComparable<T>
        {
            while (hi > lo)
            {
                int partitionSize = hi - lo + 1;
                if (partitionSize <= IntrosortSizeThreshold)
                {
                    if (partitionSize == 1) return;
                    if (partitionSize == 2)
                    {
                        ComparableSwapIfGreater(keys, lo, hi);
                        return;
                    }
                    if (partitionSize == 3)
                    {
                        ComparableSwapIfGreater(keys, lo, hi - 1);
                        ComparableSwapIfGreater(keys, lo, hi);
                        ComparableSwapIfGreater(keys, hi - 1, hi);
                        return;
                    }
                    ComparableInsertionSort(keys, lo, hi);
                    return;
                }

                if (depthLimit == 0)
                {
                    ComparableHeapSort(keys, lo, hi);
                    return;
                }
                depthLimit--;

                int p = ComparablePickPivotAndPartition(keys, lo, hi);
                ComparableIntroSort(keys, p + 1, hi, depthLimit);
                hi = p - 1;
            }
        }

        private static int ComparablePickPivotAndPartition<T>(T[] keys, int lo, int hi) where T : IComparable<T>
        {
            int middle = lo + ((hi - lo) >> 1);
            ComparableSwapIfGreater(keys, lo, middle);
            ComparableSwapIfGreater(keys, lo, hi);
            ComparableSwapIfGreater(keys, middle, hi);

            T pivot = keys[middle];
            Swap(keys, middle, hi - 1);
            int left = lo, right = hi - 1;

            while (left < right)
            {
                while (keys[++left].CompareTo(pivot) < 0) { }
                while (pivot.CompareTo(keys[--right]) < 0) { }
                if (left >= right) break;
                Swap(keys, left, right);
            }
            if (left != hi - 1) Swap(keys, left, hi - 1);
            return left;
        }

        private static void ComparableHeapSort<T>(T[] keys, int lo, int hi) where T : IComparable<T>
        {
            int n = hi - lo + 1;
            for (int i = n / 2; i >= 1; i--) ComparableDownHeap(keys, i, n, lo);
            for (int i = n; i > 1; i--)
            {
                Swap(keys, lo, lo + i - 1);
                ComparableDownHeap(keys, 1, i - 1, lo);
            }
        }

        private static void ComparableDownHeap<T>(T[] keys, int i, int n, int lo) where T : IComparable<T>
        {
            T d = keys[lo + i - 1];
            while (i <= n / 2)
            {
                int child = 2 * i;
                if (child < n && keys[lo + child - 1].CompareTo(keys[lo + child]) < 0) child++;
                if (d.CompareTo(keys[lo + child - 1]) >= 0) break;
                keys[lo + i - 1] = keys[lo + child - 1];
                i = child;
            }
            keys[lo + i - 1] = d;
        }

        private static void ComparableInsertionSort<T>(T[] keys, int lo, int hi) where T : IComparable<T>
        {
            for (int i = lo; i < hi; i++)
            {
                int j = i;
                T t = keys[i + 1];
                while (j >= lo && t.CompareTo(keys[j]) < 0)
                {
                    keys[j + 1] = keys[j];
                    j--;
                }
                keys[j + 1] = t;
            }
        }

        private static void ComparableSwapIfGreater<T>(T[] keys, int a, int b) where T : IComparable<T>
        {
            if (a != b && keys[a].CompareTo(keys[b]) > 0)
            {
                T tmp = keys[a];
                keys[a] = keys[b];
                keys[b] = tmp;
            }
        }

        private static void Swap<T>(T[] keys, int i, int j)
        {
            T tmp = keys[i];
            keys[i] = keys[j];
            keys[j] = tmp;
        }

        // Adapter from Comparison<T> delegate to IComparer<T>. Used only
        // by the Sort(T[], Comparison<T>) overload so that the engine
        // stays parametrised on IComparer<T> alone.
        private sealed class ComparisonAdapter<T> : IComparer<T>
        {
            private readonly Comparison<T> _comparison;
            public ComparisonAdapter(Comparison<T> comparison) { _comparison = comparison; }
            public int Compare(T x, T y) => _comparison(x, y);
        }
    }
}
