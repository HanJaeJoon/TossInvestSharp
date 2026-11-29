using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using TossInvestSharp.Internal;
using TossInvestSharp.Realtime;
using TossInvestSharp.Tests.Fakes;

namespace TossInvestSharp.Tests.Realtime
{
    /// <summary>
    /// A clock whose delays wait until the test fires them (the shared FakeTime completes every delay at once, which would
    /// make the ping and reconnect loops spin). Firing a delay moves <see cref="Now"/> forward by its length.
    /// </summary>
    internal sealed class ManualTime
    {
        private readonly object gate = new object();
        private readonly List<PendingDelay> pending = new List<PendingDelay>();
        private TimeSpan now = TimeSpan.FromHours(1);

        public ManualTime()
        {
            Clock = new TransportClock(() => Now, Delay, (_, _) => { }, () => 0);
        }

        public TransportClock Clock { get; }

        public TimeSpan Now
        {
            get { lock (gate) return now; }
        }

        public IReadOnlyList<TimeSpan> Pending
        {
            get { lock (gate) return pending.Select(p => p.Length).ToList(); }
        }

        /// <summary>Waits (really, up to 5 s) until a delay of <paramref name="length"/> is pending, then completes it.</summary>
        public async Task FireAsync(TimeSpan length)
        {
            var delay = await Wait.UntilAsync(() =>
            {
                lock (gate)
                    return pending.FirstOrDefault(p => p.Length == length);
            }, $"a pending delay of {length} (pending: {string.Join(", ", Pending)})").ConfigureAwait(false);
            lock (gate)
            {
                pending.Remove(delay);
                now += delay.Length;
            }
            delay.Source.TrySetResult(true);
        }

        public void Advance(TimeSpan by)
        {
            lock (gate)
                now += by;
        }

        /// <summary>Delays up to this length complete at once and move <see cref="Now"/>. Zero: none.</summary>
        public TimeSpan AutoFire { get; set; }

        private Task Delay(TimeSpan length, CancellationToken cancellationToken)
        {
            if (length <= TimeSpan.Zero)
                return Task.CompletedTask;
            if (length <= AutoFire)
            {
                Advance(length);
                return Task.CompletedTask;
            }
            var delay = new PendingDelay(length);
            lock (gate)
                pending.Add(delay);
            cancellationToken.Register(() =>
            {
                lock (gate)
                    pending.Remove(delay);
                delay.Source.TrySetCanceled();
            });
            return delay.Source.Task;
        }

        private sealed class PendingDelay
        {
            public PendingDelay(TimeSpan length)
            {
                Length = length;
            }

            public TimeSpan Length { get; }

            public TaskCompletionSource<bool> Source { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    internal static class Wait
    {
        public static async Task<T> UntilAsync<T>(Func<T?> probe, string what) where T : class
        {
            for (var i = 0; i < 500; i++)
            {
                var value = probe();
                if (value is not null)
                    return value;
                await Task.Delay(10).ConfigureAwait(false);
            }
            throw new TimeoutException("Timed out waiting for " + what);
        }

        public static Task UntilAsync(Func<bool> condition, string what) =>
            UntilAsync(() => condition() ? "" : null, what);
    }

    /// <summary>
    /// In-memory WebSocket: the test pushes server frames, closes or fails the connection; sent frames are recorded.
    /// Declarations are answered by <see cref="FakeConnector.Respond"/> when it is set.
    /// </summary>
    internal sealed class FakeWebSocket : WebSocket
    {
        private readonly object gate = new object();
        private readonly FakeConnector connector;
        private readonly Queue<Func<WebSocketReceiveResult?>> incoming = new Queue<Func<WebSocketReceiveResult?>>();
        private readonly List<string> sent = new List<string>();
        private TaskCompletionSource<bool>? arrived;
        private byte[]? partial;
        private int partialOffset;
        private bool receiving;
        private int sending;
        private WebSocketState state = WebSocketState.Open;

        public FakeWebSocket(FakeConnector connector, int index)
        {
            this.connector = connector;
            Index = index;
        }

        public int Index { get; }

        public bool Disposed { get; private set; }

        public IReadOnlyList<string> Sent
        {
            get { lock (gate) return sent.ToList(); }
        }

        public IReadOnlyList<string> Declarations => Sent.Where(s => s.StartsWith("[", StringComparison.Ordinal)).ToList();

        public override WebSocketCloseStatus? CloseStatus => null;

        public override string? CloseStatusDescription => null;

        public override WebSocketState State
        {
            get { lock (gate) return state; }
        }

        public override string? SubProtocol => null;

        /// <summary>True when every pushed frame was read and the client waits for the next one.</summary>
        public bool Idle
        {
            get { lock (gate) return receiving && incoming.Count == 0 && partial is null; }
        }

        public void Push(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            Enqueue(() =>
            {
                partial = bytes;
                partialOffset = 0;
                return null;
            });
        }

        /// <summary>The server closes the connection without a close code (idle, backpressure, eviction).</summary>
        public void ServerClose() => Enqueue(() => new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, null, null));

        public void Fail() => Enqueue(() => throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely));

