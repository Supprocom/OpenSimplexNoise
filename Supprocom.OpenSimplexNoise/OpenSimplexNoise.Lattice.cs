using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Supprocom.OpenSimplexNoise;

public sealed partial class OpenSimplexNoise
{
    // The numbers of the lattice, which all follow from a few rules and the canonical rows at the end of this file, and
    // what more than one way does with lattice points: taking their offsets, hashing them and taking their gradients.

    /// <summary>A constant so far away that its point is never in reach, and small enough that all its products are finite.</summary>
    private const double Never = 1_000_000.0;

    /// <summary>The entry of a list that only fills it up.</summary>
    private const byte NoEntry = 0xFF;

    /// <summary>The most axes a point has. They lie in the lanes of one vector.</summary>
    // UGG override: UGG7001
    // Why: The noise is defined in 2, 3 and 4 dimensions, so no point has an axis that this leaves out.
    private const int MostAxes = 4;

    /// <summary>The lattice points that <see cref="HashSixteen{T}"/> hashes in one call, 4 vectors of 4.</summary>
    // UGG override: UGG7001
    // Why: This is the shape of the hash's code; a cell with more points takes more calls, so none is left out.
    private const int HashedTogether = 16;

    /// <summary>The order of a shuffle that puts each lane's high half into its low half: 3, 3, 1, 1.</summary>
    private const byte HighHalves = 0xF5;

    /// <summary>The first state of a 3D gradient's axis that is not x: the states below have their 11 along x.</summary>
    /// <remarks>
    /// The gradient number scales the top 24 bits of a state to 24 gradients. The top 3 bits are then the group of signs,
    /// and the rest falls into thirds for the axis of the 11: this is the first third's end.
    /// </remarks>
    private const long SecondAxis = (((1L << 21) + 2) / 3) << 8;

    /// <summary>The first state of a 3D gradient's axis that is z.</summary>
    private const long ThirdAxis = (((2L << 21) + 2) / 3) << 8;

    /// <summary>The alignment of a dimension's block of numbers.</summary>
    private const int LatticeAlignment = 64;

    /// <summary>
    /// What differs between 2D, 3D and 4D. Used as a type argument, so that the runtime compiles each one on its own
    /// and its numbers are constants in it.
    /// </summary>
    private interface IDimension
    {
        static abstract int Axes { get; }

        /// <summary>There is a third axis: 3D and 4D. A list then has a second block.</summary>
        static abstract bool HasZ { get; }

        /// <summary>There is a fourth axis: 4D. A list then has four blocks.</summary>
        static abstract bool HasW { get; }

        /// <summary>The lattice points a cell can have in reach, filled up to whole blocks of 4.</summary>
        static abstract int Points { get; }

        /// <summary>The blocks of 4 entries in a list.</summary>
        static abstract int ListBlocks { get; }

        static abstract double Stretch { get; }

        static abstract double Squish { get; }

        static abstract double Norm { get; }

        static abstract int Gradients { get; }

        /// <summary>The different lists there are.</summary>
        static abstract int ListCount { get; }

        /// <summary>
        /// The keys of a list: six bits of comparisons, in 4D four more, and two of the cell's part. 2D has no keys.
        /// </summary>
        static abstract int KeyCount { get; }

        /// <summary>Where the cell's part begins in a key.</summary>
        static abstract int KeyPartShift { get; }

        /// <summary>The rows that the lists are made from, at the end of this file.</summary>
        static abstract ReadOnlySpan<byte> CanonicalRows { get; }

        /// <summary>The slots of a region of the single call's memory.</summary>
        static abstract int Slots { get; }

        /// <summary>The bytes of a slot.</summary>
        static abstract int SlotBytes { get; }

        /// <summary>Where the slots start in a region, in bytes.</summary>
        static abstract int SlotsStart { get; }

        /// <summary>The number of the first slot's note among a region's notes.</summary>
        static abstract int FirstNote { get; }

        /// <summary>The sets of gradients that a call for a list of points has room for.</summary>
        static abstract int ListSets { get; }
    }

    private readonly struct Two : IDimension
    {
        public static int Axes => 2;

        public static bool HasZ => false;

        public static bool HasW => false;

        public static int Points => 16;

        public static int ListBlocks => 1;

        public static double Stretch => STRETCH_2D;

        public static double Squish => SQUISH_2D;

        public static double Norm => NORM_2D;

        public static int Gradients => 8;

        public static int ListCount => 5;

        public static int KeyCount => 0;

        public static int KeyPartShift => 0;

        public static ReadOnlySpan<byte> CanonicalRows => CanonicalRows2D;

        public static int Slots => Slots2D;

        public static int SlotBytes => SlotBytes2D;

        public static int SlotsStart => 0;

        public static int FirstNote => 0;

        public static int ListSets => ChunkPoints;
    }

