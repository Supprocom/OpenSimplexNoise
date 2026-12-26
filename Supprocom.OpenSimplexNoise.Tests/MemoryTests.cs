using System.Reflection;
using System.Runtime.CompilerServices;

using SecondImplementation;

using Noise = global::Supprocom.OpenSimplexNoise.OpenSimplexNoise;

namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>Checks that the memory of lattice cells changes no value, whatever was evaluated before.</summary>
/// <remarks>Every expected value is the second implementation's, which remembers nothing.</remarks>
public sealed class MemoryTests
{
    private const long Seed = 123456;

    /// <summary>Gives the same bits in shuffled order, across seeds, dimensions and both ways of calling.</summary>
    [Fact]
    public void ShuffledCallsGiveTheSameBits()
    {
        Sample[] samples = Neighbours();
        ulong state = 0x243F6A8885A308D3;

        for (int round = 0; round < 4; round++)
        {
            Shuffle(samples, ref state);
            for (int index = 0; index < samples.Length; index++)
            {
                Sample sample = samples[index];
                bool fromTables = ((index + round) & 1) != 0;
                Assert.Equal(sample.Bits, Bits(sample, new Noise(sample.Seed), fromTables));
            }
        }
    }

    /// <summary>Gives the same bits to several threads that use one instance.</summary>
    [Fact]
    public void ThreadsSharingAnInstanceGetTheSameBits()
    {
        Sample[] samples = [.. Neighbours().Where(sample => sample.Seed == Seed)];
        var noise = new Noise(Seed);
        int wrong = 0;
        var threads = new Thread[8];

        for (int number = 0; number < threads.Length; number++)
        {
            var own = (Sample[])samples.Clone();
            ulong state = (ulong)number + 1;
            threads[number] = new Thread(() =>
            {
                for (int round = 0; round < 50; round++)
                {
                    Shuffle(own, ref state);
                    foreach (Sample sample in own)
                    {
                        if (Bits(sample, noise, fromTables: false) != sample.Bits)
                        {
                            _ = Interlocked.Increment(ref wrong);
                        }
                    }
                }
            });
            threads[number].Start();
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        Assert.Equal(0, wrong);
    }

    /// <summary>Gives every region of the memory whole cache lines of its own.</summary>
    /// <exception cref="TypeLoadException">The noise has no type Region.</exception>
    /// <exception cref="MissingMethodException">The class Unsafe has no method SizeOf.</exception>
    /// <exception cref="MissingFieldException">The noise has no constant CacheLine.</exception>
    [Fact]
    public void ARegionIsAWholeNumberOfCacheLines()
    {
        Type region = typeof(Noise).GetNestedType("Region", BindingFlags.NonPublic)
            ?? throw new TypeLoadException("The noise has no type Region.");
        MethodInfo sizeOf = typeof(Unsafe).GetMethod(nameof(Unsafe.SizeOf))
            ?? throw new MissingMethodException(typeof(Unsafe).FullName, nameof(Unsafe.SizeOf));
        object? value = typeof(Noise).GetField("CacheLine", BindingFlags.NonPublic | BindingFlags.Static)?.GetRawConstantValue();
        int line = value as int? ?? throw new MissingFieldException(typeof(Noise).FullName, "CacheLine");

        object? size = sizeOf.MakeGenericMethod(region).Invoke(obj: null, parameters: null);

        Assert.Equal(0, (size as int?) % line);
    }

    /// <summary>Gives every thread its own bits when more threads run than the memory has regions.</summary>
    /// <remarks>
    /// With twice as many threads as regions some have to share one, wherever their stacks are. Each thread has a seed of
    /// its own and walks the same cells as the others, so a slot that one thread writes for its seed is where another
    /// looks for its own.
    /// </remarks>
    /// <exception cref="MissingFieldException">The noise has no constant RegionCount.</exception>
    [Fact]
    public void ThreadsMeetingInARegionGetTheirOwnBits()
    {
        object? value = typeof(Noise).GetField("RegionCount", BindingFlags.NonPublic | BindingFlags.Static)?.GetRawConstantValue();
        int regions = value as int? ?? throw new MissingFieldException(typeof(Noise).FullName, "RegionCount");
        var threads = new Thread[2 * regions];
        var samples = new Sample[threads.Length][];
        for (int number = 0; number < threads.Length; number++)
        {
            // The same bits flipped in both halves: the seeds give one number for a cell, so they use one slot of a region.
            samples[number] = Line(Seed ^ (number * 0x1_0000_0001L));
        }

        using var start = new Barrier(threads.Length);
        int wrong = 0;
        for (int number = 0; number < threads.Length; number++)
        {
            Sample[] own = samples[number];
            threads[number] = new Thread(() =>
            {
                var noise = new Noise(own[0].Seed);
                start.SignalAndWait();
                for (int round = 0; round < 100; round++)
                {
                    foreach (Sample sample in own)
                    {
                        if (Bits(sample, noise, fromTables: false) != sample.Bits)
                        {
                            _ = Interlocked.Increment(ref wrong);
                        }
                    }
                }
            });
            threads[number].Start();
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        Assert.Equal(0, wrong);
    }

    /// <summary>Gives every thread its own bits while many threads write and read one slot.</summary>
    /// <remarks>
    /// The threads ask for the same few points, each with a seed of its own, and the seeds give one number for a cell. So
    /// in every region all of them use the same slot, and a reader meets writers again and again.
    /// </remarks>
    [Fact]
    public void ThreadsWritingOneSlotGetTheirOwnBits()
    {
        var threads = new Thread[128];
        using var start = new Barrier(threads.Length);
        int wrong = 0;

        for (int number = 0; number < threads.Length; number++)
        {
            // The same bits flipped in both halves of the seed.
            long seed = Seed ^ (number * 0x1_0000_0001L);
            Sample[] own = [.. Enumerable.Range(0, 4).Select(index => At(seed, [3, -5], 0.3 + (index * 0.01)))];
            threads[number] = new Thread(() =>
            {
                var noise = new Noise(seed);
                start.SignalAndWait();
                for (int round = 0; round < 1_000_000; round++)
                {
                    Sample sample = own[round % own.Length];
                    if (BitConverter.DoubleToUInt64Bits(noise.Evaluate(sample.Point[0], sample.Point[1])) != sample.Bits)
                    {
                        _ = Interlocked.Increment(ref wrong);
                    }
                }
            });
            threads[number].Start();
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        Assert.Equal(0, wrong);
    }

    /// <summary>Allocates nothing in the first calls on a new thread.</summary>
    /// <param name="dimensions">The number of coordinates.</param>
    /// <param name="fromTables">Whether the static method is called.</param>
    [Theory]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    public void FirstCallOnANewThreadAllocatesNothing(int dimensions, bool fromTables)
    {
        byte[][] tables = Tables(Seed);
        var noise = new Noise(Seed);
        long allocated = -1;
        var thread = new Thread(() =>
        {
            _ = GC.GetAllocatedBytesForCurrentThread();
            long before = GC.GetAllocatedBytesForCurrentThread();
            double value = 0;

            // Three calls at one point: the first only hashes, the second fills the memory, the third reads it.
            for (int time = 0; time < 3; time++)
            {
                value += (dimensions, fromTables) switch
                {
                    (2, false) => noise.Evaluate(0.3, 0.7),
                    (3, false) => noise.Evaluate(0.3, 0.7, 1.9),
                    (4, false) => noise.Evaluate(0.3, 0.7, 1.9, 2.3),
                    (2, true) => Noise.Evaluate(tables[0], tables[1], 0.3, 0.7),
                    (3, true) => Noise.Evaluate(tables[0], tables[2], 0.3, 0.7, 1.9),
                    (4, true) => Noise.Evaluate(tables[0], tables[3], 0.3, 0.7, 1.9, 2.3),
                    _ => throw new ArgumentOutOfRangeException(nameof(dimensions), dimensions, "A point has 2, 3 or 4 coordinates."),
                };
            }

            long after = GC.GetAllocatedBytesForCurrentThread();
            allocated = double.IsNaN(value) ? -1 : after - before;
        });

        thread.Start();
        thread.Join();

        Assert.Equal(0, allocated);
    }

    /// <summary>Tells apart cells and seeds that differ in one part of the key only.</summary>
    /// <remarks>
    /// Far more keys than the memory has slots, so keys that differ in the one part meet in a slot. A part that is left
    /// out of the comparison gives such a key another's numbers.
    /// </remarks>
    /// <param name="dimensions">The number of coordinates.</param>
    /// <param name="part">The axis whose cell index changes, or 4 for the seed's low half and 5 for its high half.</param>
    [Theory]
    [InlineData(2, 0)]
    [InlineData(2, 1)]
    [InlineData(2, 4)]
    [InlineData(2, 5)]
    [InlineData(3, 0)]
    [InlineData(3, 1)]
    [InlineData(3, 2)]
    [InlineData(3, 4)]
    [InlineData(3, 5)]
    [InlineData(4, 0)]
    [InlineData(4, 1)]
    [InlineData(4, 2)]
    [InlineData(4, 3)]
    [InlineData(4, 4)]
    [InlineData(4, 5)]
    public void EveryPartOfTheKeyIsCompared(int dimensions, int part)
    {
        foreach (int step in new[] { 1, 65536 })
        {
            for (int number = 0; number < 2000; number++)
            {
                int[] cell = [3, -5, 7, 11];
                long seed = Seed;
                if (part < 4)
                {
                    cell[part] = number * step;
                }
                else
                {
                    seed ^= (long)(number * step) << (part == 4 ? 0 : 32);
                }

                Sample sample = At(seed, cell.AsSpan(0, dimensions), 0.3);

                // The memory is used from the second time a cell is asked for, and holds it from then on.
                for (int time = 0; time < 3; time++)
                {
                    Assert.Equal(sample.Bits, Bits(sample, new Noise(seed), fromTables: false));
                }
            }
        }
    }

    private static Sample At(long seed, ReadOnlySpan<int> cell, double fraction)
    {
        // The point at the same place in a cell given by its indices, which are those of the skewed coordinates.
        double squish = cell.Length switch
        {
            2 => 0.366025403784439,
            3 => 1.0 / 3.0,
            4 => 0.309016994374947,
            _ => throw new ArgumentOutOfRangeException(nameof(cell), cell.Length, "A point has 2, 3 or 4 coordinates."),
        };
        double sum = 0;
        foreach (int index in cell)
        {
            sum += index + fraction;
        }

        double[] point = new double[cell.Length];
        for (int axis = 0; axis < cell.Length; axis++)
        {
            point[axis] = cell[axis] + fraction + (sum * squish);
        }

        return new Sample(seed, point, BitConverter.DoubleToUInt64Bits(SecondNoise.Evaluate(seed, point)));
    }

    private static Sample[] Neighbours()
    {
        // Points along lines through neighbouring cells in every dimension, for seeds that differ in the high half only.
        var samples = new List<Sample>();
        long[] seeds = [Seed, Seed ^ (1L << 32), Seed ^ (1L << 63)];
        double[] step = [0.0131, 0.0077, 0.0053, 0.0029];

        foreach (long seed in seeds)
        {
            for (int dimensions = 2; dimensions <= 4; dimensions++)
            {
                for (int number = 0; number < 600; number++)
                {
                    double[] point = new double[dimensions];
                    for (int axis = 0; axis < dimensions; axis++)
                    {
                        point[axis] = (number * step[axis] * 4) - axis;
                    }

                    samples.Add(new Sample(seed, point, BitConverter.DoubleToUInt64Bits(SecondNoise.Evaluate(seed, point))));
                }
            }
        }

        return [.. samples];
    }

    private static Sample[] Line(long seed)
    {
        // Points along a line through a few dozen cells, in every dimension.
        var samples = new List<Sample>();
        for (int dimensions = 2; dimensions <= 4; dimensions++)
        {
            for (int number = 0; number < 100; number++)
            {
                double[] point = new double[dimensions];
                for (int axis = 0; axis < dimensions; axis++)
                {
                    point[axis] = (number * 0.21) - axis;
                }

                samples.Add(new Sample(seed, point, BitConverter.DoubleToUInt64Bits(SecondNoise.Evaluate(seed, point))));
            }
        }

        return [.. samples];
    }

    private static void Shuffle(Sample[] samples, ref ulong state)
    {
        for (int index = samples.Length - 1; index > 0; index--)
        {
            int other = (int)(Random64.Unit(ref state) * (index + 1));
            (samples[index], samples[other]) = (samples[other], samples[index]);
        }
    }

    private static byte[][] Tables(long seed)
    {
        byte[][] tables = [new byte[256], new byte[256], new byte[256], new byte[256], new byte[256]];
        Noise.Initialize(seed, tables[0], tables[1], tables[2], tables[3], tables[4]);
        return tables;
    }

    private static ulong Bits(Sample sample, Noise noise, bool fromTables)
    {
        double[] p = sample.Point;
        byte[][] tables = fromTables ? Tables(sample.Seed) : [];
        double value = (p.Length, fromTables) switch
        {
            (2, false) => noise.Evaluate(p[0], p[1]),
            (3, false) => noise.Evaluate(p[0], p[1], p[2]),
            (4, false) => noise.Evaluate(p[0], p[1], p[2], p[3]),
            (2, true) => Noise.Evaluate(tables[0], tables[1], p[0], p[1]),
            (3, true) => Noise.Evaluate(tables[0], tables[2], p[0], p[1], p[2]),
            (4, true) => Noise.Evaluate(tables[0], tables[3], p[0], p[1], p[2], p[3]),
            _ => throw new ArgumentOutOfRangeException(nameof(sample), p.Length, "A point has 2, 3 or 4 coordinates."),
        };
        return BitConverter.DoubleToUInt64Bits(value);
    }

    private sealed record Sample(long Seed, double[] Point, ulong Bits);
}
