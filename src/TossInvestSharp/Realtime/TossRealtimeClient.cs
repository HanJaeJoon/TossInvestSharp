using System.Globalization;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TossInvestSharp.Internal;
using TossInvestSharp.Models;

namespace TossInvestSharp.Realtime
{
    /// <summary>
    /// Realtime trades, orderbooks, order events and conditional-order events over the Open API WebSocket. Create it with
    /// <see cref="TossInvestClient.CreateRealtime"/>. It keeps one connection: when the connection is lost it reconnects with
    /// backoff and declares the subscription set again. Thread-safe, with one reader of <see cref="ReadAllAsync"/> at a time.
    /// </summary>
    public sealed class TossRealtimeClient : IAsyncDisposable
    {
        private static readonly TimeSpan DeclareInterval = TimeSpan.FromMilliseconds(250); // the limit is 5 declarations per second
        private static readonly TimeSpan FirstReconnectDelay = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);
        private static readonly byte[] PingFrame = Encoding.ASCII.GetBytes("PING");

        private readonly object gate = new object();
        private readonly TossTransport transport;
        private readonly TossRealtimeOptions options;
        private readonly RealtimeConnector connector;
        private readonly TransportClock clock;
        private readonly RequestPacer declarePacer;
        private readonly EventQueue events;
        private readonly SemaphoreSlim declareLock = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        private List<Topic> remembered = new List<Topic>();
        private List<RealtimeSubscription> desired = new List<RealtimeSubscription>();
        private long desiredVersion; // bumped by each SetSubscriptionsAsync
        private long settledVersion; // the latest version the server answered
        private TaskCompletionSource<Session> ready = NewReady();
        private Task? run;
        private Exception? fatal;
        private bool disposed;
        private bool pongSeen; // arms the PING answer check; kept across reconnects
        private long lastId;
        private int reading;

        internal TossRealtimeClient(TossTransport transport, TossRealtimeOptions options, RealtimeConnector connector)
        {
            this.transport = transport;
            this.options = (options ?? throw new ArgumentNullException(nameof(options))).Validated();
            this.connector = connector;
            clock = transport.Clock;
            declarePacer = new RequestPacer(DeclareInterval, clock);
            events = new EventQueue(this.options.MarketDataBufferSize);
        }

        private bool IsDisposed
        {
            get { lock (gate) return disposed; }
        }

        /// <summary>
        /// Replaces the whole subscription set (an empty set unsubscribes from everything) and returns the server's answer.
        /// Connects on first use and waits while the client is reconnecting. Targets the server rejects are not declared again
        /// after a reconnect. The set passed last is declared on every connection until the server has answered it, so a call
        /// that fails before the answer (including a failed account lookup or a cancellation) still takes effect once a
        /// connection comes up.
        /// </summary>
        /// <exception cref="TossRealtimeException">
        /// The server refused the whole declaration (the previous set stays in effect), the connection attempt this call waited
        /// for failed (<c>connect-failed</c>; the client keeps retrying and declares this set when the connection comes up, but
        /// the result of that declaration, such as rejected targets, is not reported: call this method again after
        /// <see cref="RealtimeConnectionState.Connected"/> to get it), the connection closed before the answer
        /// (<c>connection-closed</c>), the handshake was refused with 403 (<c>forbidden</c>), token issuance failed for good
        /// (<c>token-failed</c>), the account for the personal subscriptions cannot be chosen (<c>account-failed</c>), or the
        /// <see cref="TossInvestClient"/> it was created from was disposed (<c>client-disposed</c>).
        /// </exception>
        /// <exception cref="TossTokenException">
        /// The account lookup for <see cref="RealtimeSubscription.Orders"/> or <see cref="RealtimeSubscription.ConditionalOrders"/>
        /// without <see cref="TossInvestOptions.AccountSeq"/> could not get an access token. The client keeps the set and retries
        /// the lookup on each connection.
        /// </exception>
        /// <exception cref="TossNotSentException">
        /// That account lookup was not sent (the client keeps the set and retries), or found no single account to use
        /// (<see cref="TossNotSentException.IsRetryable"/> is false: the client then stops with <c>account-failed</c>).
        /// </exception>
        /// <exception cref="TossApiException">That account lookup was answered with an error status. The client keeps the set and retries.</exception>
        /// <exception cref="TimeoutException">No answer within <see cref="TossRealtimeOptions.AckTimeout"/>.</exception>
        public async Task<SubscriptionResult> SetSubscriptionsAsync(
            IEnumerable<RealtimeSubscription> subscriptions, CancellationToken cancellationToken = default)
        {
            if (subscriptions is null)
                throw new ArgumentNullException(nameof(subscriptions));
            var list = subscriptions.ToList();
            if (list.Any(s => s is null))
                throw new ArgumentException("The subscriptions must not contain null.", nameof(subscriptions));

            var version = Want(list);
            await declareLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var topics = await ResolveAsync(list, cancellationToken).ConfigureAwait(false);
                var session = await Tasks.WaitAsync(CurrentSession(), cancellationToken).ConfigureAwait(false);
                return await session.DeclareAsync(topics, version, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                declareLock.Release();
            }
        }