    private readonly struct Three : IDimension
    {
        public static int Axes => 3;

        public static bool HasZ => true;

        public static bool HasW => false;

        public static int Points => 48;

        public static int ListBlocks => 2;

        public static double Stretch => STRETCH_3D;

        public static double Squish => SQUISH_3D;

        public static double Norm => NORM_3D;

        public static int Gradients => 24;

        public static int ListCount => 30;

        public static int KeyCount => 1 << 8;

        public static int KeyPartShift => 6;

        public static ReadOnlySpan<byte> CanonicalRows => CanonicalRows3D;

        public static int Slots => Slots3D;

        public static int SlotBytes => SlotBytes3D;

        public static int SlotsStart => Start3D;

        public static int FirstNote => Slots2D;

        public static int ListSets => RingSets;
    }

    private readonly struct Four : IDimension
    {
        public static int Axes => 4;

        public static bool HasZ => true;

        public static bool HasW => true;

        public static int Points => 128;

        public static int ListBlocks => 4;

        public static double Stretch => STRETCH_4D;

        public static double Squish => SQUISH_4D;

        public static double Norm => NORM_4D;

        public static int Gradients => 64;

        public static int ListCount => 348;

        public static int KeyCount => 1 << 12;

        public static int KeyPartShift => 10;

        public static ReadOnlySpan<byte> CanonicalRows => CanonicalRows4D;

        public static int Slots => Slots4D;

        public static int SlotBytes => SlotBytes4D;

        public static int SlotsStart => Start4D;

        public static int FirstNote => Slots2D + Slots3D;

        public static int ListSets => RingSets;
    }

    /// <summary>The numbers of the lattice, worked out once when a dimension is first used.</summary>
    /// <typeparam name="T">The dimension.</typeparam>
    private static unsafe class Lattice<T>
        where T : struct, IDimension
    {
        // Filled in this order: the block first, then the pointers into it.
        private static readonly Sections All = Build();

        /// <summary>
        /// -(offset + sum * Squish), as a structure of arrays: [(axis * T.Points) + point]. Points in the order of the
        /// sum (lexicographic by offset). Filled-up points: <see cref="Never"/>.
        /// </summary>
        public static readonly double* PointConstants = All.PointConstants;

        /// <summary>The offsets, sign-extended and laid out as the constants are. Filled-up points: 0.</summary>
        public static readonly ulong* PointOffsets = All.PointOffsets;

        /// <summary>The lists' constants: [(((list * T.ListBlocks) + block) * T.Axes + axis) * 4 + lane]. Filled-up entries: <see cref="Never"/>.</summary>
        public static readonly double* ListConstants = All.ListConstants;

        /// <summary>The lists' offsets, laid out as their constants are. Filled-up entries: 0.</summary>
        public static readonly sbyte* ListOffsets = All.ListOffsets;

        /// <summary>The list of each key: [key]. Null in 2D.</summary>
        public static readonly ushort* ListOf = All.ListOf;

        /// <summary>[(index * 4) + axis], index = the gradient number 0..T.Gradients-1. Missing axes are 0.</summary>
        public static readonly double* GradientOf = All.GradientOf;

        private static int PointSlots => T.Axes * T.Points;

        private static int ListSlots => T.ListCount * T.ListBlocks * T.Axes * Vector256<double>.Count;

        private static int GradientSlots => T.Gradients * Vector256<double>.Count;

        /// <summary>The bytes of the block, without the room that aligns it.</summary>
        public static int Bytes => (PointSlots * (sizeof(double) + sizeof(ulong))) + (ListSlots * (sizeof(double) + sizeof(sbyte)))
            + (GradientSlots * sizeof(double)) + (T.KeyCount * sizeof(ushort));

        private static Sections Build()
        {
            int pointSlots = PointSlots;
            int listSlots = ListSlots;
            int gradientSlots = GradientSlots;
            int size = Bytes;
            nint start = RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(Lattice<T>), size + LatticeAlignment - 1);
            nint aligned = (start + LatticeAlignment - 1) & -LatticeAlignment;
            NativeMemory.Clear((void*)aligned, (nuint)size);

            // The wide numbers come first, so that every part stays aligned.
            nint at = aligned;
            Sections all;
            all.PointConstants = Take<double>(ref at, pointSlots);
            all.PointOffsets = Take<ulong>(ref at, pointSlots);
            all.ListConstants = Take<double>(ref at, listSlots);
            all.GradientOf = Take<double>(ref at, gradientSlots);
            ushort* listOf = Take<ushort>(ref at, T.KeyCount);
            all.ListOffsets = Take<sbyte>(ref at, listSlots);
            all.ListOf = T.HasZ ? listOf : null;

            FillPoints(all);
            if (T.HasZ)
            {
                FillLists(all);
            }
            else
            {
                FillLists2D(all);
            }

            FillGradients(all);
            return all;
        }

        private static int OffsetOf(int packed, int axis)
        {
            // A packed point has two bits an axis, the first axis highest.
            return ((packed >> (2 * (T.Axes - 1 - axis))) & 3) - 1;
        }

        private static double ConstantOf(int packed, int axis)
        {
            // What is added to a distance from the cell's origin to get the distance from the point.
            int sum = 0;
            for (int other = 0; other < T.Axes; other++)
            {
                sum += OffsetOf(packed, other);
            }

            // Negated last, so that zero comes out as -0.0.
            return -(OffsetOf(packed, axis) + (sum * T.Squish));
        }

