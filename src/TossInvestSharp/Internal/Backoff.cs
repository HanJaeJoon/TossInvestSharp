namespace TossInvestSharp.Internal
{
    internal static class Backoff
    {
        internal static readonly TimeSpan Base = TimeSpan.FromMilliseconds(500);
        internal static readonly TimeSpan Max = TimeSpan.FromSeconds(8);

        /// <summary>
        /// Exponential backoff from 500 ms capped at 8 s, with equal jitter: half of the step is fixed and half is
        /// <paramref name="jitter"/> (in [0, 1)) times the step, so the result is in [step / 2, step).
        /// </summary>
        /// <param name="retry">1 for the first retry.</param>
        /// <param name="jitter">A value in [0, 1).</param>
        internal static TimeSpan Compute(int retry, double jitter)
        {
            var exponent = Math.Min(Math.Max(retry, 1) - 1, 16);
            var step = Math.Min(Max.Ticks, Base.Ticks * (1L << exponent));
            return TimeSpan.FromTicks((step / 2) + (long)(step / 2 * jitter));
        }
    }
}
