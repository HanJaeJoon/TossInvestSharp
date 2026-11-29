using System.Net.Http;
using TossInvestSharp.Internal;

namespace TossInvestSharp.Tests.Fakes
{
    /// <summary>
    /// Fake time for the transport: every delay completes at once and moves <see cref="Now"/> forward by its length, so
    /// backoff and pacing are recorded instead of waited. A per-attempt timeout fires as soon as it is armed when
    /// <see cref="Expire"/> returns true for its length, and never otherwise.
    /// </summary>
    internal sealed class FakeTime
    {
        private readonly object gate = new object();
        private readonly List<TimeSpan> delays = new List<TimeSpan>();
        private readonly List<TimeSpan> timeouts = new List<TimeSpan>();
        private TimeSpan now = TimeSpan.FromHours(1);

        public FakeTime()
        {
            Clock = new TransportClock(
                () => Now,
                (delay, cancellationToken) =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    lock (gate)
                    {
                        delays.Add(delay);
                        if (delay > TimeSpan.Zero)
                            now += delay;
                    }
                    return Task.CompletedTask;
                },
                (cts, timeout) =>
                {
                    lock (gate)
                        timeouts.Add(timeout);
                    if (Expire(timeout))
                        cts.Cancel();
                },
                () => Jitter);
        }

        public TransportClock Clock { get; }

        public TimeSpan Now
        {
            get { lock (gate) return now; }
        }

        /// <summary>The value the jitter source returns, in [0, 1). Default 0 (the shortest backoff).</summary>
        public double Jitter { get; set; }

        /// <summary>
        /// Which per-attempt timeouts fire as soon as they are armed, by length (token 10 s, request 15 s by default).
        /// Default: none.
        /// </summary>
        public Func<TimeSpan, bool> Expire { get; set; } = _ => false;

        /// <summary>Every delay the transport waited (backoff, pacing, <c>Retry-After</c>), in order.</summary>
        public IReadOnlyList<TimeSpan> Delays
        {
            get { lock (gate) return delays.ToList(); }
        }

        /// <summary>Every per-attempt timeout that was armed, in order.</summary>
        public IReadOnlyList<TimeSpan> Timeouts
        {
            get { lock (gate) return timeouts.ToList(); }
        }

        public void Advance(TimeSpan by)
        {
            lock (gate)
                now += by;
        }

        public void ClearDelays()
        {
            lock (gate)
                delays.Clear();
        }

        /// <summary>A client over <paramref name="handler"/> with this time; <paramref name="configure"/> adjusts the options.</summary>
        public TossInvestClient CreateClient(FakeHttpHandler handler, Action<TossInvestOptions>? configure = null, bool ownsHttpClient = true) =>
            CreateClient(handler, Clock, configure, ownsHttpClient);

        /// <summary>A client over <paramref name="handler"/> with any clock.</summary>
        public static TossInvestClient CreateClient(
            FakeHttpHandler handler, TransportClock clock, Action<TossInvestOptions>? configure = null, bool ownsHttpClient = true)
        {
            var options = new TossInvestOptions { ClientId = "id", ClientSecret = "secret", AccountNo = "123-45-678901" };
            configure?.Invoke(options);
            return new TossInvestClient(options, new HttpClient(handler), ownsHttpClient, clock);
        }
    }
}