        /// <summary>
        /// Reads events until the client is disposed. One reader at a time. The read loop never waits for the reader: trades
        /// and orderbooks beyond <see cref="TossRealtimeOptions.MarketDataBufferSize"/> drop the oldest, other events queue up.
        /// </summary>
        /// <exception cref="TossRealtimeException">The client stopped: the handshake was refused with 403 (<c>forbidden</c>), token issuance failed for good (<c>token-failed</c>), the account for the personal subscriptions cannot be chosen (<c>account-failed</c>), or the <see cref="TossInvestClient"/> it was created from was disposed (<c>client-disposed</c>).</exception>
        public async IAsyncEnumerable<RealtimeEvent> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref reading, 1) == 1)
                throw new InvalidOperationException("ReadAllAsync already has a reader.");
            try
            {
                while (true)
                {
                    var item = await events.TakeAsync(cancellationToken).ConfigureAwait(false);
                    if (item is null)
                        yield break;
                    yield return item;
                }
            }
            finally
            {
                Volatile.Write(ref reading, 0);
            }
        }

        /// <summary>Closes the connection, stops reconnecting and ends <see cref="ReadAllAsync"/> after the queued events.</summary>
        public async ValueTask DisposeAsync()
        {
            Task? loop;
            Session? live;
            TaskCompletionSource<Session> pending;
            lock (gate)
            {
                if (disposed)
                    return;
                disposed = true;
                loop = run;
                pending = ready;
                live = ready.Task.Status == TaskStatus.RanToCompletion ? ready.Task.Result : null;
            }
            pending.TrySetException(new ObjectDisposedException(nameof(TossRealtimeClient)));
            if (live is not null)
                await live.CloseAsync().ConfigureAwait(false);
            stop.Cancel();
            if (loop is not null)
                await loop.ConfigureAwait(false);
            events.Complete(null);
        }

        private static TaskCompletionSource<Session> NewReady()
        {
            var source = new TaskCompletionSource<Session>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Observed so a failed attempt nobody waited for is not an unobserved exception.
            _ = source.Task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            return source;
        }

        /// <summary>Records the set the client converges to and starts the connection loop. Returns the set's version.</summary>
        private long Want(List<RealtimeSubscription> subscriptions)
        {
            lock (gate)
            {
                if (disposed)
                    throw new ObjectDisposedException(nameof(TossRealtimeClient));
                if (fatal is not null)
                    ExceptionDispatchInfo.Capture(fatal).Throw();
                desired = subscriptions;
                run ??= Task.Run(() => RunAsync(stop.Token));
                return ++desiredVersion;
            }
        }

        private Task<Session> CurrentSession()
        {
            lock (gate)
            {
                if (disposed)
                    throw new ObjectDisposedException(nameof(TossRealtimeClient));
                if (fatal is not null)
                    return Task.FromException<Session>(fatal);
                run ??= Task.Run(() => RunAsync(stop.Token));
                return ready.Task;
            }
        }

        private async Task<List<Topic>> ResolveAsync(List<RealtimeSubscription> subscriptions, CancellationToken cancellationToken)
        {
            string? account = null;
            var topics = new List<Topic>();
            foreach (var subscription in subscriptions)
            {
                var codes = subscription.Codes;
                if (codes is null)
                {
                    account ??= (await transport.ResolveAccountSeqAsync(cancellationToken).ConfigureAwait(false)).ToString(CultureInfo.InvariantCulture);
                    codes = new[] { account };
                }
                var topic = topics.Find(t => t.Type == subscription.Type);
                if (topic is null)
                    topics.Add(topic = new Topic(subscription.Type, new List<string>()));
                foreach (var code in codes)
                {
                    if (!topic.Codes.Contains(code))
                        topic.Codes.Add(code);
                }
            }
            return topics;
        }

        private async Task RunAsync(CancellationToken stopToken)
        {
            var retry = 0;               // the backoff step before the next attempt; 0 connects at once
            var skipDelay = false;
            var authInvalidated = false; // at most once per connection cycle: each re-issue revokes the REST side's token
            var connectedBefore = false;
            try
            {
                while (true)
                {
                    if (retry > 0 && !skipDelay)
                        await clock.Delay(ReconnectDelay(retry), stopToken).ConfigureAwait(false);
                    skipDelay = false;

                    string? token = null;
                    WebSocket? socket = null;
                    Session? session = null;
                    var resolving = false;
                    try
                    {
                        token = await transport.Tokens.GetTokenAsync(stopToken).ConfigureAwait(false);
                        socket = await ConnectAsync(token, stopToken).ConfigureAwait(false);
                        session = new Session(this, socket, token, stopToken);
                        session.Start();
                        List<RealtimeSubscription>? unsettled;
                        List<Topic> set;
                        long version;
                        lock (gate)
                        {
                            unsettled = desiredVersion > settledVersion ? desired : null;
                            version = unsettled is null ? settledVersion : desiredVersion;
                            set = remembered;
                        }
                        if (unsettled is not null)
                        {
                            resolving = true;
                            set = await ResolveAsync(unsettled, stopToken).ConfigureAwait(false);
                            resolving = false;
                        }
                        if (set.Count > 0)
                            await session.DeclareAsync(set, version, stopToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!stopToken.IsCancellationRequested)
                    {
                        session?.End(null);
                        socket?.Dispose();
                        if (ex is ObjectDisposedException && (token is null || resolving))
                        {
                            Stop(new TossRealtimeException(
                                "client-disposed", "The TossInvestClient this realtime client was created from has been disposed.", ex));
                            return;
                        }
                        if (ex is TossTokenException tokenError && !tokenError.IsRetryable)
                        {
                            // Wrong credentials or a refused IP: retrying would only hit /oauth2/token forever.
                            Stop(new TossRealtimeException("token-failed", "Could not get an access token: " + ex.Message, ex));
                            return;
                        }
                        if (ex is TossNotSentException { IsRetryable: false })
                        {
                            // Several accounts and none configured, or no match: reconnecting never resolves it.
                            Stop(new TossRealtimeException("account-failed", "Could not choose the account for the personal subscriptions: " + ex.Message, ex));
                            return;
                        }
                        var status = ex is RealtimeHandshakeException handshake ? handshake.StatusCode : 0;
                        if (status == 403)
                        {
                            Stop(new TossRealtimeException(
                                "forbidden", "The WebSocket handshake was refused with 403: this IP address is not on the Open API allow list.", ex));
                            return;
                        }
                        if ((status == 401 || status is null) && token is not null && !authInvalidated)
                        {
                            authInvalidated = true;
                            transport.Tokens.Invalidate(token);
                            skipDelay = true;
                            continue;
                        }
                        var failure = ex as TossRealtimeException
                            ?? new TossRealtimeException("connect-failed", "Could not connect to the realtime endpoint: " + ex.Message, ex);
                        FailAttempt(failure);
                        events.Add(new ConnectionEvent(RealtimeConnectionState.ConnectFailed, failure));
                        retry++;
                        continue;
                    }
                    catch
                    {
                        session?.End(null);
                        socket?.Dispose();
                        throw;
                    }

                    authInvalidated = false;
                    retry = 1;
                    events.Add(new ConnectionEvent(connectedBefore ? RealtimeConnectionState.Reconnected : RealtimeConnectionState.Connected, null));
                    connectedBefore = true;
                    lock (gate)
                        ready.TrySetResult(session);

                    var error = await session.Completion.ConfigureAwait(false);
                    lock (gate)
                    {
                        if (!disposed)
                            ready = NewReady();
                    }
                    socket.Dispose();
                    if (stopToken.IsCancellationRequested || IsDisposed)
                        return;
                    if (session.AuthRevoked)
                    {
                        transport.Tokens.Invalidate(token);
                        authInvalidated = true;
                    }
                    events.Add(new ConnectionEvent(RealtimeConnectionState.Disconnected, error));
                }
            }
            catch (Exception ex)
            {
                // After DisposeAsync any failure is just the teardown.
                if (!stopToken.IsCancellationRequested)
                    Stop(new TossRealtimeException("internal-error", "The realtime client stopped: " + ex.Message, ex));
            }
        }

        private async Task<WebSocket> ConnectAsync(string token, CancellationToken stopToken)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
            clock.ScheduleTimeout(attempt, options.AckTimeout);
            try
            {
                return await connector(options.Address, token, attempt.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!stopToken.IsCancellationRequested)
            {
                throw new TimeoutException($"The WebSocket handshake timed out after {options.AckTimeout}.", ex);
            }
        }

        private TimeSpan ReconnectDelay(int retry)
        {
            var step = TimeSpan.FromTicks(FirstReconnectDelay.Ticks << Math.Min(retry - 1, 16));
            if (step > options.MaxReconnectDelay)
                step = options.MaxReconnectDelay;
            // Jitter shortens the step by up to half, so clients that dropped together do not reconnect together.
            return TimeSpan.FromTicks((long)(step.Ticks * (1 - 0.5 * clock.Jitter())));
        }

        private void FailAttempt(Exception error)
        {
            TaskCompletionSource<Session> failed;
            lock (gate)
            {
                if (disposed)
                    return;
                failed = ready;
                ready = NewReady();
            }
            failed.TrySetException(error);
        }

        private void Stop(TossRealtimeException error)
        {
            TaskCompletionSource<Session> failed;
            lock (gate)
            {
                fatal = error;
                failed = ready;
            }
            failed.TrySetException(error);
            events.Complete(error);
        }

        /// <summary>Handles one text frame. Returns false when the session must end (<c>server-shutdown</c>, <c>auth-revoked</c>).</summary>
        private bool HandleFrame(Session session, byte[] frame)
        {
            try
            {
                using var document = JsonDocument.Parse(frame);
                var root = document.RootElement;
                switch (root.ValueKind == JsonValueKind.Object ? StringProperty(root, "type") : null)
                {
                    case "pong":
                        Volatile.Write(ref pongSeen, true);
                        return true;
                    case "subscriptions":
                        session.Acknowledge(StringProperty(root, "id"), root.Deserialize<AckFrame>(TossJson.Options)!);
                        return true;
                    case "error":
                        var id = StringProperty(root, "id");
                        var body = root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object ? e : default;
                        var code = body.ValueKind == JsonValueKind.Object ? StringProperty(body, "code") ?? "" : "";
                        var error = new TossRealtimeException(code, body.ValueKind == JsonValueKind.Object ? StringProperty(body, "message") ?? "" : "");
                        if (id is not null && session.Reject(id, error))
                            return true;
                        if (id is null && (code == "server-shutdown" || code == "auth-revoked"))
                        {
                            session.AuthRevoked = code == "auth-revoked";
                            session.End(error);
                            return false;
                        }
                        break;
                    case "message":
                        var item = ParseMessage(root);
                        if (item is not null)
                        {
                            events.Add(item);
                            return true;
                        }
                        break;
                }
            }
            catch (JsonException)
            {
                // Kept as an unknown event: dropping it could lose an order event.
            }
            events.Add(new UnknownEvent(Encoding.UTF8.GetString(frame)));
            return true;
        }

        private static RealtimeEvent? ParseMessage(JsonElement root)
        {
            var topic = StringProperty(root, "topic");
            var split = topic?.LastIndexOf(':') ?? -1;
            if (split <= 0 || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                return null;
            var kind = topic!.Substring(0, split);
            var code = topic.Substring(split + 1);
            switch (kind)
            {
                case "trade:us":
                case "trade:kr":
                    return new TradeEvent(MarketOf(kind), code, data.Deserialize<Trade>(TossJson.Options)!);
                case "orderbook:us":
                case "orderbook:kr":
                    return new OrderbookEvent(MarketOf(kind), code, data.Deserialize<OrderbookResponse>(TossJson.Options)!);
                case "personal:order":
                    var order = data.Deserialize<OrderData>(TossJson.Options)!;
                    return new OrderEvent(order.Event, AccountSeqOf(code), order.Order);
                case "personal:conditional-order":
                    var conditional = data.Deserialize<ConditionalOrderData>(TossJson.Options)!;
                    return new ConditionalOrderEvent(conditional.Event, AccountSeqOf(code), conditional.ConditionalOrder);
                default:
                    return null;
            }
        }

        private static MarketCountry MarketOf(string kind) => kind.EndsWith(":us", StringComparison.Ordinal) ? MarketCountry.Us : MarketCountry.Kr;

        private static long AccountSeqOf(string code) =>
            long.TryParse(code, NumberStyles.None, CultureInfo.InvariantCulture, out var seq) ? seq : throw new JsonException($"'{code}' is not an accountSeq.");

        private static string? StringProperty(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        private static byte[] DeclarationFrame(string id, List<Topic> topics)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartArray();
                writer.WriteStartObject();
                writer.WriteString("id", id);
                writer.WriteEndObject();
                foreach (var topic in topics)
                {
                    writer.WriteStartObject();
                    writer.WriteString("type", topic.Type);
                    writer.WriteStartArray("codes");
                    foreach (var code in topic.Codes)
                        writer.WriteStringValue(code);
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            return stream.ToArray();
        }

        private static List<Topic> Without(List<Topic> topics, IReadOnlyList<SubscriptionRejection> rejected)
        {
            if (rejected.Count == 0)
                return topics;
            var targets = new HashSet<string>(rejected.Select(r => r.Target), StringComparer.Ordinal);
            return topics
                .Select(t => new Topic(t.Type, t.Codes.Where(c => !targets.Contains(t.Type + ":" + c)).ToList()))
                .Where(t => t.Codes.Count > 0) // an empty codes array would fail the whole declaration with no-codes
                .ToList();
        }

        private sealed class Topic
        {
            internal Topic(string type, List<string> codes)
            {
                Type = type;
                Codes = codes;
            }

            internal string Type { get; }

            internal List<string> Codes { get; }
        }

        /// <summary>One WebSocket connection: its read loop, ping loop, serialized sends and unanswered declarations.</summary>
        private sealed class Session
        {
            private readonly object gate = new object();
            private readonly TossRealtimeClient owner;
            private readonly SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);
            private readonly CancellationTokenSource cts;
            private readonly Dictionary<string, Pending> pending = new Dictionary<string, Pending>(StringComparer.Ordinal);
            private bool ended;
            private Exception? endError;
            private int received;

            internal Session(TossRealtimeClient owner, WebSocket socket, string token, CancellationToken stopToken)
            {
                this.owner = owner;
                Socket = socket;
                Token = token;
                cts = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
            }

            internal WebSocket Socket { get; }

            internal string Token { get; }

            internal bool AuthRevoked { get; set; }

            /// <summary>Completes with the reason the session ended (null for a close without one). Never faults.</summary>
            internal Task<Exception?> Completion { get; private set; } = Task.FromResult<Exception?>(null);

            internal void Start()
            {
                Completion = Task.Run(ReceiveLoopAsync);
                _ = Task.Run(PingLoopAsync);
            }

            /// <summary>Ends the session once: fails the unanswered declarations and stops both loops.</summary>
            internal void End(Exception? error)
            {
                List<Pending> unanswered;
                lock (gate)
                {
                    if (ended)
                        return;
                    ended = true;
                    endError = error;
                    unanswered = pending.Values.ToList();
                    pending.Clear();
                }
                foreach (var entry in unanswered)
                    entry.Result.TrySetException(Closed(error));
                cts.Cancel();
            }

            internal async Task<SubscriptionResult> DeclareAsync(List<Topic> topics, long version, CancellationToken cancellationToken)
            {
                await owner.declarePacer.AcquireAsync(cancellationToken).ConfigureAwait(false);
                var id = Interlocked.Increment(ref owner.lastId).ToString(CultureInfo.InvariantCulture);
                var entry = new Pending(topics, version);
                lock (gate)
                {
                    if (ended)
                        throw Closed(endError);
                    pending.Add(id, entry);
                }
                try
                {
                    try
                    {
                        await SendAsync(DeclarationFrame(id, topics), cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        End(ex);
                        throw Closed(ex);
                    }
                    using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var timeout = owner.clock.Delay(owner.options.AckTimeout, timer.Token);
                    var done = await Task.WhenAny(entry.Result.Task, timeout).ConfigureAwait(false);
                    timer.Cancel();
                    if (done == entry.Result.Task)
                        return await entry.Result.Task.ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new TimeoutException($"The server did not answer the subscription declaration within {owner.options.AckTimeout}.");
                }
                finally
                {
                    lock (gate)
                        pending.Remove(id);
                }
            }

            internal void Acknowledge(string? id, AckFrame ack)
            {
                var entry = Take(id);
                if (entry is null)
                    return; // not ours, or it already timed out
                var rejected = (ack.Rejected ?? new List<RejectionFrame>())
                    .Select(r => new SubscriptionRejection(r.Target ?? "", r.Code ?? "", r.Message ?? ""))
                    .ToList();
                var result = new SubscriptionResult(ack.Subscribed ?? new List<string>(), rejected);
                // Updated here, before the read loop can end, so a reconnect always re-declares the acknowledged set.
                lock (owner.gate)
                {
                    // A late answer to an older version must not undo a later call's result.
                    if (entry.Version >= owner.settledVersion)
                    {
                        owner.settledVersion = entry.Version;
                        owner.remembered = Without(entry.Topics, rejected);
                    }
                }
                entry.Result.TrySetResult(result);
            }

            internal bool Reject(string id, TossRealtimeException error)
            {
                var entry = Take(id);
                if (entry is null)
                    return false;
                // Refused as a whole: the previous set stays in effect on the server, so remembered is kept.
                lock (owner.gate)
                    owner.settledVersion = Math.Max(owner.settledVersion, entry.Version);
                entry.Result.TrySetException(error);
                return true;
            }

            internal async Task CloseAsync()
            {
                using var timeout = new CancellationTokenSource();
                owner.clock.ScheduleTimeout(timeout, CloseTimeout);
                try
                {
                    await sendLock.WaitAsync(timeout.Token).ConfigureAwait(false);
                    try
                    {
                        await Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        sendLock.Release();
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException || ex is WebSocketException || ex is ObjectDisposedException || ex is InvalidOperationException)
                {
                    // Best effort; the socket is disposed next anyway.
                }
            }

            private Pending? Take(string? id)
            {
                if (id is null)
                    return null;
                lock (gate)
                {
                    if (!pending.TryGetValue(id, out var entry))
                        return null;
                    pending.Remove(id);
                    return entry;
                }
            }

            private Exception Closed(Exception? cause) => owner.IsDisposed
                ? new ObjectDisposedException(nameof(TossRealtimeClient))
                : new TossRealtimeException("connection-closed", "The realtime connection closed before the server answered.", cause);

            private async Task SendAsync(byte[] frame, CancellationToken waitToken)
            {
                // A WebSocket allows one send at a time, and the ping loop sends too.
                await sendLock.WaitAsync(waitToken).ConfigureAwait(false);
                try
                {
                    // The session token, not the caller's: cancelling a send aborts the socket.
                    await Socket.SendAsync(new ArraySegment<byte>(frame), WebSocketMessageType.Text, true, cts.Token).ConfigureAwait(false);
                }
                finally
                {
                    sendLock.Release();
                }
            }

            private async Task<Exception?> ReceiveLoopAsync()
            {
                var buffer = new byte[8192];
                using var message = new MemoryStream();
                try
                {
                    while (true)
                    {
                        var result = await Socket.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token).ConfigureAwait(false);
                        Interlocked.Increment(ref received);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            End(null);
                            break;
                        }
                        message.Write(buffer, 0, result.Count);
                        if (!result.EndOfMessage)
                            continue;
                        var frame = message.ToArray();
                        message.SetLength(0);
                        if (result.MessageType == WebSocketMessageType.Text && !owner.HandleFrame(this, frame))
                            break;
                    }
                }
                catch (Exception ex)
                {
                    End(ex);
                }
                lock (gate)
                    return endError;
            }

            /// <summary>Ends a half-open session: nothing at all arrived within the ack timeout of a PING.</summary>
            private async Task ExpectAnswerAsync(int before)
            {
                try
                {
                    await owner.clock.Delay(owner.options.AckTimeout, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                // Only once a pong was ever seen: the live server answering PING is documented but unobserved, and a wrong
                // assumption must not reconnect a quiet market in a loop.
                if (Volatile.Read(ref owner.pongSeen) && Volatile.Read(ref received) == before)
                    End(new TimeoutException($"The server sent nothing within {owner.options.AckTimeout} of a PING."));
            }

            private async Task PingLoopAsync()
            {
                try
                {
                    // The first PING goes out at once, so a connection that freezes within its first interval is detected too.
                    while (true)
                    {
                        var before = Volatile.Read(ref received);
                        await SendAsync(PingFrame, cts.Token).ConfigureAwait(false);
                        _ = ExpectAnswerAsync(before);
                        await owner.clock.Delay(owner.options.PingInterval, cts.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    End(ex);
                }
            }
        }

        private sealed class Pending
        {
            internal Pending(List<Topic> topics, long version)
            {
                Topics = topics;
                Version = version;
            }

            internal List<Topic> Topics { get; }

            internal long Version { get; }

            internal TaskCompletionSource<SubscriptionResult> Result { get; } =
                new TaskCompletionSource<SubscriptionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed class AckFrame
        {
            [JsonPropertyName("subscribed")]
            public List<string>? Subscribed { get; set; }

            [JsonPropertyName("rejected")]
            public List<RejectionFrame>? Rejected { get; set; }
        }

        private sealed class RejectionFrame
        {
            [JsonPropertyName("target")]
            public string? Target { get; set; }

            [JsonPropertyName("code")]
            public string? Code { get; set; }

            [JsonPropertyName("message")]
            public string? Message { get; set; }
        }

        private sealed class OrderData
        {
            [JsonPropertyName("event")]
            [JsonRequired]
            public OrderEventType Event { get; set; }

            [JsonPropertyName("order")]
            [JsonRequired]
            public Order Order { get; set; } = default!;
        }

        private sealed class ConditionalOrderData
        {
            [JsonPropertyName("event")]
            [JsonRequired]
            public ConditionalOrderEventType Event { get; set; }

            [JsonPropertyName("conditionalOrder")]
            [JsonRequired]
            public ConditionalOrderDetailResponse ConditionalOrder { get; set; } = default!;
        }
    }
}