        private static void FillPoints(Sections all)
        {
            const int LowestOffset = -1;
            const int HighestOffset = 2;

            // Every offset of -1..2 along each axis with at most one -1 and at most one 2. The packed numbers in order
            // are the points in order.
            int count = 0;
            for (int packed = 0; packed < 1 << (2 * T.Axes); packed++)
            {
                bool low = false;
                bool high = false;
                bool twice = false;
                for (int axis = 0; axis < T.Axes; axis++)
                {
                    int offset = OffsetOf(packed, axis);
                    twice |= (low && offset == LowestOffset) || (high && offset == HighestOffset);
                    low |= offset == LowestOffset;
                    high |= offset == HighestOffset;
                }

                if (!twice)
                {
                    for (int axis = 0; axis < T.Axes; axis++)
                    {
                        int at = (axis * T.Points) + count;
                        all.PointConstants[at] = ConstantOf(packed, axis);
                        all.PointOffsets[at] = (ulong)OffsetOf(packed, axis);
                    }

                    count++;
                }
            }

            for (; count < T.Points; count++)
            {
                for (int axis = 0; axis < T.Axes; axis++)
                {
                    all.PointConstants[(axis * T.Points) + count] = Never;
                }
            }
        }

        private static void WriteList(Sections all, int list, ReadOnlySpan<byte> entries)
        {
            // The offsets of filled-up entries stay 0, as the memory was cleared.
            for (int entry = 0; entry < entries.Length; entry++)
            {
                for (int axis = 0; axis < T.Axes; axis++)
                {
                    int block = (list * T.ListBlocks) + (entry / Vector256<double>.Count);
                    int at = (((block * T.Axes) + axis) * Vector256<double>.Count) + (entry % Vector256<double>.Count);
                    if (entries[entry] == NoEntry)
                    {
                        all.ListConstants[at] = Never;
                    }
                    else
                    {
                        all.ListConstants[at] = ConstantOf(entries[entry], axis);
                        all.ListOffsets[at] = (sbyte)OffsetOf(entries[entry], axis);
                    }
                }
            }
        }

        private static void FillLists2D(Sections all)
        {
            // The rows are by axis, the first axis lowest, and already in order.
            Span<byte> entries = stackalloc byte[Vector256<double>.Count];
            for (int list = 0; list < T.ListCount; list++)
            {
                for (int entry = 0; entry < entries.Length; entry++)
                {
                    int row = T.CanonicalRows[(list * entries.Length) + entry];
                    entries[entry] = (byte)(((row & 3) << 2) | (row >> 2));
                }

                WriteList(all, list, entries);
            }
        }

        private static void FillLists(Sections all)
        {
            // Every order of the fractions f0..f(D-1) and last, as their ranks 0..D: first the strict orders, then
            // those with ties, for the keys that only points with equal fractions have.
            int ranks = T.Axes + 1;
            int combinations = 1;
            for (int i = 0; i < ranks; i++)
            {
                combinations *= ranks;
            }

            int size = T.ListBlocks * Vector256<double>.Count;
            Span<byte> known = stackalloc byte[T.ListCount * size];
            Span<byte> entries = stackalloc byte[size];
            Span<bool> taken = stackalloc bool[T.KeyCount];
            Span<int> rank = stackalloc int[ranks];
            int count = 0;
            ReadOnlySpan<bool> strictFirst = [true, false];
            foreach (bool strictPass in strictFirst)
            {
                for (int m = 0; m < T.Axes; m++)
                {
                    for (int combination = 0; combination < combinations; combination++)
                    {
                        int rest = combination;
                        int seen = 0;
                        for (int i = ranks - 1; i >= 0; i--)
                        {
                            rank[i] = rest % ranks;
                            seen |= 1 << rank[i];
                            rest /= ranks;
                        }

                        bool strict = seen == (1 << ranks) - 1;
                        int key = KeyOf(rank, m);
                        if (strict == strictPass && !taken[key])
                        {
                            taken[key] = true;
                            ListFor(rank, m, entries);
                            int list = 0;
                            while (list < count && !entries.SequenceEqual(known.Slice(list * size, size)))
                            {
                                list++;
                            }

                            if (list == count)
                            {
                                entries.CopyTo(known.Slice(list * size, size));
                                WriteList(all, list, entries);
                                count++;
                            }

                            all.ListOf[key] = (ushort)list;
                        }
                    }
                }
            }
        }

        private static int KeyOf(ReadOnlySpan<int> rank, int m)
        {
            // The comparisons of ListKey. In 3D the fourth rank is that of last.
            int key = Above(rank, 0, 1) | (Above(rank, 1, 2) << 1) | (Above(rank, 2, 3) << 2)
                | (Above(rank, 3, 0) << 3) | (Above(rank, 0, 2) << 4) | (Above(rank, 1, 3) << 5);
            if (T.HasW)
            {
                // Above the six comparisons of the fractions with each other, each one's with last.
                const int AboveLast = 6;
                for (int axis = 0; axis < T.Axes; axis++)
                {
                    key |= Above(rank, axis, T.Axes) << (AboveLast + axis);
                }
            }

            return key | (m << T.KeyPartShift);
        }

