using TossInvestSharp.Internal;

namespace TossInvestSharp.Realtime
{
    /// <summary>
    /// Unbounded FIFO between the read loop and the single consumer, except that market data (trades and orderbooks) is
    /// capped: past the cap the oldest market-data event is dropped. Other events are never dropped.
    /// </summary>
    internal sealed class EventQueue
    {
        private readonly object gate = new object();
        private readonly LinkedList<RealtimeEvent> items = new LinkedList<RealtimeEvent>();
        private readonly Queue<LinkedListNode<RealtimeEvent>> marketData = new Queue<LinkedListNode<RealtimeEvent>>();
        private readonly int marketDataCapacity;
        private TaskCompletionSource<bool>? waiter;
        private bool completed;
        private Exception? error;

        internal EventQueue(int marketDataCapacity)
        {
            this.marketDataCapacity = marketDataCapacity;
        }

        internal void Add(RealtimeEvent item)
        {
            TaskCompletionSource<bool>? wake;
            lock (gate)
            {
                if (completed)
                    return;
                if (item is TradeEvent || item is OrderbookEvent)
                {
                    if (marketData.Count >= marketDataCapacity)
                        items.Remove(marketData.Dequeue());
                    marketData.Enqueue(items.AddLast(item));
                }
                else
                {
                    items.AddLast(item);
                }
                wake = waiter;
                waiter = null;
            }
            wake?.TrySetResult(true);
        }

        /// <summary>Ends the queue once the remaining items are read; <paramref name="failure"/> is then thrown to the reader.</summary>
        internal void Complete(Exception? failure)
        {
            TaskCompletionSource<bool>? wake;
            lock (gate)
            {
                if (completed)
                    return;
                completed = true;
                error = failure;
                wake = waiter;
                waiter = null;
            }
            wake?.TrySetResult(true);
        }

        /// <summary>The next item, or null when the queue is complete.</summary>
        internal async Task<RealtimeEvent?> TakeAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                Task<bool> wait;
                lock (gate)
                {
                    var first = items.First;
                    if (first is not null)
                    {
                        items.RemoveFirst();
                        // Market nodes leave the list in FIFO order, so a consumed one is always the head of marketData.
                        if (marketData.Count > 0 && marketData.Peek() == first)
                            marketData.Dequeue();
                        return first.Value;
                    }
                    if (completed)
                        return error is null ? null : throw error;
                    waiter ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    wait = waiter.Task;
                }
                await Tasks.WaitAsync(wait, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
