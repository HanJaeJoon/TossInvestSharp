using TossInvestSharp.Models;
using TossInvestSharp.Tests.Fakes;

namespace TossInvestSharp.Tests.Generated
{
    public class DogfoodRound1GeneratedTests
    {
        private readonly FakeHttpHandler handler = new FakeHttpHandler();
        private readonly FakeTime time = new FakeTime();

        private TossInvestClient Client() => time.CreateClient(handler, o => o.AccountSeq = 7);

        private void AssertRejected<T>(Func<Task> call, string paramName) where T : ArgumentException
        {
            // The generated methods are not async: the check must throw before a Task exists.
            Exception? thrown = null;
            try
            {
                _ = call();
            }
            catch (Exception e)
            {
                thrown = e;
            }

            var ex = Assert.IsType<T>(thrown);
            Assert.Equal(paramName, ex.ParamName);
            Assert.Empty(handler.Requests);
        }

        [Theory]
        [InlineData(".")]
        [InlineData("..")]
        public void Data3_DotPathArgumentsAreRejectedBeforeSending(string segment)
        {
            using var client = Client();

            AssertRejected<ArgumentException>(() => client.Orders.GetOrderAsync(segment), "orderId");
            AssertRejected<ArgumentException>(() => client.Orders.CancelOrderAsync(segment), "orderId");
            AssertRejected<ArgumentException>(() => client.Orders.ModifyOrderAsync(segment, new OrderModifyRequest()), "orderId");
            AssertRejected<ArgumentException>(() => client.Market.GetSectorStocksAsync(segment, MarketCountry.Kr), "sectorId");
            AssertRejected<ArgumentException>(() => client.Market.GetStockWarningsAsync(segment), "symbol");
            AssertRejected<ArgumentException>(() => client.ConditionalOrders.CancelConditionalOrderAsync(segment), "conditionalOrderId");
            AssertRejected<ArgumentException>(
                () => client.Market.GetMarketIndicatorInvestorTradingAsync(new InvestorTradingMarket(segment), InvestorTradingInterval.OneDay), "symbol");
        }

        [Fact]
        public void Data4_NullRequiredStringThrowsArgumentNullExceptionWithTheMethodsParameterName()
        {
            using var client = Client();

            AssertRejected<ArgumentNullException>(() => client.Orders.GetOrderAsync(null!), "orderId");
            AssertRejected<ArgumentNullException>(() => client.Market.GetSectorAsync(null!, MarketCountry.Kr), "sectorId");
            AssertRejected<ArgumentNullException>(() => client.Market.GetOrderbookAsync(null!), "symbol");
            AssertRejected<ArgumentNullException>(() => client.Market.GetPricesAsync((string)null!), "symbols");
            AssertRejected<ArgumentNullException>(() => client.Orders.GetSellableQuantityAsync(null!), "symbol");
        }

        [Fact]
        public void Data4_EmptyRequiredStringIsRejectedBeforeSending()
        {
            using var client = Client();

            AssertRejected<ArgumentException>(() => client.Orders.GetOrderAsync(""), "orderId");
            AssertRejected<ArgumentException>(() => client.Orders.CancelOrderAsync(""), "orderId");
            AssertRejected<ArgumentException>(() => client.ConditionalOrders.CancelConditionalOrderAsync(""), "conditionalOrderId");
            AssertRejected<ArgumentException>(() => client.Market.GetOrderbookAsync(""), "symbol");
            AssertRejected<ArgumentException>(() => client.Market.GetPricesAsync(""), "symbols");
        }

        [Fact]
        public void Data4_DefaultEnumArgumentIsRejectedRequiredOrOptional()
        {
            using var client = Client();

            AssertRejected<ArgumentException>(() => client.Market.GetCandlesAsync("005930", default), "interval");
            AssertRejected<ArgumentException>(() => client.Orders.GetOrdersAsync(default), "status");
            AssertRejected<ArgumentException>(() => client.Market.GetExchangeRateAsync(default, Currency.Usd), "baseCurrency");
            AssertRejected<ArgumentException>(() => client.Market.GetExchangeRateAsync(Currency.Krw, default), "quoteCurrency");
            AssertRejected<ArgumentException>(() => client.Market.ListStocksAsync(StockMarket.Kospi, status: default(ListingStatus)), "status");
            AssertRejected<ArgumentException>(() => client.Market.GetMarketIndicatorInvestorTradingAsync(default, InvestorTradingInterval.OneDay), "symbol");
        }

        [Fact]
        public void Data4_ListArgumentWithADefaultElementIsRejected()
        {
            using var client = Client();

            AssertRejected<ArgumentException>(
                () => client.Account.GetTransactionsAsync(new[] { TransactionType.Buy, default, TransactionType.Sell }), "transactionTypes");
        }

        [Fact]
        public void Data4_NullRequestBodyIsRejected()
        {
            using var client = Client();

            AssertRejected<ArgumentNullException>(() => client.Orders.CreateOrderAsync(null!), "request");
            AssertRejected<ArgumentNullException>(() => client.Orders.ModifyOrderAsync("ord-1", null!), "request");
        }

        [Fact]
        public async Task Data4_OptionalArgumentsLeftNullAreStillOmitted()
        {
            handler.OnResult("/api/v1/stocks/all", "[]");
            handler.OnResult("/api/v1/transactions", "{\"transactions\":[],\"nextCursor\":null,\"hasNext\":false}");
            using var client = Client();

            await client.Market.ListStocksAsync(StockMarket.Kospi);
            await client.Account.GetTransactionsAsync(new[] { TransactionType.Buy, TransactionType.Sell });

            Assert.Equal("?market=KOSPI", Assert.Single(handler.To("/api/v1/stocks/all")).Uri.Query);
            Assert.Equal("?transactionTypes=BUY%2CSELL", Assert.Single(handler.To("/api/v1/transactions")).Uri.Query);
        }
    }
}
