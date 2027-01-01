using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Supprocom.OpenSimplexNoise;

public sealed partial class OpenSimplexNoise
{
    // Lists of points, in chunks. Four short loops follow one another and hand over through small buffers on the stack:
    // the points' cells and lists, the gradient sets they need, the hashes of the missing sets, and the sums. In the sums
    // the four lanes of a vector are four entries of one point's list, so a list's numbers are loaded as they lie.
    //
    // A set is the ready gradients of one cell's one list: [(((block * T.Axes) + axis) * 4) + lane].
    // Per point values lie per axis: [(axis * ChunkPoints) + point].

    /// <summary>The points that go through the loops together.</summary>
    // UGG override: UGG7001
    // Why: This sizes buffers on the stack, so another number changes speed and no value.
    private const int ChunkPoints = 32;

    /// <summary>The sets kept in 3D and 4D, a power of two and at least twice a chunk.</summary>
    // UGG override: UGG7001
    // Why: This sizes a stack cache: a set evicted from it is hashed again, changing speed and no value.
    private const int RingSets = 64;

    /// <summary>The bits of a slot of the index of sets.</summary>
    // UGG override: UGG7001
    // Why: This sizes a stack cache's index: a set it loses is hashed again, changing speed and no value.
    private const int IndexBits = 7;

    /// <summary>The slots of the index of sets.</summary>
    // UGG override: UGG7001
    // Why: This sizes a stack cache's index: a set it loses is hashed again, changing speed and no value.
    private const int IndexSlots = 1 << IndexBits;

    /// <summary>Takes a number to the next one of the index's hash.</summary>
    // UGG override: UGG7001
    // Why: This spreads sets over the index: another number changes speed and no value.
    private const uint SlotStep = 1009u;

    /// <summary>Brings the index's hash into its top bits.</summary>
    // UGG override: UGG7001
    // Why: This spreads sets over the index: another number changes speed and no value.
    private const uint SlotSpread = 0x9E3779B1u;

    /// <summary>Where the loops find their buffers, all on the stack of the call.</summary>
    [StructLayout(LayoutKind.Auto)]
    private unsafe struct ListBuffers
    {
        public double* Distances;
        public ulong* Words;
        public int* Lists;
        public int* Use;
        public int* MissPoints;
        public int* MissSets;
        public double* Ring;
        public Vector128<uint>* Keys;
        public int* KeyLists;
        public byte* Index;
    }

    [SkipLocalsInit]
    private static unsafe void Lists<T>(long seed, ReadOnlySpan<double> x, ReadOnlySpan<double> y, ReadOnlySpan<double> z, ReadOnlySpan<double> w, Span<double> destination)
        where T : struct, IDimension
    {
        // The coordinates that the dimension has are as long as the destination, the others are empty. The destination may
        // be the same memory as a coordinate span. Every value has the bits of the single call.
        // 2D keeps no sets from one chunk to the next, only from one point to the next one in a chunk.
        int sets = T.ListSets;
        double* distances = stackalloc double[T.Axes * ChunkPoints];
        // One word and one list before the first: 2D compares each point with the one before it, and drops what that
        // says about the first.
        ulong* words = stackalloc ulong[(T.Axes * ChunkPoints) + 1];
        int* lists = stackalloc int[ChunkPoints + 1];
        int* use = stackalloc int[ChunkPoints];
        int* missPoints = stackalloc int[ChunkPoints];
        int* missSets = stackalloc int[ChunkPoints];
        Span<double> values = stackalloc double[ChunkPoints];

        // One set more than the ring holds, for hashes that nobody reads.
        double* ring = stackalloc double[(sets + 1) * T.ListBlocks * T.Axes * Vector256<double>.Count];
        Vector128<uint>* keys = stackalloc Vector128<uint>[RingSets];
        int* keyLists = stackalloc int[RingSets];
        byte* index = stackalloc byte[IndexSlots];
        var buffers = new ListBuffers
        {
            Distances = distances,
            Words = words + 1,
            Lists = lists + 1,
            Use = use,
            MissPoints = missPoints,
            MissSets = missSets,
            Ring = ring,
            Keys = keys,
            KeyLists = keyLists,
            Index = index,
        };
        Prepare(ref buffers);
        fixed (double* px = x, py = y, pz = z, pw = w, result = values)
        {
            int at = 0;
            int next = 0;
            while (destination.Length - at >= Vector256<double>.Count)
            {
                // UGG override: UGG3104
                // Why: This takes the next chunk, and the loop takes what is left, so no point is passed over.
                int count = Math.Min(ChunkPoints, (destination.Length - at) & -Vector256<double>.Count);
                uint special = Chunk<T>(seed, px + at, py + at, T.HasZ ? pz + at : null, T.HasW ? pw + at : null, count, ref buffers, ref next, result);

                // The single call may refuse a point, so the values before it are written first. That leaves this point's
                // coordinates and the later ones, even if the destination is one of them.
                int written = 0;
                for (; special != 0; special &= special - 1)
                {
                    int n = BitOperations.TrailingZeroCount(special);
                    values[written..n].CopyTo(destination[(at + written)..]);
                    written = n;
                    result[n] = Single<T>(seed, px[at + n], py[at + n], Coordinate<T>(pz, 2, at + n), Coordinate<T>(pw, 3, at + n));
                }

                values[written..count].CopyTo(destination[(at + written)..]);
                at += count;
            }

            for (; at < destination.Length; at++)
            {
                destination[at] = Single<T>(seed, px[at], py[at], Coordinate<T>(pz, 2, at), Coordinate<T>(pw, 3, at));
            }
        }
    }

