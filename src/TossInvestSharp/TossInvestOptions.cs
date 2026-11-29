namespace TossInvestSharp
{
    /// <summary>Settings for <see cref="TossInvestClient"/>. The client copies them when it is constructed.</summary>
    public sealed class TossInvestOptions
    {
        /// <summary>The Open API client id. Required.</summary>
        public string ClientId { get; set; } = "";

        /// <summary>The Open API client secret. Required.</summary>
        public string ClientSecret { get; set; } = "";

        /// <summary>
        /// The account number (for example <c>123-45-678901</c>) used for account-scoped calls. It is matched by digits
        /// against <c>GET /api/v1/accounts</c> to find the accountSeq the API expects. When neither this nor
        /// <see cref="AccountSeq"/> is set, the only account of the credentials is used.
        /// </summary>
        public string? AccountNo { get; set; }

        /// <summary>The accountSeq for account-scoped calls. When set, it is used directly and no account lookup is made.</summary>
        public long? AccountSeq { get; set; }

        /// <summary>The REST base address. Default <c>https://openapi.tossinvest.com</c>.</summary>
        public Uri BaseAddress { get; set; } = new Uri("https://openapi.tossinvest.com");

        /// <summary>The timeout of one API request attempt. Default 15 seconds.</summary>
        public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(15);

        /// <summary>The timeout of one token issuance attempt. Default 10 seconds.</summary>
        public TimeSpan TokenTimeout { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>The number of retries after the first attempt for retryable failures. Default 4.</summary>
        public int MaxRetries { get; set; } = 4;
    }
}
