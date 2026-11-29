using System.Diagnostics;

namespace TossInvestSharp.Internal
{
    /// <summary>Time and randomness used by the transport, replaceable in tests so nothing really waits.</summary>
    internal sealed class TransportClock
    {
        private static readonly Stopwatch Uptime = Stopwatch.StartNew();
        private static readonly object RandomGate = new object();
        private static readonly Random SharedRandom = new Random();

        internal static readonly TransportClock System = new TransportClock(
            () => Uptime.Elapsed,
            (delay, cancellationToken) => Task.Delay(delay, cancellationToken),
            (cts, timeout) => cts.CancelAfter(timeout),
            () => { lock (RandomGate) return SharedRandom.NextDouble(); });

        /// <param name="now">Monotonic time; only differences between readings matter.</param>
        /// <param name="delay">Waits for backoff, pacing and <c>Retry-After</c>.</param>
        /// <param name="scheduleTimeout">Arms the per-attempt timeout: cancels the source when the timeout elapses.</param>
        /// <param name="jitter">A value in [0, 1).</param>
        internal TransportClock(
            Func<TimeSpan> now,
            Func<TimeSpan, CancellationToken, Task> delay,
            Action<CancellationTokenSource, TimeSpan> scheduleTimeout,
            Func<double> jitter)
        {
            Now = now;
            Delay = delay;
            ScheduleTimeout = scheduleTimeout;
            Jitter = jitter;
        }

        internal Func<TimeSpan> Now { get; }

        internal Func<TimeSpan, CancellationToken, Task> Delay { get; }

        internal Action<CancellationTokenSource, TimeSpan> ScheduleTimeout { get; }

        internal Func<double> Jitter { get; }
    }
}
