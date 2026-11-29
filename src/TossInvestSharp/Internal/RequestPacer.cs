namespace TossInvestSharp.Internal
{
    /// <summary>
    /// Minimum-interval FIFO pacer against request bursts (ported from the source's <c>RequestPacer</c>).
    /// One pump releases waiters one at a time; the next release is no earlier than the actual release time plus the
    /// interval, so a stalled process does not flush its backlog at once. The transport keeps one per Rate Limits Group.
    /// </summary>
    internal sealed class RequestPacer
    {
        private readonly object gate = new object();
        private readonly Queue<TaskCompletionSource<bool>> waiters = new Queue<TaskCompletionSource<bool>>();
        private readonly TransportClock clock;
        private TimeSpan interval;
        private TimeSpan nextAt = TimeSpan.Zero;
        private TimeSpan? lastRelease;
        private bool pumping;

        internal RequestPacer(TimeSpan interval, TransportClock clock)
        {
            this.interval = interval;
            this.clock = clock;
        }

        internal TimeSpan Interval
        {
            get { lock (gate) return interval; }
            set
            {
                lock (gate)
                {
                    // The next slot was computed with the old interval; a longer one must apply to it already.
                    if (value > interval && lastRelease is TimeSpan released && released + value > nextAt)
                        nextAt = released + value;
                    interval = value;
                }
            }
        }

        internal void SetRequestsPerSecond(int limit) => Interval = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / limit);

        /// <summary>Waits for this caller's turn (FIFO). Passes at once when the interval is zero or less.</summary>
        internal async Task AcquireAsync(CancellationToken cancellationToken)
        {
            if (Interval <= TimeSpan.Zero)
                return;
            cancellationToken.ThrowIfCancellationRequested();
            var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool startPump;
            lock (gate)
            {
                waiters.Enqueue(waiter);
                startPump = !pumping;
                pumping = true;
            }
            if (startPump)
                _ = PumpAsync();
            using (cancellationToken.Register(() => waiter.TrySetCanceled(cancellationToken)))
                await waiter.Task.ConfigureAwait(false);
        }

        /// <summary>
        /// Pushes the next release at least <paramref name="delay"/> from now (after a 429). Every waiter not yet released
        /// backs off with it.
        /// </summary>
        internal void Penalize(TimeSpan delay)
        {
            lock (gate)
            {
                var until = clock.Now() + delay;
                if (until > nextAt)
                    nextAt = until;
            }
        }

        private async Task PumpAsync()
        {
            while (true)
            {
                TimeSpan wait;
                lock (gate)
                {
                    while (true)
                    {
                        // A cancelled waiter at the head is dropped without using up a slot.
                        while (waiters.Count > 0 && waiters.Peek().Task.IsCompleted)
                            waiters.Dequeue();
                        if (waiters.Count == 0)
                        {
                            pumping = false;
                            return;
                        }
                        var now = clock.Now();
                        wait = nextAt - now;
                        if (wait > TimeSpan.Zero)
                            break;
                        if (waiters.Dequeue().TrySetResult(true))
                        {
                            lastRelease = now;
                            nextAt = now + interval;
                        }
                    }
                }
                // A penalty during the wait only moves nextAt later; the loop re-checks it after waking.
                await clock.Delay(wait, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }
}
