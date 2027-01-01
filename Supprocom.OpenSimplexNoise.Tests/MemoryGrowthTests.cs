using System.Diagnostics;
using System.Reflection;

using Noise = global::Supprocom.OpenSimplexNoise.OpenSimplexNoise;

namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>Checks that the memory of lattice cells is one for the process, however many threads there are.</summary>
/// <remarks>It measures the whole process, so no other test runs beside it.</remarks>
[CollectionDefinition(Alone, DisableParallelization = true)]
[Collection(Alone)]
public sealed class MemoryGrowthTests
{
    private const string Alone = "whole process";
    private const int Threads = 1_500;
    private const int StackBytes = 256 * 1024;

    /// <summary>The block of cells and what the runtime takes for itself meanwhile.</summary>
    /// <remarks>A memory of a few kilobytes for every thread would be well above it.</remarks>
    private const long Allowance = 8L * 1024 * 1024;

    /// <summary>Grows by no more than the block when many threads evaluate for the first time.</summary>
    [Fact]
    public void ManyThreadsShareOneBlock()
    {
        var noise = new Noise(123456);

        // Often enough that the runtime has compiled the methods anew before anything is measured.
        double sum = 0;
        for (int time = 0; time < 20_000; time++)
        {
            sum += Evaluate(noise);
        }

        using var parked = new CountdownEvent(Threads);
        using var go = new ManualResetEventSlim();
        using var done = new CountdownEvent(Threads);
        using var end = new ManualResetEventSlim();
        var threads = new Thread[Threads];
        int evaluated = 0;

        for (int number = 0; number < threads.Length; number++)
        {
            threads[number] = new Thread(
                () =>
                {
                    _ = parked.Signal();
                    go.Wait();
                    if (!double.IsNaN(Evaluate(noise)))
                    {
                        _ = Interlocked.Increment(ref evaluated);
                    }

                    _ = done.Signal();
                    end.Wait();
                },
                StackBytes);
            threads[number].Start();
        }

        parked.Wait();
        long before = PrivateBytes();
        go.Set();
        done.Wait();
        long grown = PrivateBytes() - before;
        end.Set();
        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        Assert.False(double.IsNaN(sum));
        Assert.Equal(Threads, evaluated);
        Assert.InRange(grown, long.MinValue, Allowance);
    }

    /// <summary>Keeps the block of cells and the lattice's numbers, all outside the managed heap, within 820,000 bytes.</summary>
    /// <exception cref="MissingFieldException">The noise has no constant RegionSize or RegionCount.</exception>
    /// <exception cref="MissingMemberException">The noise has no lattice of a dimension, or it doesn't say its size.</exception>
    [Fact]
    public void TheBlockKeepsItsSize()
    {
        object? value = typeof(Noise).GetField("RegionCount", BindingFlags.NonPublic | BindingFlags.Static)?.GetRawConstantValue();
        int count = value as int? ?? throw new MissingFieldException(typeof(Noise).FullName, "RegionCount");
        object? size = typeof(Noise).GetField("RegionSize", BindingFlags.NonPublic | BindingFlags.Static)?.GetRawConstantValue();
        int regionSize = size as int? ?? throw new MissingFieldException(typeof(Noise).FullName, "RegionSize");

        int lattices = LatticeBytes("Two") + LatticeBytes("Three") + LatticeBytes("Four");

        Assert.InRange((regionSize * count) + lattices, 1, 820_000);
    }

    private static int LatticeBytes(string dimension)
    {
        Type? type = typeof(Noise).GetNestedType(dimension, BindingFlags.NonPublic);
        Type? lattice = typeof(Noise).GetNestedType("Lattice`1", BindingFlags.NonPublic);
        object? value = type is null ? null : lattice?.MakeGenericType(type).GetProperty("Bytes")?.GetValue(null);
        return value as int? ?? throw new MissingMemberException(typeof(Noise).FullName, dimension);
    }

    private static double Evaluate(Noise noise)
    {
        // Every point twice, so that the memory is written as well.
        double sum = 0;
        for (int time = 0; time < 2; time++)
        {
            sum += noise.Evaluate(0.3, 0.7) + noise.Evaluate(0.3, 0.7, 1.9) + noise.Evaluate(0.3, 0.7, 1.9, 2.3);
        }

        return sum;
    }

    private static long PrivateBytes()
    {
        using var process = Process.GetCurrentProcess();
        return process.PrivateMemorySize64;
    }
}
