using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace TossInvestSharp.Internal
{
    internal static class TossJson
    {
        /// <summary>The one options instance for every request and response body.</summary>
        internal static JsonSerializerOptions Options { get; } = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new DecimalConverter(), new DateTimeOffsetConverter(), new DateConverter() },
        };
    }

    /// <summary>
    /// The API sends every decimal as a JSON string. A JSON number is accepted too. An empty or non-numeric string is an
    /// error, never 0 (an empty quantity must not read as "0 shares held"). Written as a string without trailing zeros or an
    /// exponent, because KR prices must be integers.
    /// </summary>
    internal sealed class DecimalConverter : JsonConverter<decimal>
    {
        private const NumberStyles Style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;

        public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Number)
            {
                if (reader.TryGetDecimal(out var number))
                    return number;
                throw new JsonException("The JSON number does not fit System.Decimal.");
            }
            if (reader.TokenType != JsonTokenType.String)
                throw new JsonException($"Expected a decimal string, got {reader.TokenType}.");
            var text = reader.GetString();
            if (decimal.TryParse(text, Style, CultureInfo.InvariantCulture, out var value))
                return value;
            // double.TryParse also accepts "NaN" and "Infinity", which are not numbers that are merely too large.
            throw new JsonException(double.TryParse(text, Style, CultureInfo.InvariantCulture, out _) && !text!.Any(char.IsLetter)
                ? $"'{text}' does not fit System.Decimal."
                : $"'{text}' is not a decimal.");
        }

        public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options) =>
            writer.WriteStringValue(Format(value));

        internal static string Format(decimal value)
        {
            var text = value.ToString(CultureInfo.InvariantCulture);
            if (text.IndexOf('.') >= 0)
                text = text.TrimEnd('0').TrimEnd('.');
            return text == "-0" ? "0" : text;
        }
    }

    /// <summary>
    /// Port of the source's <c>parseTossTime</c>: a value ending in <c>Z</c> or an offset (<c>+09:00</c> or <c>+0900</c>) is
    /// read as is; a value without one is Korea time (+09:00). Written as ISO 8601 with the offset.
    /// </summary>
    internal sealed class DateTimeOffsetConverter : JsonConverter<DateTimeOffset>
    {
        private static readonly TimeSpan KoreaOffset = TimeSpan.FromHours(9);

        private static readonly Regex Pattern = new Regex(
            @"^(\d{4})-(\d{2})-(\d{2})[T ](\d{2}):(\d{2})(?::(\d{2})(?:\.(\d{1,7})\d*)?)?(Z|[+-]\d{2}:?\d{2})?$",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String)
                throw new JsonException($"Expected a date-time string, got {reader.TokenType}.");
            var text = reader.GetString()!;
            return TryParse(text, out var value) ? value : throw new JsonException($"'{text}' is not a date-time.");
        }

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture));

        internal static bool TryParse(string text, out DateTimeOffset value)
        {
            value = default;
            var match = Pattern.Match(text.Trim());
            if (!match.Success)
                return false;
            int Part(int group) => match.Groups[group].Success ? int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture) : 0;
            var fraction = match.Groups[7].Success ? long.Parse(match.Groups[7].Value.PadRight(7, '0'), CultureInfo.InvariantCulture) : 0;
            var offset = KoreaOffset;
            if (match.Groups[8].Success)
            {
                var zone = match.Groups[8].Value.Replace(":", "");
                offset = zone.Equals("Z", StringComparison.OrdinalIgnoreCase)
                    ? TimeSpan.Zero
                    : new TimeSpan(int.Parse(zone.Substring(1, 2), CultureInfo.InvariantCulture), int.Parse(zone.Substring(3, 2), CultureInfo.InvariantCulture), 0);
                if (zone[0] == '-')
                    offset = -offset;
            }
            try
            {
                value = new DateTimeOffset(Part(1), Part(2), Part(3), Part(4), Part(5), Part(6), offset).AddTicks(fraction);
                return true;
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }
        }
    }

    /// <summary>The spec's <c>format: date</c> (netstandard2.0 has no <c>DateOnly</c>): <c>yyyy-MM-dd</c>.</summary>
    internal sealed class DateConverter : JsonConverter<DateTime>
    {
        private const string Format = "yyyy-MM-dd";

        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String
                && DateTime.TryParseExact(reader.GetString(), Format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
                return value;
            throw new JsonException("Expected a yyyy-MM-dd date string.");
        }

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString(Format, CultureInfo.InvariantCulture));
    }
}
