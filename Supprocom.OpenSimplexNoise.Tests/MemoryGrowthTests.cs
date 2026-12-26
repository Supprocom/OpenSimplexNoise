using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;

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

    /// <summary>The block of 655,360 bytes and what the runtime takes for itself meanwhile.</summary>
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

    /// <summary>Keeps the shared memory block within 700,000 bytes.</summary>
    /// <exception cref="TypeLoadException">The noise has no type Region.</exception>
    /// <exception cref="MissingMethodException">The class Unsafe has no method SizeOf.</exception>
    /// <exception cref="MissingFieldException">The noise has no constant RegionCount.</exception>
    /// <exception cref="InvalidOperationException">Unsafe.SizeOf returned no size.</exception>
    [Fact]
    public void TheBlockKeepsItsSize()
    {
        Type region = typeof(Noise).GetNestedType("Region", BindingFlags.NonPublic)
            ?? throw new TypeLoadException("The noise has no type Region.");
        MethodInfo sizeOf = typeof(Unsafe).GetMethod(nameof(Unsafe.SizeOf))
            ?? throw new MissingMethodException(typeof(Unsafe).FullName, nameof(Unsafe.SizeOf));
        object? value = typeof(Noise).GetField("RegionCount", BindingFlags.NonPublic | BindingFlags.Static)?.GetRawConstantValue();
        int count = value as int? ?? throw new MissingFieldException(typeof(Noise).FullName, "RegionCount");

        object? size = sizeOf.MakeGenericMethod(region).Invoke(obj: null, parameters: null);
        int regionSize = size as int? ?? throw new InvalidOperationException("Unsafe.SizeOf returned no size.");

        Assert.InRange(regionSize * count, 1, 700_000);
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