        public Task<string> WaitForSentAsync(Func<string, bool> match, string what) =>
            Wait.UntilAsync(() => Sent.FirstOrDefault(match), what);

        public Task WaitForIdleAsync() => Wait.UntilAsync(() => Idle, "the read loop to drain the socket");

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            while (true)
            {
                Task<bool> wait;
                lock (gate)
                {
                    if (state != WebSocketState.Open && state != WebSocketState.CloseSent)
                        throw new WebSocketException(WebSocketError.InvalidState);
                    if (partial is not null)
                    {
                        var count = Math.Min(buffer.Count, partial.Length - partialOffset);
                        Buffer.BlockCopy(partial, partialOffset, buffer.Array!, buffer.Offset, count);
                        partialOffset += count;
                        var end = partialOffset == partial.Length;
                        if (end)
                            partial = null;
                        return new WebSocketReceiveResult(count, WebSocketMessageType.Text, end);
                    }
                    if (incoming.Count > 0)
                    {
                        var result = incoming.Dequeue()();
                        if (result is not null)
                        {
                            state = WebSocketState.CloseReceived;
                            return result;
                        }
                        continue;
                    }
                    arrived ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    wait = arrived.Task;
                    receiving = true;
                }
                try
                {
                    // As on ClientWebSocket, cancelling a receive aborts the socket.
                    using (cancellationToken.Register(Abort))
                        await wait.ConfigureAwait(false);
                }
                finally
                {
                    lock (gate)
                        receiving = false;
                }
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref sending, 1) == 1)
                throw new InvalidOperationException("Concurrent SendAsync on one WebSocket.");
            try
            {
                Assert.Equal(WebSocketMessageType.Text, messageType);
                Assert.True(endOfMessage);
                var text = Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count);
                lock (gate)
                {
                    if (state != WebSocketState.Open)
                        throw new WebSocketException(WebSocketError.InvalidState);
                    sent.Add(text);
                }
                if (text.StartsWith("[", StringComparison.Ordinal) && connector.Respond?.Invoke(text) is string reply)
                    Push(reply);
                return Task.CompletedTask;
            }
            finally
            {
                Volatile.Write(ref sending, 0);
            }
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            lock (gate)
                state = WebSocketState.CloseSent;
            connector.Log("close " + Index);
            ServerClose();
            return Task.CompletedTask;
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

        public override void Abort()
        {
            TaskCompletionSource<bool>? wake;
            lock (gate)
            {
                if (state == WebSocketState.Closed)
                    return;
                state = WebSocketState.Aborted;
                wake = arrived;
                arrived = null;
            }
            wake?.TrySetResult(true);
        }

        public override void Dispose()
        {
            Abort();
            lock (gate)
            {
                if (Disposed)
                    return;
                Disposed = true;
                state = WebSocketState.Closed;
            }
            connector.Log("dispose " + Index);
        }

