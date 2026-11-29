using TossInvestSharp.Internal;

namespace TossInvestSharp
{
    /// <summary>
    /// Client for the Toss Securities Open API.
    /// </summary>
    /// <remarks>
    /// One instance owns one access token. The API keeps exactly one valid token per client id and issuing a new one
    /// revokes the previous one, so use a single instance per set of credentials for the whole process: two instances with
    /// the same credentials keep revoking each other's token. The instance is thread-safe.
    /// </remarks>
    public sealed partial class TossInvestClient : IDisposable
    {
        private readonly HttpClient? ownedHttpClient;

        /// <summary>Creates a client with its own <see cref="HttpClient"/>, disposed with the client.</summary>
        public TossInvestClient(TossInvestOptions options)
            : this(options, CreateHttpClient(), ownsHttpClient: true, TransportClock.System)
        {
        }

        /// <summary>
        /// Creates a client that sends through <paramref name="httpClient"/>. The caller keeps ownership of it; its
        /// <see cref="HttpClient.BaseAddress"/> is not used, and its <see cref="HttpClient.Timeout"/> should be longer than
        /// <see cref="TossInvestOptions.RequestTimeout"/>.
        /// </summary>
        public TossInvestClient(TossInvestOptions options, HttpClient httpClient)
            : this(options, httpClient ?? throw new ArgumentNullException(nameof(httpClient)), ownsHttpClient: false, TransportClock.System)
        {
        }

        internal TossInvestClient(TossInvestOptions options, HttpClient httpClient, bool ownsHttpClient, TransportClock clock)
        {
            Validate(options);
            if (ownsHttpClient)
                ownedHttpClient = httpClient;
            Transport = new TossTransport(options, httpClient, clock);
        }

        internal TossTransport Transport { get; }

        /// <summary>
        /// Marks the client disposed and disposes the <see cref="HttpClient"/> the client created; a caller-supplied one is
        /// left alone. Calls made afterwards, and calls still in flight or waiting, throw <see cref="ObjectDisposedException"/>.
        /// </summary>
        public void Dispose()
        {
            Transport.Dispose();
            ownedHttpClient?.Dispose();
        }

        internal static HttpClient CreateHttpClient() =>
            // Timeouts are per attempt in the transport.
#if NET8_0_OR_GREATER
            // A client that lives for weeks must still pick up DNS changes.
            new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(15) }) { Timeout = Timeout.InfiniteTimeSpan };
#else
            new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
#endif

        private static void Validate(TossInvestOptions options)
        {
            if (options is null)
                throw new ArgumentNullException(nameof(options));
            if (string.IsNullOrWhiteSpace(options.ClientId))
                throw new ArgumentException("TossInvestOptions.ClientId is required.", nameof(options));
            if (string.IsNullOrWhiteSpace(options.ClientSecret))
                throw new ArgumentException("TossInvestOptions.ClientSecret is required.", nameof(options));
            if (!string.IsNullOrEmpty(options.AccountNo) && !options.AccountNo!.Any(c => c >= '0' && c <= '9'))
                throw new ArgumentException("TossInvestOptions.AccountNo must contain the digits of the account number.", nameof(options));
            if (options.AccountSeq <= 0)
                throw new ArgumentOutOfRangeException(nameof(options), "TossInvestOptions.AccountSeq must be positive.");
            if (options.BaseAddress is null || !options.BaseAddress.IsAbsoluteUri)
                throw new ArgumentException("TossInvestOptions.BaseAddress must be an absolute URI.", nameof(options));
            if (options.RequestTimeout <= TimeSpan.Zero && options.RequestTimeout != Timeout.InfiniteTimeSpan)
                throw new ArgumentException("TossInvestOptions.RequestTimeout must be positive.", nameof(options));
            if (options.TokenTimeout <= TimeSpan.Zero && options.TokenTimeout != Timeout.InfiniteTimeSpan)
                throw new ArgumentException("TossInvestOptions.TokenTimeout must be positive.", nameof(options));
            if (options.MaxRetries < 0)
                throw new ArgumentException("TossInvestOptions.MaxRetries must not be negative.", nameof(options));
        }
    }
}
