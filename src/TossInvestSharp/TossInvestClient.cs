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

        /// <summary>Disposes the <see cref="HttpClient"/> the client created. A caller-supplied one is left alone.</summary>
        public void Dispose() => ownedHttpClient?.Dispose();

        private static HttpClient CreateHttpClient() =>
            // Timeouts are per attempt in the transport.
            new HttpClient { Timeout = Timeout.InfiniteTimeSpan };

        private static void Validate(TossInvestOptions options)
        {
            if (options is null)
                throw new ArgumentNullException(nameof(options));
            if (string.IsNullOrWhiteSpace(options.ClientId))
                throw new ArgumentException("TossInvestOptions.ClientId is required.", nameof(options));
            if (string.IsNullOrWhiteSpace(options.ClientSecret))
                throw new ArgumentException("TossInvestOptions.ClientSecret is required.", nameof(options));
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
