using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using TossInvestSharp.Models;

namespace TossInvestSharp
{
    public sealed partial class MarketApi
    {
        // The API accepts at most 200 comma-separated symbols per request.
        private const int MaxSymbolsPerRequest = 200;

        // Mirrors GetKrMarketCalendarAsync and GetUsMarketCalendarAsync (same paths and Rate Limits Group), read as raw JSON.
        private const string KrMarketCalendarPath = "/api/v1/market-calendar/KR";
        private const string UsMarketCalendarPath = "/api/v1/market-calendar/US";
        private const string MarketCalendarRateLimitGroup = "MARKET_INFO";

        /// <summary>
        /// Current prices for any number of symbols: sent one request of at most 200 symbols after another, results in order.
        /// No symbols means an empty list and no request.
        /// </summary>
        /// <param name="symbols">The symbols.</param>
        /// <param name="cancellationToken">Cancels the requests.</param>
        public Task<IReadOnlyList<PriceResponse>> GetPricesAsync(IEnumerable<string> symbols, CancellationToken cancellationToken = default) =>
            ChunkedAsync(symbols, GetPricesAsync, cancellationToken);

        /// <summary>
        /// Stock information for any number of symbols: sent one request of at most 200 symbols after another, results in
        /// order. No symbols means an empty list and no request.
        /// </summary>
        /// <param name="symbols">The symbols.</param>
        /// <param name="cancellationToken">Cancels the requests.</param>
        public Task<IReadOnlyList<StockInfo>> GetStocksAsync(IEnumerable<string> symbols, CancellationToken cancellationToken = default) =>
            ChunkedAsync(symbols, GetStocksAsync, cancellationToken);

        /// <summary>
        /// Whether <paramref name="date"/> (the market's local date) has a regular session. A holiday is concluded only from an
        /// explicit null session; a response without the session key, or for another date, throws
        /// <see cref="TossInvestException"/> instead of guessing.
        /// </summary>
        /// <param name="market"><see cref="MarketCountry.Kr"/> or <see cref="MarketCountry.Us"/>.</param>
        /// <param name="date">The date to check.</param>
        /// <param name="cancellationToken">Cancels the request.</param>
        public async Task<bool> IsBusinessDayAsync(MarketCountry market, DateTime date, CancellationToken cancellationToken = default)
        {
            var kr = market == MarketCountry.Kr;
            if (!kr && market != MarketCountry.Us)
                throw new ArgumentException($"Unsupported market '{market}'.", nameof(market));
            var day = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var result = await _transport.SendAsync<JsonElement>(
                HttpMethod.Get, kr ? KrMarketCalendarPath : UsMarketCalendarPath, MarketCalendarRateLimitGroup,
                new[] { new KeyValuePair<string, string>("date", day) }, null, account: false, nonIdempotent: false,
                cancellationToken).ConfigureAwait(false);

            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("today", out var today) || today.ValueKind != JsonValueKind.Object)
                throw new TossInvestException($"The {market} market calendar has no 'today'.");
            var answered = today.TryGetProperty("date", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
            if (answered != day)
                throw new TossInvestException($"The {market} market calendar answered for {answered ?? "no date"} instead of {day}.");

            var holder = today;
            if (kr)
            {
                if (!today.TryGetProperty("integrated", out holder))
                    throw new TossInvestException("The KR market calendar has no 'integrated' sessions.");
                if (holder.ValueKind == JsonValueKind.Null)
                    return false;
                if (holder.ValueKind != JsonValueKind.Object)
                    throw new TossInvestException("The KR market calendar's 'integrated' is not an object.");
            }
            if (!holder.TryGetProperty("regularMarket", out var regular))
                throw new TossInvestException($"The {market} market calendar has no 'regularMarket'.");
            return regular.ValueKind switch
            {
                JsonValueKind.Null => false,
                JsonValueKind.Object => true,
                _ => throw new TossInvestException($"The {market} market calendar's 'regularMarket' is not an object."),
            };
        }

        private static async Task<IReadOnlyList<T>> ChunkedAsync<T>(
            IEnumerable<string> symbols, Func<string, CancellationToken, Task<IReadOnlyList<T>>> send, CancellationToken cancellationToken)
        {
            if (symbols is null)
                throw new ArgumentNullException(nameof(symbols));
            var all = symbols.ToList();
            if (all.Any(string.IsNullOrWhiteSpace))
                throw new ArgumentException("The symbols cannot contain a null, empty or whitespace element.", nameof(symbols));
            var results = new List<T>();
            for (var i = 0; i < all.Count; i += MaxSymbolsPerRequest)
            {
                var chunk = string.Join(",", all.Skip(i).Take(MaxSymbolsPerRequest));
                results.AddRange(await send(chunk, cancellationToken).ConfigureAwait(false));
            }
            return results;
        }
    }
}
