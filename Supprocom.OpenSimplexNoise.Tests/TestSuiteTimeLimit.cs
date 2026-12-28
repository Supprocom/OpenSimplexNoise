using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>Enforces the mandatory 30-minute time limit for the test suite.</summary>
internal static class TestSuiteTimeLimit
{
    private const int LimitMinutes = 30;
    private const string TimeoutMessage =
        "CRITICAL ERROR: Supprocom.OpenSimplexNoise.Tests exceeded the mandatory 30-minute test suite time limit and was terminated.";

    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(LimitMinutes);
    private static readonly Timer Watchdog = new(
        static _ => OnTimeout(),
        state: null,
        dueTime: Limit,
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
    }

    private static void OnTimeout()
    {
        Console.Error.WriteLine(TimeoutMessage);
        Console.Error.Flush();
        Environment.FailFast(TimeoutMessage);
    }
}