    private static unsafe void Prepare(ref ListBuffers buffers)
    {
        // No set is kept yet.
        for (int set = 0; set < RingSets; set += Vector256<int>.Count)
        {
            Vector256<int>.AllBitsSet.Store(buffers.KeyLists + set);
        }

        new Span<byte>(buffers.Index, IndexSlots).Clear();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe uint Chunk<T>(
        long seed, double* px, double* py, double* pz, double* pw, int count, ref ListBuffers buffers, ref int next, double* result)
        where T : struct, IDimension
    {
        // The four loops over one chunk. Returns a bit for each point that the single call has to calculate.
        uint special = PlaceCells<T>(px, py, pz, pw, count, buffers.Distances, buffers.Words, buffers.Lists);
        int misses;
        if (T.HasZ)
        {
            misses = FindSets<T>(count, next, ref buffers);
            next = (next + misses) & (RingSets - 1);
        }
        else
        {
            misses = FindRuns(count, ref buffers);
        }

        HashMisses<T>(seed, misses, ref buffers);
        return special | Sums<T>(count, buffers.Distances, buffers.Lists, buffers.Use, buffers.Ring, result);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe uint PlaceCells<T>(double* px, double* py, double* pz, double* pw, int count, double* distances, ulong* words, int* lists)
        where T : struct, IDimension
    {
        // Loop 1, four points in the lanes: the distances to the cell's origin, the cell's words and the list of each point.
        // Returns a bit for each point that the single call has to calculate: far out, NaN, or in a corner zone.
        uint special = 0;
        for (int n = 0; n < count; n += Vector256<double>.Count)
        {
            special |= PlaceFour<T>(px + n, py + n, T.HasZ ? pz + n : null, T.HasW ? pw + n : null, distances + n, words + n, lists + n) << n;
        }

        return special;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe uint PlaceFour<T>(double* px, double* py, double* pz, double* pw, double* distances, ulong* words, int* lists)
        where T : struct, IDimension
    {
        var c0 = Vector256.Load(px);
        var c1 = Vector256.Load(py);
        Vector256<double> c2 = T.HasZ ? Vector256.Load(pz) : default;
        Vector256<double> c3 = T.HasW ? Vector256.Load(pw) : default;
        Vector256<double> sum = c0 + c1;
        if (T.HasZ)
        {
            sum += c2;
        }

        if (T.HasW)
        {
            sum += c3;
        }

        Vector256<double> offset = sum * Vector256.Create(T.Stretch);
        Vector256<double> s0 = c0 + offset;
        Vector256<double> s1 = c1 + offset;
        Vector256<double> s2 = c2 + offset;
        Vector256<double> s3 = c3 + offset;
        var floor0 = Vector256.Floor(s0);
        var floor1 = Vector256.Floor(s1);
        var floor2 = Vector256.Floor(s2);
        var floor3 = Vector256.Floor(s3);
        Vector256<double> floorSum = floor0 + floor1;
        if (T.HasZ)
        {
            floorSum += floor2;
        }

        if (T.HasW)
        {
            floorSum += floor3;
        }

        Vector256<double> squish = floorSum * Vector256.Create(T.Squish);
        Place(c0, floor0, squish, distances, words);
        Place(c1, floor1, squish, distances + ChunkPoints, words + ChunkPoints);
        if (T.HasZ)
        {
            Place(c2, floor2, squish, distances + (2 * ChunkPoints), words + (2 * ChunkPoints));
        }

        if (T.HasW)
        {
            Place(c3, floor3, squish, distances + (3 * ChunkPoints), words + (3 * ChunkPoints));
        }

        StoreLists<T>(s0 - floor0, s1 - floor1, s2 - floor2, s3 - floor3, lists);
        return Special<T>(floor0, floor1, floor2, floor3, s0 - floor0, s1 - floor1, s2 - floor2, s3 - floor3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Special<T>(
        Vector256<double> floor0, Vector256<double> floor1, Vector256<double> floor2, Vector256<double> floor3,
        Vector256<double> f0, Vector256<double> f1, Vector256<double> f2, Vector256<double> f3)
        where T : struct, IDimension
    {
        Vector256<double> size = Vector256.Abs(floor0) + Vector256.Abs(floor1);
        Vector256<double> corner = Beside(f0) & Beside(f1);
        if (T.HasZ)
        {
            size += Vector256.Abs(floor2);
            corner &= Beside(f2);
        }

        if (T.HasW)
        {
            size += Vector256.Abs(floor3);
            corner &= Beside(f3);
        }

        // NaN is not below the limit either.
        var inRange = Vector256.LessThan(size, Vector256.Create(IndexLimit));
        return Vector256.AndNot(inRange, corner).ExtractMostSignificantBits() ^ ((1u << Vector256<double>.Count) - 1u);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Beside(Vector256<double> fraction)
    {
        // All bits of a lane whose fraction is in a corner zone along this axis.
        return Vector256.GreaterThan(Vector256.Abs(fraction - Vector256.Create(0.5)), Vector256.Create(CornerZone));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Place(Vector256<double> coordinate, Vector256<double> floor, Vector256<double> squish, double* distance, ulong* word)
    {
        (coordinate - (floor + squish)).Store(distance);
        (floor + Vector256.Create(IndexInLowBits)).AsUInt64().Store(word);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void StoreLists<T>(Vector256<double> f0, Vector256<double> f1, Vector256<double> f2, Vector256<double> f3, int* lists)
        where T : struct, IDimension
    {
        if (T.HasZ)
        {
            Vector256<ulong> key = ListKey<T>(f0, f1, f2, f3);
            for (int r = 0; r < Vector256<ulong>.Count; r++)
            {
                lists[r] = Lattice<T>.ListOf[key.GetElement(r)];
            }
        }
        else
        {
            // The lists of ListFor2D, here with four points in the lanes.
            Vector256<double> pair = f0 + f1;
            Vector256<ulong> low = Vector256.LessThan(pair + Vector256.MinNative(f0, f1), Vector256<double>.One).AsUInt64();
            Vector256<ulong> high = Vector256.GreaterThan(pair + Vector256.MaxNative(f0, f1), Vector256.Create(2.0)).AsUInt64();
            Vector256<ulong> one = Vector256<ulong>.One;
            Vector256<ulong> number = (low & one) + (high & Vector256.Create(3UL)) + ((low | high) & Vector256.LessThan(f0, f1).AsUInt64() & one);
            for (int r = 0; r < Vector256<ulong>.Count; r++)
            {
                lists[r] = (int)number.GetElement(r);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> ListKey<T>(Vector256<double> f0, Vector256<double> f1, Vector256<double> f2, Vector256<double> f3)
        where T : struct, IDimension
    {
        // The key that ListFor works out, here with four points in the lanes, in 3D and 4D.
        Vector256<double> q = T.HasW ? f0 + f2 + (f1 + f3) : f0 + f1 + f2;
        var m = Vector256.Floor(q);
        Vector256<double> last = m + Vector256<double>.One - q;

        // In 3D last is the fourth of the numbers that are compared.
        Vector256<double> fourth = T.HasW ? f3 : last;
        Vector256<ulong> key = (Vector256.GreaterThan(f0, f1).AsUInt64() & Vector256.Create(1UL)) |
            (Vector256.GreaterThan(f1, f2).AsUInt64() & Vector256.Create(2UL)) |
            (Vector256.GreaterThan(f2, fourth).AsUInt64() & Vector256.Create(4UL)) |
            (Vector256.GreaterThan(fourth, f0).AsUInt64() & Vector256.Create(8UL)) |
            (Vector256.GreaterThan(f0, f2).AsUInt64() & Vector256.Create(16UL)) |
            (Vector256.GreaterThan(f1, fourth).AsUInt64() & Vector256.Create(32UL));
        if (T.HasW)
        {
            key |= (Vector256.GreaterThan(f0, last).AsUInt64() & Vector256.Create(64UL)) |
                (Vector256.GreaterThan(f1, last).AsUInt64() & Vector256.Create(128UL)) |
                (Vector256.GreaterThan(f2, last).AsUInt64() & Vector256.Create(256UL)) |
                (Vector256.GreaterThan(f3, last).AsUInt64() & Vector256.Create(512UL));
        }

        // The mask keeps the key inside the table for a point that is far out.
        Vector256<ulong> part = (m + Vector256.Create(IndexInLowBits)).AsUInt64() & Vector256.Create(3UL);
        return key + (part << T.KeyPartShift);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe int FindRuns(int count, ref ListBuffers buffers)
    {
        // Loop 2, in 2D: a point takes the set of the point before it if both have the same cell and list. Returns the
        // number of misses; miss number m goes into set m.
        ulong* x = buffers.Words;
        ulong* y = buffers.Words + ChunkPoints;
        int* lists = buffers.Lists;
        uint same = 0;
        for (int n = 0; n < count; n += Vector256<ulong>.Count)
        {
            // Equal words are equal indices; a far point's word can't equal a near one's.
            Vector256<ulong> cells = Vector256.Equals(Vector256.Load(x + n), Vector256.Load(x + n - 1))
                & Vector256.Equals(Vector256.Load(y + n), Vector256.Load(y + n - 1));
            Vector128<int> listed = Vector128.Equals(Vector128.Load(lists + n), Vector128.Load(lists + n - 1));
            same |= (cells.ExtractMostSignificantBits() & listed.ExtractMostSignificantBits()) << n;
        }

        // The first point has none before it.
        same &= ~1u;
        int misses = 0;
        for (int n = 0; n < count; n++)
        {
            // Written for every point and counted only for a miss, so that nothing branches on the points.
            buffers.MissPoints[misses] = n;
            buffers.MissSets[misses] = misses;
            misses += (int)(~(same >> n) & 1u);
            buffers.Use[n] = misses - 1;
        }

        return misses;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe int FindSets<T>(int count, int next, ref ListBuffers buffers)
        where T : struct, IDimension
    {
        // Loop 2, in 3D and 4D: the set of each point, and the points whose sets have to be hashed. next is the ring's next
        // set; from there on, a chunk's worth of sets is this chunk's own. Returns the number of misses, which is also the
        // number of sets taken.
        ulong* words = buffers.Words;
        int* lists = buffers.Lists;
        Vector128<uint>* keys = buffers.Keys;
        int* keyLists = buffers.KeyLists;
        byte* index = buffers.Index;
        int misses = 0;
        for (int n = 0; n < count; n++)
        {
            var key = Vector128.Create(
                (uint)words[n],
                (uint)words[ChunkPoints + n],
                (uint)words[(2 * ChunkPoints) + n],
                T.HasW ? (uint)words[(3 * ChunkPoints) + n] : 0u);
            int list = lists[n];
            int slot = SlotOf(key, list);
            int set = index[slot];

            // A set of this chunk's own that hasn't been written for it yet would be overwritten under its feet.
            int age = (set - next) & (RingSets - 1);
            bool doomed = (uint)(age - misses) < (uint)(ChunkPoints - misses);
            if (keyLists[set] != list || keys[set] != key || doomed)
            {
                set = (next + misses) & (RingSets - 1);
                keys[set] = key;
                keyLists[set] = list;
                index[slot] = (byte)set;
                buffers.MissPoints[misses] = n;
                buffers.MissSets[misses] = set;
                misses++;
            }

            buffers.Use[n] = set;
        }

        return misses;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SlotOf(Vector128<uint> key, int list)
    {
        uint mixed = (key.GetElement(0) * SlotStep) + key.GetElement(1);
        mixed = (mixed * SlotStep) + key.GetElement(2);
        mixed = (mixed * SlotStep) + key.GetElement(3);
        mixed = (mixed * SlotStep) + (uint)list;
        return (int)((mixed * SlotSpread) >> (32 - IndexBits));
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void HashMisses<T>(long seed, int misses, ref ListBuffers buffers)
        where T : struct, IDimension
    {
        // Loop 3: hashes the lattice points of the missing sets, 16 at a time, and writes their gradients.
        int* missPoints = buffers.MissPoints;
        int* missSets = buffers.MissSets;

        // The lattice points hashed together are 4 vectors: 4 points of one block in 2D, 2 points of two in 3D, 1 of four in 4D.
        int vectors = Vector256<ulong>.Count;
        int perHash = vectors / T.ListBlocks;
        int width = T.Axes * Vector256<double>.Count;
        int size = T.ListBlocks * width;
        ulong* input = stackalloc ulong[MostAxes * HashedTogether];
        ulong* hashes = stackalloc ulong[HashedTogether];

        // 2D and 3D can come out uneven: the last point is repeated, into the set that nobody reads.
        for (; misses % perHash != 0; misses++)
        {
            missPoints[misses] = missPoints[misses - 1];
            missSets[misses] = T.ListSets;
        }

        for (int m = 0; m < misses; m += perHash)
        {
            for (int v = 0; v < vectors; v++)
            {
                int point = missPoints[m + (v / T.ListBlocks)];
                int list = buffers.Lists[point];
                sbyte* offsets = Lattice<T>.ListOffsets + (((list * T.ListBlocks) + (v % T.ListBlocks)) * width);
                for (int axis = 0; axis < T.Axes; axis++)
                {
                    Vector256<ulong> word = Vector256.Create(buffers.Words[(axis * ChunkPoints) + point]) + OffsetWords(offsets + (axis * Vector256<double>.Count));
                    word.Store(input + (((axis * vectors) + v) * Vector256<ulong>.Count));
                }
            }

            HashSixteen<T>(seed, input, hashes);
            for (int v = 0; v < vectors; v++)
            {
                double* set = buffers.Ring + (missSets[m + (v / T.ListBlocks)] * size) + (v % T.ListBlocks * width);
                GradientsOf<T>(Vector256.Load(hashes + (v * Vector256<ulong>.Count)), out Vector256<double> gx, out Vector256<double> gy, out Vector256<double> gz, out Vector256<double> gw);
                gx.Store(set);
                gy.Store(set + Vector256<double>.Count);
                if (T.HasZ)
                {
                    gz.Store(set + (2 * Vector256<double>.Count));
                }

                if (T.HasW)
                {
                    gw.Store(set + (3 * Vector256<double>.Count));
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe uint Sums<T>(int count, double* distances, int* lists, int* use, double* ring, double* result)
        where T : struct, IDimension
    {
        // Loop 4: the values of four points in each turn, the entries of their lists added in order. Returns a bit for each
        // point whose sum is 0: the single call says whether such a point is refused.
        uint zeros = 0;
        for (int n = 0; n < count; n += Vector256<double>.Count)
        {
            Vector256<double> value;
            if (Vector128.EqualsAll(Vector128.Load(use + n), Vector128.Create(use[n])))
            {
                value = SharedSet<T>(distances + n, lists[n], use[n], ring);
            }
            else
            {
                value = Vector256<double>.Zero;
                for (int block = 0; block < T.ListBlocks; block++)
                {
                    value = AddInTurn(
                        value,
                        Terms<T>(distances + n, lists[n], use[n], ring, block),
                        Terms<T>(distances + n + 1, lists[n + 1], use[n + 1], ring, block),
                        Terms<T>(distances + n + 2, lists[n + 2], use[n + 2], ring, block),
                        Terms<T>(distances + n + 3, lists[n + 3], use[n + 3], ring, block));
                }
            }

            zeros |= Vector256.Equals(value, Vector256<double>.Zero).ExtractMostSignificantBits() << n;
            Scaled<T>(value).Store(result + n);
        }

        return zeros;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe Vector256<double> SharedSet<T>(double* distance, int list, int set, double* ring)
        where T : struct, IDimension
    {
        // The sums of four points with one set, a point in each lane: an entry at a time, in the order of the list.
        int lanes = Vector256<double>.Count;
        int width = T.Axes * lanes;
        double* constants = Lattice<T>.ListConstants + (list * T.ListBlocks * width);
        double* gradients = ring + (set * T.ListBlocks * width);
        Vector256<double> value = Vector256<double>.Zero;
        for (int block = 0; block < T.ListBlocks; block++, constants += width, gradients += width)
        {
            for (int entry = 0; entry < lanes; entry++)
            {
                Vector256<double> cz = T.HasZ ? Vector256.Create(constants[(2 * lanes) + entry]) : default;
                Vector256<double> cw = T.HasW ? Vector256.Create(constants[(3 * lanes) + entry]) : default;

                // The two sides of each distance's addition change places here: the four points' distances lie side by
                // side, a stride from axis to axis, and the entry's constants are the same in every lane.
                Distances<T>(
                    distance, ChunkPoints, Vector256.Create(constants[entry]), Vector256.Create(constants[lanes + entry]), cz, cw,
                    out Vector256<double> dx, out Vector256<double> dy, out Vector256<double> dz, out Vector256<double> dw, out Vector256<double> weight);
                Vector256<double> gz = T.HasZ ? Vector256.Create(gradients[(2 * lanes) + entry]) : default;
                Vector256<double> gw = T.HasW ? Vector256.Create(gradients[(3 * lanes) + entry]) : default;
                value += TermsOf<T>(
                    dx, dy, dz, dw, weight, Vector256.Create(gradients[entry]), Vector256.Create(gradients[lanes + entry]), gz, gw);
            }
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe Vector256<double> Terms<T>(double* distance, int list, int set, double* ring, int block)
        where T : struct, IDimension
    {
        // The terms of one point and one block of its list, an entry in each lane.
        int lanes = Vector256<double>.Count;
        int width = T.Axes * lanes;
        double* constants = Lattice<T>.ListConstants + (((list * T.ListBlocks) + block) * width);
        double* gradients = ring + (((set * T.ListBlocks) + block) * width);
        Vector256<double> z = T.HasZ ? Vector256.Create(distance[2 * ChunkPoints]) : default;
        Vector256<double> w = T.HasW ? Vector256.Create(distance[3 * ChunkPoints]) : default;
        Distances<T>(
            constants, lanes, Vector256.Create(distance[0]), Vector256.Create(distance[ChunkPoints]), z, w,
            out Vector256<double> dx, out Vector256<double> dy, out Vector256<double> dz, out Vector256<double> dw, out Vector256<double> weight);
        Vector256<double> gz = T.HasZ ? Vector256.Load(gradients + (2 * lanes)) : default;
        Vector256<double> gw = T.HasW ? Vector256.Load(gradients + (3 * lanes)) : default;
        return TermsOf<T>(dx, dy, dz, dw, weight, Vector256.Load(gradients), Vector256.Load(gradients + lanes), gz, gw);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> AddInTurn(
        Vector256<double> value, Vector256<double> p0, Vector256<double> p1, Vector256<double> p2, Vector256<double> p3)
    {
        // Adds to lane r the four entries of the r-th vector, one after another: the vectors are transposed, and the rows
        // added in order.
        if (Avx.IsSupported)
        {
            Vector256<double> low01 = Avx.UnpackLow(p0, p1);
            Vector256<double> high01 = Avx.UnpackHigh(p0, p1);
            Vector256<double> low23 = Avx.UnpackLow(p2, p3);
            Vector256<double> high23 = Avx.UnpackHigh(p2, p3);
            value += Avx.Permute2x128(low01, low23, 0x20);
            value += Avx.Permute2x128(high01, high23, 0x20);
            value += Avx.Permute2x128(low01, low23, 0x31);
            return value + Avx.Permute2x128(high01, high23, 0x31);
        }

        for (int entry = 0; entry < Vector256<double>.Count; entry++)
        {
            value += Vector256.Create(p0.GetElement(entry), p1.GetElement(entry), p2.GetElement(entry), p3.GetElement(entry));
        }

        return value;
    }
}
