using TossInvestSharp.Internal;
using TossInvestSharp.Tests.Fakes;

namespace TossInvestSharp.Tests.Http
{
    public class RequestPacerTests
    {
        private readonly FakeTime time = new FakeTime();

        [Fact]
        public async Task Releases_waiters_one_interval_apart_in_order()
        {
            var pacer = new RequestPacer(TimeSpan.FromMilliseconds(100), time.Clock);
            var released = new List<int>();

            var waits = Enumerable.Range(0, 3)
                .Select(i => pacer.AcquireAsync(CancellationToken.None).ContinueWith(_ => { lock (released) released.Add(i); }, TaskScheduler.Default))
                .ToArray();
            await Task.WhenAll(waits);

            Assert.Equal(new[] { TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100) }, time.Delays);
            Assert.Equal(3, released.Count);
        }

        [Fact]
        public async Task Penalize_pushes_the_next_release()
        {
            var pacer = new RequestPacer(TimeSpan.FromMilliseconds(100), time.Clock);

            pacer.Penalize(TimeSpan.FromSeconds(2));
            await pacer.AcquireAsync(CancellationToken.None);

            Assert.Equal(new[] { TimeSpan.FromSeconds(2) }, time.Delays);
        }

        [Fact]
        public async Task A_cancelled_waiter_does_not_use_up_a_slot()
        {
            var now = TimeSpan.Zero;
            var delayCalls = 0;
            var wake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = new TransportClock(
                () => now,
                (_, _) =>
                {
                    Interlocked.Increment(ref delayCalls);
                    return wake.Task;
                },
                (_, _) => { },
                () => 0);
            var pacer = new RequestPacer(TimeSpan.FromMilliseconds(100), clock);
            using var cts = new CancellationTokenSource();

            await pacer.AcquireAsync(CancellationToken.None);
            var cancelled = pacer.AcquireAsync(cts.Token);
            var next = pacer.AcquireAsync(CancellationToken.None);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
            now = TimeSpan.FromMilliseconds(100);
            wake.SetResult(true);
            await next;

            Assert.Equal(1, delayCalls);
        }

        [Fact]
        public void Backoff_doubles_from_500_ms_up_to_8_s_with_equal_jitter()
        {
            Assert.Equal(TimeSpan.FromMilliseconds(250), Backoff.Compute(1, 0));
            Assert.Equal(TimeSpan.FromMilliseconds(375), Backoff.Compute(1, 0.5));
            Assert.Equal(TimeSpan.FromSeconds(1), Backoff.Compute(3, 0));
            Assert.Equal(TimeSpan.FromSeconds(4), Backoff.Compute(5, 0));
            Assert.Equal(TimeSpan.FromSeconds(4), Backoff.Compute(30, 0));
            Assert.True(Backoff.Compute(30, 0.999) < TimeSpan.FromSeconds(8));
        }
    }
}
