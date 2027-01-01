using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Supprocom.OpenSimplexNoise;

public sealed partial class OpenSimplexNoise
{
    // The numbers of the lattice, which all follow from a few rules and the canonical rows at the end of this file, and
    // what more than one way does with lattice points: taking their offsets, hashing them and taking their gradients.

    /// <summary>A constant so far away that its point is never in reach, and small enough that all its products are finite.</summary>
    private const double Never = 1_000_000.0;

    /// <summary>The entry of a list that only fills it up.</summary>
    private const byte NoEntry = 0xFF;

    /// <summary>The most axes a point has.</summary>
    // UGG override: UGG7001
    // Why: The noise is defined in 2, 3 and 4 dimensions, so no point has an axis that this leaves out.
    private const int MostAxes = 4;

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

        /// <summary>What 1 of the cell's part adds to a key.</summary>
        static abstract double KeyPart { get; }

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

        public static double KeyPart => 0.0;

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

        public static double KeyPart => 64.0;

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

        public static double KeyPart => 1024.0;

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
        /// <summary>The block that all the pointers below lead into. It is the first field, so it is filled before them.</summary>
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
            foreach (bool strictPass in (ReadOnlySpan<bool>)[true, false])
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

            return key | (m * (int)T.KeyPart);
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
                GradientsOf<T, Halves>(Halves.Create(hash), out Vector256<double> x, out Vector256<double> y, out Vector256<double> z, out Vector256<double> w);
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
    /// <param name="address">Where the first item lies.</param>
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
    private static unsafe V HashPoints<T, V>(long seed, uint cx, uint cy, uint cz, uint cw, int first)
        where T : struct, IDimension
        where V : struct, ILanes<V>
    {
        // Hashes four of a cell's lattice points, from point number first on. The cell has its index for each axis.
        ulong* offsets = Lattice<T>.PointOffsets + first;
        return Hash<T, V>(
            seed,
            V.Create(cx) + V.Load(offsets),
            V.Create(cy) + V.Load(offsets + T.Points),
            T.HasZ ? V.Create(cz) + V.Load(offsets + (2 * T.Points)) : default,
            T.HasW ? V.Create(cw) + V.Load(offsets + (3 * T.Points)) : default);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Hash<T, V>(long seed, V x, V y, V z, V w)
        where T : struct, IDimension
        where V : struct, ILanes<V>
    {
        // The hashes of four lattice points. The low 32 bits of each lane of x to w are a point's coordinate and those of
        // the result its hash; the high bits of both are anything.
        V multiplier = V.Create(HashMultiplier);
        V a = x ^ V.Create(HashStartA);
        V b = V.Create(HashStartB);
        Round(ref a, ref b, y, multiplier);
        if (T.HasZ)
        {
            Round(ref a, ref b, z, multiplier);
        }

        if (T.HasW)
        {
            Round(ref a, ref b, w, multiplier);
        }

        Round(ref a, ref b, V.Create(HashBeforeSeed1), multiplier);
        Round(ref a, ref b, V.Create(HashBeforeSeed2), multiplier);
        Round(ref a, ref b, V.Create(HashAfterSeed1 ^ unchecked((uint)seed)), multiplier);
        b ^= V.Create(unchecked((ulong)seed) >> 32);
        Round(ref a, ref b, V.Create(HashAfterSeed2), multiplier);
        Round(ref a, ref b, V.Create(HashAfterSeed3), multiplier);
        Round(ref a, ref b, V.Create(HashAfterSeed4), multiplier);
        Round(ref a, ref b, V.Create(HashAfterSeed5), multiplier);

        // The last round's two halves, mixed.
        V product = V.Product(a, multiplier);
        return b ^ (product >>> 32) ^ product;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Round<V>(ref V a, ref V b, V word, V multiplier)
        where V : struct, ILanes<V>
    {
        V product = V.Product(a, multiplier);
        a = b ^ word ^ (product >>> 32);
        b = product;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void GradientsOf<T, V>(V hashes, out Vector256<double> gx, out Vector256<double> gy, out Vector256<double> gz, out Vector256<double> gw)
        where T : struct, IDimension
        where V : struct, ILanes<V>
    {
        // The gradients that four hashes choose. Axes that the dimension doesn't have come back as 0.
        V sign = V.Create(1UL << 63);
        V one = V.Create(1UL);
        if (!T.HasZ)
        {
            // The number is the hash's top 3 bits: bit 29 swaps the 5 and the 2, bit 30 negates x, bit 31 negates y.
            V five = V.Create(BitConverter.DoubleToUInt64Bits(5.0));
            V two = V.Create(BitConverter.DoubleToUInt64Bits(2.0));
            V swapped = (five ^ two) & V.Equal((hashes >>> 29) & one, one);
            gx = (five ^ swapped ^ ((hashes << 33) & sign)).ToDoubles();
            gy = (two ^ swapped ^ ((hashes << 32) & sign)).ToDoubles();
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
            V size = V.Create(BitConverter.DoubleToUInt64Bits(1.0));
            V other = size ^ V.Create(BitConverter.DoubleToUInt64Bits(3.0));
            V axis = (hashes >>> 26) & V.Create(3UL);
            gx = (size ^ (other & V.Equal(axis, V.Create(0UL))) ^ ((hashes << 35) & sign)).ToDoubles();
            gy = (size ^ (other & V.Equal(axis, one)) ^ ((hashes << 34) & sign)).ToDoubles();
            gz = (size ^ (other & V.Equal(axis, V.Create(2UL))) ^ ((hashes << 33) & sign)).ToDoubles();
            gw = (size ^ (other & V.Equal(axis, V.Create(3UL))) ^ ((hashes << 32) & sign)).ToDoubles();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Gradient3DFromHash<V>(V hashes, out Vector256<double> gx, out Vector256<double> gy, out Vector256<double> gz)
        where V : struct, ILanes<V>
    {
        // Top 3 bits give the signs; the 21 bits below them are shifted into the high 32-bit halves so 32-bit signed
        // comparisons against SecondAxis and ThirdAxis select which component has magnitude 11. Because other has zero
        // low 32-bit halves, the comparison masks need no copying into the low halves.
        V sign = V.Create(1UL << 63);
        V four = V.Create(BitConverter.DoubleToUInt64Bits(4.0));
        V other = four ^ V.Create(BitConverter.DoubleToUInt64Bits(11.0));
        V shifted = (hashes << 35) ^ sign;
        V isX = V.GreaterParts(BothParts<V>(unchecked((int)(SecondAxis << 3) ^ int.MinValue)), shifted);
        V belowZ = V.GreaterParts(BothParts<V>(unchecked((int)(ThirdAxis << 3) ^ int.MinValue)), shifted);
        V s32 = hashes << 32;
        gx = (four ^ V.AndNot(sign, hashes << 34) ^ (other & isX)).ToDoubles();
        gy = (four ^ ((s32 + s32) & sign) ^ V.AndNot(other & belowZ, isX)).ToDoubles();
        gz = (four ^ (s32 & sign) ^ V.AndNot(other, belowZ)).ToDoubles();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V BothParts<V>(int number)
        where V : struct, ILanes<V>
    {
        // The number in both 32-bit parts of every lane.
        return V.Create(unchecked((uint)number * 0x0000_0001_0000_0001UL));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V GradientNumbers<T, V>(V hashes)
        where T : struct, IDimension
        where V : struct, ILanes<V>
    {
        // (((hash & 0xFFFFFFFF) >> 8) * T.Gradients) >> 24 in each 64-bit lane.
        return V.Product((hashes << 32) >>> 40, V.Create((ulong)T.Gradients)) >>> 24;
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