        private static int Above(ReadOnlySpan<int> rank, int one, int other)
        {
            return rank[one] > rank[other] ? 1 : 0;
        }

        private static void ListFor(ReadOnlySpan<int> rank, int m, Span<byte> entries)
        {
            // The axes from the largest fraction to the smallest, and the place of last among them all. Equal ones go from
            // the lower number in 3D and from the higher in 4D.
            Span<int> largest = stackalloc int[T.Axes];
            int place = 0;
            int found = 0;
            for (int value = T.Axes; value >= 0; value--)
            {
                for (int step = 0; step <= T.Axes; step++)
                {
                    int i = T.HasW ? T.Axes - step : step;
                    if (rank[i] == value)
                    {
                        if (i == T.Axes)
                        {
                            place = found;
                        }
                        else
                        {
                            largest[found] = i;
                            found++;
                        }
                    }
                }
            }

            // An entry of a canonical row has its components by size of the fraction, the largest lowest.
            ReadOnlySpan<byte> row = T.CanonicalRows.Slice(((m * (T.Axes + 1)) + place) * entries.Length, entries.Length);
            for (int entry = 0; entry < entries.Length; entry++)
            {
                entries[entry] = row[entry] == NoEntry ? NoEntry : Packed(row[entry], largest);
            }

            // By offset, the first axis first; the entries that fill up are the largest number and stay at the end.
            entries.Sort();
        }

        private static byte Packed(int sorted, ReadOnlySpan<int> largest)
        {
            int packed = 0;
            for (int i = 0; i < T.Axes; i++)
            {
                packed |= ((sorted >> (2 * i)) & 3) << (2 * (T.Axes - 1 - largest[i]));
            }

            return (byte)packed;
        }

        private static void FillGradients(Sections all)
        {
            for (int index = 0; index < T.Gradients; index++)
            {
                // The smallest hash that gives this number: (((h >> 8) * count) >> 24) == index.
                ulong hash = ((((ulong)index << 24) + (ulong)T.Gradients - 1) / (ulong)T.Gradients) << 8;
                GradientsOf<T>(Vector256.Create(hash), out Vector256<double> x, out Vector256<double> y, out Vector256<double> z, out Vector256<double> w);
                int at = index * Vector256<double>.Count;
                all.GradientOf[at] = x.ToScalar();
                all.GradientOf[at + 1] = y.ToScalar();
                all.GradientOf[at + 2] = z.ToScalar();
                all.GradientOf[at + 3] = w.ToScalar();
            }
        }