        private void Enqueue(Func<WebSocketReceiveResult?> item)
        {
            TaskCompletionSource<bool>? wake;
            lock (gate)
            {
                incoming.Enqueue(item);
                wake = arrived;
                arrived = null;
            }
            wake?.TrySetResult(true);
        }
    }

    /// <summary>The connect seam: hands out <see cref="FakeWebSocket"/>s or fails attempts as scripted.</summary>
    internal sealed class FakeConnector
    {
        private readonly object gate = new object();
        private readonly List<FakeWebSocket> sockets = new List<FakeWebSocket>();
        private readonly List<string> tokens = new List<string>();
        private readonly List<string> log = new List<string>();

        /// <summary>Per attempt (0-based): an exception to throw instead of connecting, or null to connect.</summary>
        public Func<int, Exception?> Failure { get; set; } = _ => null;

        /// <summary>Answers a declaration frame; null leaves it unanswered. Default: every target subscribed.</summary>
        public Func<string, string?>? Respond { get; set; } = AckAll;

        public IReadOnlyList<string> Tokens
        {
            get { lock (gate) return tokens.ToList(); }
        }

        public IReadOnlyList<FakeWebSocket> Sockets
        {
            get { lock (gate) return sockets.ToList(); }
        }

        /// <summary>"connect N", "dispose N" and "close N" in order.</summary>
        public IReadOnlyList<string> Events
        {
            get { lock (gate) return log.ToList(); }
        }

        public static RealtimeHandshakeException Handshake(int? status) =>
            new RealtimeHandshakeException(status, new WebSocketException("handshake failed"));

        public static string AckAll(string declaration) => Ack(declaration, _ => null);

        /// <summary>An ack of <paramref name="declaration"/>; <paramref name="reject"/> returns a code for targets to reject.</summary>
        public static string Ack(string declaration, Func<string, string?> reject)
        {
            using var document = JsonDocument.Parse(declaration);
            string? id = null;
            var subscribed = new List<string>();
            var rejected = new List<object>();
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (!element.TryGetProperty("type", out var type))
                {
                    id = element.GetProperty("id").GetString();
                    continue;
                }
                foreach (var code in element.GetProperty("codes").EnumerateArray())
                {
                    var target = type.GetString() + ":" + code.GetString();
                    var reason = reject(target);
                    if (reason is null)
                        subscribed.Add(target);
                    else
                        rejected.Add(new { target, code = reason, message = "rejected" });
                }
            }
            return JsonSerializer.Serialize(new { type = "subscriptions", id, subscribed, rejected });
        }

        public static string IdOf(string declaration)
        {
            using var document = JsonDocument.Parse(declaration);
            return document.RootElement.EnumerateArray().First(e => e.TryGetProperty("id", out _)).GetProperty("id").GetString()!;
        }

        public Task<FakeWebSocket> WaitForSocketAsync(int index) =>
            Wait.UntilAsync(() => Sockets.ElementAtOrDefault(index), $"socket {index}");

        public Task<WebSocket> ConnectAsync(Uri address, string accessToken, CancellationToken cancellationToken)
        {
            int index;
            lock (gate)
            {
                index = tokens.Count;
                tokens.Add(accessToken);
                log.Add("connect " + index);
            }
            Assert.Equal("wss://openapi-ws.tossinvest.com/ws/v1", address.AbsoluteUri);
            var failure = Failure(index);
            if (failure is not null)
                return Task.FromException<WebSocket>(failure);
            var socket = new FakeWebSocket(this, index);
            lock (gate)
                sockets.Add(socket);
            return Task.FromResult<WebSocket>(socket);
        }

        internal void Log(string entry)
        {
            lock (gate)
                log.Add(entry);
        }
    }

    /// <summary>A realtime client over the fakes, with accountSeq 3 and a reader of its events.</summary>
    internal sealed class RealtimeHarness : IAsyncDisposable
    {
        public RealtimeHarness(Action<TossRealtimeOptions>? configure = null, Action<TossInvestOptions>? configureClient = null)
        {
            var clientOptions = new TossInvestOptions { ClientId = "id", ClientSecret = "secret", AccountSeq = 3 };
            configureClient?.Invoke(clientOptions);
            // The loop and the first caller both declare the first set, so the declaration pacer waits on every first call.
            Time.AutoFire = TimeSpan.FromMilliseconds(250);
            Client = new TossInvestClient(clientOptions, new HttpClient(Http), ownsHttpClient: true, Time.Clock);
            var options = new TossRealtimeOptions();
            configure?.Invoke(options);
            Realtime = new TossRealtimeClient(Client.Transport, options, Connector.ConnectAsync);
            Events = Realtime.ReadAllAsync().GetAsyncEnumerator();
        }

        public ManualTime Time { get; } = new ManualTime();

        public FakeHttpHandler Http { get; } = new FakeHttpHandler();

        public FakeConnector Connector { get; } = new FakeConnector();

        public TossInvestClient Client { get; }

        public TossRealtimeClient Realtime { get; }

        public IAsyncEnumerator<RealtimeEvent> Events { get; }

        public Task<SubscriptionResult> SubscribeAsync(params RealtimeSubscription[] subscriptions) =>
            Realtime.SetSubscriptionsAsync(subscriptions);

        /// <summary>The next event (waits up to 5 s).</summary>
        public async Task<RealtimeEvent> NextAsync()
        {
            var move = Events.MoveNextAsync().AsTask();
            if (await Task.WhenAny(move, Task.Delay(5000)).ConfigureAwait(false) != move)
                throw new TimeoutException("No event arrived.");
            Assert.True(await move.ConfigureAwait(false), "The event stream ended.");
            return Events.Current;
        }

        public async Task<T> NextAsync<T>() where T : RealtimeEvent => Assert.IsType<T>(await NextAsync().ConfigureAwait(false));

        public async Task<ConnectionEvent> NextConnectionAsync(RealtimeConnectionState state)
        {
            var item = await NextAsync<ConnectionEvent>().ConfigureAwait(false);
            Assert.Equal(state, item.State);
            return item;
        }

        public async ValueTask DisposeAsync()
        {
            await Realtime.DisposeAsync().ConfigureAwait(false);
            Client.Dispose();
        }
    }
}
