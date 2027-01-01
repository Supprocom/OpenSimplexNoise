using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>Ends the test suite at 30 minutes, and says so when it takes more than 15.</summary>
internal static class TestSuiteTimeLimit
{
    private const int LimitMinutes = 30;
    private const int SlowMinutes = 15;
    private const string TimeoutMessage =
        "CRITICAL ERROR: Supprocom.OpenSimplexNoise.Tests exceeded the mandatory 30-minute test suite time limit and was terminated.";

    private const string SlowMessage =
        "NOTE: Supprocom.OpenSimplexNoise.Tests has been running for over 15 minutes. The release page notes it, and the next patch that isn't urgent makes the tests faster.";

    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(LimitMinutes);
    private static readonly Timer Watchdog = new(
        static _ => OnTimeout(),
        state: null,
        dueTime: Limit,
        period: Timeout.InfiniteTimeSpan);

    private static readonly Timer SlowNote = new(
        static _ => Console.Error.WriteLine(SlowMessage),
        state: null,
        dueTime: TimeSpan.FromMinutes(SlowMinutes),
        period: Timeout.InfiniteTimeSpan);

    /// <summary>Starts the test suite watchdog timer when the test assembly loads.</summary>
    [ModuleInitializer]
    [SuppressMessage(
        "Usage",
        "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
        Justification = "Enforces the mandatory 30-minute test suite time limit as soon as the test assembly loads, regardless of runner or settings.")]
    internal static void Start()
    {
        GC.KeepAlive(Watchdog);
        GC.KeepAlive(SlowNote);
    }

    private static void OnTimeout()
    {
        Console.Error.WriteLine(TimeoutMessage);
        Console.Error.Flush();
        Environment.FailFast(TimeoutMessage);
    }
}