        /// <summary>Where the parts of the block are.</summary>
        [StructLayout(LayoutKind.Auto)]
        private struct Sections
        {
            public double* PointConstants;
            public ulong* PointOffsets;
            public double* ListConstants;
            public sbyte* ListOffsets;
            public ushort* ListOf;
            public double* GradientOf;
        }
    }

    /// <summary>The items that lie at an address in memory that this library laid out itself.</summary>
    /// <typeparam name="TItem">What lies there.</typeparam>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe TItem* At<TItem>(nint address)
        where TItem : unmanaged
    {
        // UGG override: UGG4002
        // Why: The memory is this library's own and it laid it out; this is where a part of it gets its type.
        return (TItem*)address;
    }

    private static unsafe TItem* Take<TItem>(ref nint at, int count)
        where TItem : unmanaged
    {
        // The part that starts here; the address moves past it.
        TItem* part = At<TItem>(at);
        at += count * sizeof(TItem);
        return part;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe Vector256<ulong> OffsetWords(sbyte* offsets)
    {
        return Avx2.IsSupported
            ? Avx2.ConvertToVector256Int64(offsets).AsUInt64()
            : Vector256.Create(offsets[0], offsets[1], offsets[2], offsets[3]).AsUInt64();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void HashPoints<T>(long seed, Vector256<ulong> cell, int first, ulong* words, ulong* hashes)
        where T : struct, IDimension
    {
        // Hashes HashedTogether of a cell's lattice points, from point number first on. The cell has its word for each axis;
        // words is room for the points' words, MostAxes times HashedTogether of them.
        ulong* offsets = Lattice<T>.PointOffsets;
        for (int axis = 0; axis < T.Axes; axis++)
        {
            var index = Vector256.Create(cell.GetElement(axis));
            for (int at = 0; at < HashedTogether; at += Vector256<ulong>.Count)
            {
                (index + Vector256.Load(offsets + (axis * T.Points) + first + at)).Store(words + (axis * HashedTogether) + at);
            }
        }

        HashSixteen<T>(seed, words, hashes);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void HashSixteen<T>(long seed, ulong* words, ulong* hashes)
        where T : struct, IDimension
    {
        // The hashes of 16 lattice points: 4 vectors of 4, interleaved so that the multiplier is always busy.
        // words is [((axis * 4) + vector) * 4 + lane]: the low 32 bits of each are the lattice point's coordinate, the high
        // bits are anything. hashes is [(vector * 4) + lane]: the low 32 bits of each are a ^ b after the last round, the
        // high bits are anything.
        if (!Avx2.IsSupported)
        {
            for (int vector = 0; vector < Vector256<ulong>.Count; vector++)
            {
                Vector256<ulong> z = T.HasZ ? WordsAt(words, 2, vector) : default;
                Vector256<ulong> w = T.HasW ? WordsAt(words, 3, vector) : default;
                HashEach<T>(seed, WordsAt(words, 0, vector), WordsAt(words, 1, vector), z, w).Store(hashes + (vector * Vector256<ulong>.Count));
            }

            return;
        }

        var start = Vector256.Create((ulong)HashStartA);
        Vector256<ulong> a = WordsAt(words, 0, 0) ^ start;
        Vector256<ulong> b = WordsAt(words, 0, 1) ^ start;
        Vector256<ulong> c = WordsAt(words, 0, 2) ^ start;
        Vector256<ulong> d = WordsAt(words, 0, 3) ^ start;
        var b0 = Vector256.Create((ulong)HashStartB);
        Vector256<ulong> b1 = b0;
        Vector256<ulong> b2 = b0;
        Vector256<ulong> b3 = b0;
        HashStep(true, true, ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, WordsAt(words, 1, 0), WordsAt(words, 1, 1), WordsAt(words, 1, 2), WordsAt(words, 1, 3));
        if (T.HasZ)
        {
            HashStep(true, true, ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, WordsAt(words, 2, 0), WordsAt(words, 2, 1), WordsAt(words, 2, 2), WordsAt(words, 2, 3));
        }

        if (T.HasW)
        {
            HashStep(true, true, ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, WordsAt(words, 3, 0), WordsAt(words, 3, 1), WordsAt(words, 3, 2), WordsAt(words, 3, 3));
        }

        HashFinish(true, true, seed, ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3);
        a.Store(hashes);
        b.Store(hashes + Vector256<ulong>.Count);
        c.Store(hashes + (2 * Vector256<ulong>.Count));
        d.Store(hashes + (3 * Vector256<ulong>.Count));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe Vector256<ulong> WordsAt(ulong* words, int axis, int vector)
    {
        return Vector256.Load(words + (((axis * Vector256<ulong>.Count) + vector) * Vector256<ulong>.Count));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void HashStep(
        bool second,
        bool allFour,
        ref Vector256<ulong> a,
        ref Vector256<ulong> b,
        ref Vector256<ulong> c,
        ref Vector256<ulong> d,
        ref Vector256<ulong> b0,
        ref Vector256<ulong> b1,
        ref Vector256<ulong> b2,
        ref Vector256<ulong> b3,
        Vector256<ulong> wordA,
        Vector256<ulong> wordB,
        Vector256<ulong> wordC,
        Vector256<ulong> wordD)
    {
        // One round for 1, 2 or 4 vectors of states, with AVX2. The two questions are constants at every call, and the
        // states and words beyond their answers are not touched. On entry a state already holds the round's word. The
        // next round's word goes into the half that is ready early, so that only one operation waits for the product:
        // a = (b ^ word) ^ high half of the product.
        StepPreXor(ref a, ref b0, wordA);
        if (second)
        {
            StepPreXorShift(ref b, ref b1, wordB);
        }

        if (allFour)
        {
            StepPreXor(ref c, ref b2, wordC);
            StepPreXorShift(ref d, ref b3, wordD);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void HashFinish(
        bool second,
        bool allFour,
        long seed,
        ref Vector256<ulong> a,
        ref Vector256<ulong> b,
        ref Vector256<ulong> c,
        ref Vector256<ulong> d,
        ref Vector256<ulong> b0,
        ref Vector256<ulong> b1,
        ref Vector256<ulong> b2,
        ref Vector256<ulong> b3)
    {
        // The rounds after the coordinates. Leaves each state's hash in a, b, c and d.
        var word = Vector256.Create((ulong)HashBeforeSeed1);
        HashStep(second, allFour, ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, word, word, word, word);
        word = Vector256.Create((ulong)HashBeforeSeed2);
        HashStep(second, allFour, ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, word, word, word, word);
        word = Vector256.Create((ulong)(HashAfterSeed1 ^ unchecked((uint)seed)));
        HashStep(second, allFour, ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, word, word, word, word);
        var seedHigh = Vector256.Create(unchecked((ulong)seed) >> 32);
        b0 ^= seedHigh;
        b1 ^= seedHigh;
        b2 ^= seedHigh;
        b3 ^= seedHigh;
        word = Vector256.Create((ulong)HashAfterSeed2);
        HashStep(second, allFour, ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, word, word, word, word);
        word = Vector256.Create((ulong)HashAfterSeed3);
        HashStep(second, allFour, ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, word, word, word, word);
        word = Vector256.Create((ulong)HashAfterSeed4);
        HashStep(second, allFour, ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, word, word, word, word);
        word = Vector256.Create((ulong)HashAfterSeed5);
        HashStep(second, allFour, ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, word, word, word, word);

        // The last round's two halves, mixed.
        Vector256<ulong> last = MultiplyHash(a);
        a = b0 ^ Avx2.Shuffle(last.AsUInt32(), HighHalves).AsUInt64() ^ last;
        if (second)
        {
            last = MultiplyHash(b);
            b = b1 ^ (last >>> 32) ^ last;
        }

        if (allFour)
        {
            last = MultiplyHash(c);
            c = b2 ^ Avx2.Shuffle(last.AsUInt32(), HighHalves).AsUInt64() ^ last;
            last = MultiplyHash(d);
            d = b3 ^ (last >>> 32) ^ last;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> MultiplyHash(Vector256<ulong> a)
    {
        // The 64-bit product of each lane's low half and the hash's multiplier.
        return Avx2.Multiply(a.AsUInt32(), Vector256.Create(HashMultiplier));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StepPreXor(ref Vector256<ulong> a, ref Vector256<ulong> b, Vector256<ulong> word)
    {
        Vector256<ulong> product = MultiplyHash(a);
        a = b ^ word ^ Avx2.Shuffle(product.AsUInt32(), HighHalves).AsUInt64();
        b = product;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StepPreXorShift(ref Vector256<ulong> a, ref Vector256<ulong> b, Vector256<ulong> word)
    {
        // A shift in place of the shuffle, so that neighbouring chains use different parts of the processor.
        Vector256<ulong> product = MultiplyHash(a);
        a = b ^ word ^ (product >>> 32);
        b = product;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> HashEach<T>(long seed, Vector256<ulong> x, Vector256<ulong> y, Vector256<ulong> z, Vector256<ulong> w)
        where T : struct, IDimension
    {
        // Four scalar states, each round for all four before the next, so that their multiplications can be under way
        // together.
        uint a0 = HashStartA ^ unchecked((uint)x.GetElement(0));
        uint a1 = HashStartA ^ unchecked((uint)x.GetElement(1));
        uint a2 = HashStartA ^ unchecked((uint)x.GetElement(2));
        uint a3 = HashStartA ^ unchecked((uint)x.GetElement(3));
        uint b0 = HashStartB;
        uint b1 = HashStartB;
        uint b2 = HashStartB;
        uint b3 = HashStartB;
        TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, y);
        if (T.HasZ)
        {
            TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, z);
        }

        if (T.HasW)
        {
            TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, w);
        }

        TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, Vector256.Create((ulong)HashBeforeSeed1));
        TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, Vector256.Create((ulong)HashBeforeSeed2));
        TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, Vector256.Create((ulong)(HashAfterSeed1 ^ unchecked((uint)seed))));
        uint high = unchecked((uint)(seed >> 32));
        b0 ^= high;
        b1 ^= high;
        b2 ^= high;
        b3 ^= high;
        TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, Vector256.Create((ulong)HashAfterSeed2));
        TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, Vector256.Create((ulong)HashAfterSeed3));
        TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, Vector256.Create((ulong)HashAfterSeed4));
        TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, Vector256.Create((ulong)HashAfterSeed5));
        return Vector256.Create((ulong)Last(a0, b0), Last(a1, b1), Last(a2, b2), Last(a3, b3));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Turn(ref uint a, ref uint b, uint word)
    {
        // HashStep for one state.
        ulong product = (ulong)a * HashMultiplier;
        a = b ^ word ^ (uint)(product >> 32);
        b = unchecked((uint)product);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TurnEach(ref uint a0, ref uint b0, ref uint a1, ref uint b1, ref uint a2, ref uint b2, ref uint a3, ref uint b3, Vector256<ulong> words)
    {
        Turn(ref a0, ref b0, unchecked((uint)words.GetElement(0)));
        Turn(ref a1, ref b1, unchecked((uint)words.GetElement(1)));
        Turn(ref a2, ref b2, unchecked((uint)words.GetElement(2)));
        Turn(ref a3, ref b3, unchecked((uint)words.GetElement(3)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Last(uint a, uint b)
    {
        // The last round's two halves, mixed.
        ulong product = (ulong)a * HashMultiplier;
        return b ^ (uint)(product >> 32) ^ unchecked((uint)product);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void GradientsOf<T>(Vector256<ulong> hashes, out Vector256<double> gx, out Vector256<double> gy, out Vector256<double> gz, out Vector256<double> gw)
        where T : struct, IDimension
    {
        // Axes that the dimension doesn't have come back as 0.
        var sign = Vector256.Create(1UL << 63);
        if (!T.HasZ)
        {
            // The number is the hash's top 3 bits: bit 29 swaps the 5 and the 2, bit 30 negates x, bit 31 negates y.
            Vector256<ulong> five = Vector256.Create(5.0).AsUInt64();
            Vector256<ulong> two = Vector256.Create(2.0).AsUInt64();
            Vector256<ulong> swapped = (five ^ two) & Vector256.Equals((hashes >>> 29) & Vector256<ulong>.One, Vector256<ulong>.One);
            gx = (five ^ swapped ^ ((hashes << 33) & sign)).AsDouble();
            gy = (two ^ swapped ^ ((hashes << 32) & sign)).AsDouble();
            gz = default;
            gw = default;
        }
        else if (!T.HasW)
        {
            Gradient3DFromHash(hashes, out gx, out gy, out gz);
            gw = default;
        }
        else
        {
            // Bits 26 and 27 say which axis has the 3, bits 28..31 which axes are negative.
            Vector256<ulong> one = Vector256.Create(1.0).AsUInt64();
            Vector256<ulong> other = one ^ Vector256.Create(3.0).AsUInt64();
            Vector256<ulong> axis = (hashes >>> 26) & Vector256.Create(3UL);
            gx = (one ^ (other & Vector256.Equals(axis, Vector256<ulong>.Zero)) ^ ((hashes << 35) & sign)).AsDouble();
            gy = (one ^ (other & Vector256.Equals(axis, Vector256<ulong>.One)) ^ ((hashes << 34) & sign)).AsDouble();
            gz = (one ^ (other & Vector256.Equals(axis, Vector256.Create(2UL))) ^ ((hashes << 33) & sign)).AsDouble();
            gw = (one ^ (other & Vector256.Equals(axis, Vector256.Create(3UL))) ^ ((hashes << 32) & sign)).AsDouble();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Gradient3DFromHash(Vector256<ulong> hashes, out Vector256<double> gx, out Vector256<double> gy, out Vector256<double> gz)
    {
        // Top 3 bits give the signs; the 21 bits below them are shifted into the high 32-bit halves so 32-bit signed
        // comparisons against SecondAxis and ThirdAxis select which component has magnitude 11. Because other has zero
        // low 32-bit halves, the comparison masks need no copying into the low halves.
        var sign = Vector256.Create(1UL << 63);
        Vector256<ulong> four = Vector256.Create(4.0).AsUInt64();
        Vector256<ulong> other = four ^ Vector256.Create(11.0).AsUInt64();
        Vector256<int> shifted = ((hashes << 35) ^ sign).AsInt32();
        Vector256<ulong> isX = Vector256.GreaterThan(Vector256.Create(unchecked((int)(SecondAxis << 3) ^ int.MinValue)), shifted).AsUInt64();
        Vector256<ulong> belowZ = Vector256.GreaterThan(Vector256.Create(unchecked((int)(ThirdAxis << 3) ^ int.MinValue)), shifted).AsUInt64();
        Vector256<ulong> s32 = hashes << 32;
        gx = (four ^ Vector256.AndNot(sign, hashes << 34) ^ (other & isX)).AsDouble();
        gy = (four ^ ((s32 + s32) & sign) ^ Vector256.AndNot(other & belowZ, isX)).AsDouble();
        gz = (four ^ (s32 & sign) ^ Vector256.AndNot(other, belowZ)).AsDouble();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> GradientNumbers<T>(Vector256<ulong> hashes)
        where T : struct, IDimension
    {
        // (((hash & 0xFFFFFFFF) >> 8) * T.Gradients) >> 24 in each 64-bit lane.
        // With AVX2 the product reads the low halves of the lanes only. Without it, 32-bit products with the count in the
        // low half of each lane and 0 in the high half give the same: a product is below 2^32.
        Vector256<uint> top = hashes.AsUInt32() >>> 8;
        Vector256<ulong> product = Avx2.IsSupported
            ? Avx2.Multiply(top, Vector256.Create((uint)T.Gradients))
            : (top * Vector256.Create((ulong)T.Gradients).AsUInt32()).AsUInt64();
        return product >>> 24;
    }

    /// <summary>
    /// The canonical rows. 2D: the five lists, an entry's two bits an axis, the first axis lowest, offset plus one.
    /// 3D and 4D: one row for each whole part of the fractions' sum and each place of last among the fractions (0 =
    /// largest), an entry's two bits for each fraction from the largest to the smallest, and 0xFF for no point.
    /// </summary>
    private static ReadOnlySpan<byte> CanonicalRows2D =>
    [
        0x05, 0x09, 0x06, 0x0A, 0x05, 0x09, 0x02, 0x06,
        0x08, 0x05, 0x09, 0x06, 0x09, 0x06, 0x0A, 0x07,
        0x09, 0x0D, 0x06, 0x0A,
    ];

    private static ReadOnlySpan<byte> CanonicalRows3D =>
    [
        0x15, 0x25, 0x09, 0x19, 0x12, 0x06, 0x16, 0x0A,
        0x15, 0x25, 0x09, 0x19, 0x12, 0x06, 0x16, 0x0A,
        0x15, 0x25, 0x09, 0x19, 0x06, 0x16, 0x0A, 0x1A,
        0x15, 0x25, 0x19, 0x29, 0x16, 0x26, 0x0A, 0x1A,
        0x15, 0x25, 0x19, 0x29, 0x16, 0x26, 0x0A, 0x1A,
        0x25, 0x19, 0x29, 0x16, 0x26, 0x0A, 0x1A, 0x17,
        0x25, 0x19, 0x29, 0x16, 0x26, 0x0A, 0x1A, 0x17,
        0x25, 0x19, 0x29, 0x16, 0x26, 0x1A, 0x2A, 0x17,
        0x25, 0x19, 0x29, 0x16, 0x26, 0x1A, 0x2A, 0x17,
        0x29, 0x16, 0x26, 0x1A, 0x2A, 0x17, 0x27, 0x1B,
        0x29, 0x26, 0x1A, 0x2A, 0x1E, 0x17, 0x27, 0x1B,
        0x29, 0x26, 0x1A, 0x2A, 0x1E, 0x17, 0x27, 0x1B,
    ];

    private static ReadOnlySpan<byte> CanonicalRows4D =>
    [
        0x55, 0x95, 0x25, 0x65, 0x49, 0x19, 0x59, 0x52, 0x46, 0x16, 0x56, 0x4A, 0x1A, 0xFF, 0xFF, 0xFF,
        0x55, 0x95, 0x65, 0x49, 0x19, 0x59, 0x52, 0x46, 0x16, 0x56, 0x26, 0x4A, 0x1A, 0xFF, 0xFF, 0xFF,
        0x55, 0x95, 0x65, 0x49, 0x19, 0x59, 0x46, 0x16, 0x56, 0x26, 0x4A, 0x1A, 0x5A, 0xFF, 0xFF, 0xFF,
        0x55, 0x95, 0x65, 0x59, 0x29, 0x69, 0x16, 0x56, 0x26, 0x66, 0x4A, 0x1A, 0x5A, 0xFF, 0xFF, 0xFF,
        0x55, 0x95, 0x65, 0x59, 0x29, 0x69, 0x56, 0x96, 0x26, 0x66, 0x4A, 0x1A, 0x5A, 0xFF, 0xFF, 0xFF,
        0x55, 0x95, 0x65, 0xA5, 0x59, 0x99, 0x29, 0x69, 0x56, 0x96, 0x26, 0x66, 0x4A, 0x1A, 0x5A, 0x2A,
        0x95, 0x65, 0xA5, 0x59, 0x99, 0x29, 0x69, 0x56, 0x96, 0x26, 0x66, 0x4A, 0x1A, 0x5A, 0x2A, 0x57,
        0x95, 0x65, 0xA5, 0x59, 0x99, 0x29, 0x69, 0x56, 0x96, 0x26, 0x66, 0x4A, 0x1A, 0x5A, 0x2A, 0x57,
        0x95, 0x65, 0xA5, 0x59, 0x99, 0x29, 0x69, 0x56, 0x96, 0x26, 0x66, 0x1A, 0x5A, 0x2A, 0x6A, 0x57,
        0x95, 0x65, 0xA5, 0x59, 0x99, 0x69, 0xA9, 0x56, 0x96, 0x66, 0xA6, 0x5A, 0x9A, 0x2A, 0x6A, 0x57,
        0x95, 0x65, 0xA5, 0x59, 0x99, 0x69, 0xA9, 0x56, 0x96, 0x66, 0xA6, 0x5A, 0x9A, 0x2A, 0x6A, 0x57,
        0xA5, 0x99, 0x69, 0xA9, 0x56, 0x96, 0x66, 0xA6, 0x5A, 0x9A, 0x2A, 0x6A, 0x57, 0x97, 0x67, 0x5B,
        0xA5, 0x99, 0x69, 0xA9, 0x96, 0x66, 0xA6, 0x5A, 0x9A, 0x2A, 0x6A, 0x5E, 0x57, 0x97, 0x67, 0x5B,
        0xA5, 0x99, 0x69, 0xA9, 0x96, 0x66, 0xA6, 0x5A, 0x9A, 0x2A, 0x6A, 0x5E, 0x57, 0x97, 0x67, 0x5B,
        0xA5, 0x99, 0x69, 0xA9, 0x96, 0x66, 0xA6, 0x5A, 0x9A, 0x6A, 0xAA, 0x5E, 0x57, 0x97, 0x67, 0x5B,
        0x69, 0xA9, 0x96, 0x66, 0xA6, 0x5A, 0x9A, 0x6A, 0xAA, 0x5E, 0x97, 0x67, 0x5B, 0xFF, 0xFF, 0xFF,
        0xA9, 0x96, 0x66, 0xA6, 0x5A, 0x9A, 0x6A, 0xAA, 0x5E, 0x97, 0x67, 0x5B, 0x6B, 0xFF, 0xFF, 0xFF,
        0xA9, 0xA6, 0x5A, 0x9A, 0x6A, 0xAA, 0x5E, 0x9E, 0x6E, 0x67, 0x5B, 0x9B, 0x6B, 0xFF, 0xFF, 0xFF,
        0xA9, 0xA6, 0x9A, 0x6A, 0xAA, 0x7A, 0x5E, 0x9E, 0x6E, 0x67, 0x5B, 0x9B, 0x6B, 0xFF, 0xFF, 0xFF,
        0xA9, 0xA6, 0x9A, 0x6A, 0xAA, 0x7A, 0x5E, 0x9E, 0x6E, 0xA7, 0x5B, 0x9B, 0x6B, 0xFF, 0xFF, 0xFF,
    ];
}
