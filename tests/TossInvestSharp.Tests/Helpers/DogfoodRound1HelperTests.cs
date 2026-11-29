using TossInvestSharp.Tests.Fakes;

namespace TossInvestSharp.Tests.Helpers
{
    public class DogfoodRound1HelperTests
    {
        private readonly FakeHttpHandler handler = new FakeHttpHandler();
        private readonly FakeTime time = new FakeTime();

        private TossInvestClient Client() => time.CreateClient(handler, o => o.AccountSeq = 7);

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData(" ")]
        public async Task Data4_GetPricesAndGetStocksRejectABlankSymbolBeforeAnyRequest(string? blank)
        {
            using var client = Client();
            var symbols = new[] { "005930", blank! };

            var prices = await Assert.ThrowsAsync<ArgumentException>(() => client.Market.GetPricesAsync(symbols));
            var stocks = await Assert.ThrowsAsync<ArgumentException>(() => client.Market.GetStocksAsync(symbols));

            Assert.Equal("symbols", prices.ParamName);
            Assert.Equal("symbols", stocks.ParamName);
            Assert.Empty(handler.Requests);
        }

        [Fact]
        public async Task Data4_GetPricesRejectsANullCollection()
        {
            using var client = Client();

            var ex = await Assert.ThrowsAsync<ArgumentNullException>(() => client.Market.GetPricesAsync((IEnumerable<string>)null!));

            Assert.Equal("symbols", ex.ParamName);
            Assert.Empty(handler.Requests);
        }

        [Fact]
        public async Task Data4_FindClosedOrderRejectsAnEmptyOrderId()
        {
            using var client = Client();

            var ex = await Assert.ThrowsAsync<ArgumentException>(() => client.Orders.FindClosedOrderAsync(""));

            Assert.Equal("orderId", ex.ParamName);
            Assert.Empty(handler.Requests);
        }
    }
}
