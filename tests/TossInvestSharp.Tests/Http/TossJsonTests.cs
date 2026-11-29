using System.Text.Json;
using System.Text.Json.Serialization;
using TossInvestSharp.Internal;

namespace TossInvestSharp.Tests.Http
{
    public class TossJsonTests
    {
        private static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, TossJson.Options)!;

        private static string Write<T>(T value) => JsonSerializer.Serialize(value, TossJson.Options);

        [Theory]
        [InlineData("\"72000\"", "72000")]
        [InlineData("\"412.37\"", "412.37")]
        [InlineData("\"-3.5\"", "-3.5")]
        [InlineData("12.5", "12.5")]
        public void Reads_decimals_from_strings_and_numbers(string json, string expected) =>
            Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), Read<decimal>(json));

        [Theory]
        [InlineData("\"\"")]
        [InlineData("\"  \"")]
        [InlineData("\"abc\"")]
        [InlineData("\"1e3\"")]
        [InlineData("true")]
        public void Rejects_empty_and_non_numeric_decimal_strings(string json) =>
            Assert.Throws<JsonException>(() => Read<decimal>(json));

        [Theory]
        [InlineData("71500.00", "\"71500\"")]
        [InlineData("0.10", "\"0.1\"")]
        [InlineData("-0.0", "\"0\"")]
        [InlineData("1234567.891", "\"1234567.891\"")]
        public void Writes_decimals_as_strings_without_trailing_zeros(string value, string expected) =>
            Assert.Equal(expected, Write(decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture)));

        [Fact]
        public void Nullable_decimals_and_nulls()
        {
            Assert.Null(Read<Sample>("{\"price\":null}").Price);
            Assert.Equal(5m, Read<Sample>("{\"price\":\"5\"}").Price);
            Assert.Equal("{}", Write(new Sample()));
        }

        [Theory]
        [InlineData("2026-10-21T11:20:48", "2026-10-21T11:20:48+09:00")]
        [InlineData("2026-10-21 11:20:48.123", "2026-10-21T11:20:48.123+09:00")]
        [InlineData("2026-10-21T09:00", "2026-10-21T09:00:00+09:00")]
        public void A_time_without_an_offset_is_Korea_time(string input, string expected) =>
            AssertInstant(expected, Read<DateTimeOffset>($"\"{input}\""));

        [Theory]
        [InlineData("2026-10-21T02:20:48Z", "2026-10-21T11:20:48+09:00")]
        [InlineData("2026-10-21T11:20:48+09:00", "2026-10-21T02:20:48Z")]
        [InlineData("2026-10-21T11:20:48+0900", "2026-10-21T02:20:48Z")]
        public void A_time_with_an_offset_is_read_as_is(string input, string expected) =>
            AssertInstant(expected, Read<DateTimeOffset>($"\"{input}\""));

        [Fact]
        public void A_Korea_time_after_midnight_crosses_the_UTC_date() =>
            AssertInstant("2026-10-21T20:00:00Z", Read<DateTimeOffset>("\"2026-10-22T05:00:00\""));

        [Fact]
        public void Keeps_the_offset_and_writes_ISO_8601()
        {
            Assert.Equal(TimeSpan.FromHours(9), Read<DateTimeOffset>("\"2026-10-21T11:20:48\"").Offset);
            Assert.Equal("2026-10-21T11:20:48+09:00", WrittenString(new DateTimeOffset(2026, 10, 21, 11, 20, 48, TimeSpan.FromHours(9))));
            Assert.Equal("2026-10-21T02:20:48.5+00:00", WrittenString(new DateTimeOffset(2026, 10, 21, 2, 20, 48, 500, TimeSpan.Zero)));
        }

        [Theory]
        [InlineData("\"2026-10-21\"")]
        [InlineData("\"yesterday\"")]
        [InlineData("1700000000")]
        public void Rejects_values_that_are_not_date_times(string json) =>
            Assert.Throws<JsonException>(() => Read<DateTimeOffset>(json));

        [Fact]
        public void Reads_and_writes_dates_as_yyyy_MM_dd()
        {
            Assert.Equal(new DateTime(2026, 11, 29), Read<DateTime>("\"2026-11-29\""));
            Assert.Equal("\"2026-11-29\"", Write(new DateTime(2026, 11, 29, 13, 0, 0)));
            Assert.Throws<JsonException>(() => Read<DateTime>("\"2026-11-29T00:00:00\""));
            Assert.Throws<JsonException>(() => Read<DateTime>("\"\""));
        }

        // The default encoder writes '+' as +; compare the decoded string.
        private static string WrittenString(DateTimeOffset value) => JsonSerializer.Deserialize<string>(Write(value))!;

        private static void AssertInstant(string expected, DateTimeOffset actual) =>
            Assert.Equal(DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), actual);

        private sealed class Sample
        {
            [JsonPropertyName("price")]
            public decimal? Price { get; set; }
        }
    }
}
