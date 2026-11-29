using System.Runtime.CompilerServices;
using TossInvestSharp.Models;

namespace TossInvestSharp
{
    public sealed partial class OrdersApi
    {
        /// <summary>
        /// Every closed order, following <c>nextCursor</c> over <see cref="GetOrdersAsync"/> with the CLOSED filter until the
        /// last page. Pages are requested as the enumeration needs them; stop enumerating to stop requesting.
        /// </summary>
        /// <param name="symbol">Only orders for this symbol.</param>
        /// <param name="from">First order date (Korea time).</param>
        /// <param name="to">Last order date (Korea time).</param>
        /// <param name="pageSize">Orders per request, 1 to 100.</param>
        /// <param name="cancellationToken">Cancels the current request.</param>
        public IAsyncEnumerable<Order> GetClosedOrdersAsync(
            string? symbol = null, DateTime? from = null, DateTime? to = null, int pageSize = 100,
            CancellationToken cancellationToken = default)
        {
            if (pageSize < 1 || pageSize > 100)
                throw new ArgumentOutOfRangeException(nameof(pageSize), pageSize, "The page size must be between 1 and 100.");
            return Flatten(ClosedOrderPagesAsync(symbol, from, to, pageSize, cancellationToken));
        }

        /// <summary>
        /// The closed order with <paramref name="orderId"/>, or null when it is not in the first <paramref name="maxPages"/>
        /// pages of 100. Use it when <see cref="GetOrderAsync"/> still reports a finished order as pending.
        /// </summary>
        /// <param name="orderId">The order to find.</param>
        /// <param name="symbol">The order's symbol, to narrow the search.</param>
        /// <param name="from">The order's date (Korea time), to narrow the search.</param>
        /// <param name="maxPages">How many pages of 100 orders to search at most.</param>
        /// <param name="cancellationToken">Cancels the search.</param>
        public async Task<Order?> FindClosedOrderAsync(
            string orderId, string? symbol = null, DateTime? from = null, int maxPages = 5,
            CancellationToken cancellationToken = default)
        {
            if (orderId is null)
                throw new ArgumentNullException(nameof(orderId));
            if (orderId.Length == 0)
                throw new ArgumentException("The order id cannot be empty.", nameof(orderId));
            if (maxPages < 1)
                throw new ArgumentOutOfRangeException(nameof(maxPages), maxPages, "At least one page must be searched.");
            var pages = 0;
            await foreach (var page in ClosedOrderPagesAsync(symbol, from, null, 100, cancellationToken).ConfigureAwait(false))
            {
                foreach (var order in page.Orders)
                {
                    if (order.OrderId == orderId)
                        return order;
                }
                if (++pages == maxPages)
                    break;
            }
            return null;
        }

        private async IAsyncEnumerable<PaginatedOrderResponse> ClosedOrderPagesAsync(
            string? symbol, DateTime? from, DateTime? to, int pageSize,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            string? cursor = null;
            while (true)
            {
                var page = await GetOrdersAsync(OrderStatusFilter.Closed, symbol, from, to, cursor, pageSize, cancellationToken)
                    .ConfigureAwait(false);
                yield return page;
                if (!page.HasNext || page.NextCursor is null)
                    yield break;
                cursor = page.NextCursor;
            }
        }

        private static async IAsyncEnumerable<Order> Flatten(
            IAsyncEnumerable<PaginatedOrderResponse> pages, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var page in pages.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                foreach (var order in page.Orders)
                    yield return order;
            }
        }
    }
}
