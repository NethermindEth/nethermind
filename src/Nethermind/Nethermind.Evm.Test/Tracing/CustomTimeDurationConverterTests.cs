// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Serialization.Json;
using NUnit.Framework;

namespace Nethermind.Evm.Test.Tracing;

[TestFixture]
public class CustomTimeDurationConverterTests
{
    private static readonly JsonSerializerOptions Options = new()
    {
        Converters = { new CustomTimeDurationConverter() },
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static TimeSpan? Deserialize(string json) =>
        JsonSerializer.Deserialize<TimeSpan?>(json, Options);

    private static string Serialize(TimeSpan? value) =>
        JsonSerializer.Serialize(value, Options);

    private static IEnumerable<TestCaseData> ValidGoDurationCases() =>
    [
        new TestCaseData("\"0\"", TimeSpan.Zero).SetName("zero"),
        new TestCaseData("\"-0\"", TimeSpan.Zero).SetName("negative_zero"),
        new TestCaseData("\"+0\"", TimeSpan.Zero).SetName("positive_zero"),
        new TestCaseData("\"0s\"", TimeSpan.Zero).SetName("zero_with_unit"),
        new TestCaseData("\"5s\"", TimeSpan.FromSeconds(5)).SetName("seconds"),
        new TestCaseData("\"100ms\"", TimeSpan.FromMilliseconds(100)).SetName("milliseconds"),
        new TestCaseData("\"500us\"", TimeSpan.FromMicroseconds(500)).SetName("microseconds_us"),
        new TestCaseData("\"500µs\"", TimeSpan.FromMicroseconds(500)).SetName("microseconds_micro_sign"),
        new TestCaseData("\"500μs\"", TimeSpan.FromMicroseconds(500)).SetName("microseconds_greek_mu"),
        new TestCaseData("\"200ns\"", TimeSpan.FromTicks(2)).SetName("nanoseconds"),
        new TestCaseData("\"2m30s\"", TimeSpan.FromSeconds(150)).SetName("minutes_and_seconds"),
        new TestCaseData("\"1h30m\"", TimeSpan.FromMinutes(90)).SetName("hours_and_minutes"),
        new TestCaseData("\"1h30m45s\"", new TimeSpan(1, 30, 45)).SetName("hours_minutes_seconds"),
        new TestCaseData("\"1.5s\"", TimeSpan.FromMilliseconds(1500)).SetName("fractional_seconds"),
        new TestCaseData("\"2.5ms\"", TimeSpan.FromTicks(25000)).SetName("fractional_milliseconds"),
        new TestCaseData("\"-5s\"", TimeSpan.FromSeconds(-5)).SetName("negative"),
        new TestCaseData("\"+5s\"", TimeSpan.FromSeconds(5)).SetName("positive_sign"),
        new TestCaseData("null", null).SetName("null"),
        new TestCaseData("\"1.s\"", TimeSpan.FromSeconds(1)).SetName("trailing_dot_no_fraction"),
        new TestCaseData("\".5s\"", TimeSpan.FromMilliseconds(500)).SetName("leading_dot_no_integer"),
        new TestCaseData("\"0.5h\"", TimeSpan.FromMinutes(30)).SetName("fractional_hour"),
        new TestCaseData("\"0.123456789s\"", TimeSpan.FromTicks(1234567)).SetName("nine_fractional_digits"),
        new TestCaseData("\"-1h30m\"", TimeSpan.FromMinutes(-90)).SetName("negative_multi_segment"),
        new TestCaseData("\"05s\"", TimeSpan.FromSeconds(5)).SetName("leading_zeros"),
        new TestCaseData("\"9223372036854775807ns\"", TimeSpan.FromTicks(92233720368547758)).SetName("max_nanoseconds"),
        new TestCaseData("\"-9223372036854775808ns\"", TimeSpan.FromTicks(-92233720368547758)).SetName("min_nanoseconds"),
        new TestCaseData("\"2562047.788015215501944444h\"", TimeSpan.FromTicks(92233720368547758)).SetName("fractional_hour_below_positive_cap"),
        new TestCaseData("\"-2562047.788015215502222222h\"", TimeSpan.FromTicks(-92233720368547758)).SetName("fractional_hour_at_negative_cap"),
        new TestCaseData("\"0.999999999999999999h\"", TimeSpan.FromHours(1)).SetName("fractional_hour_rounds_to_tick"),
        new TestCaseData("\"-0.999999999999999999h\"", TimeSpan.FromHours(-1)).SetName("negative_fractional_hour_rounds_to_tick"),
        new TestCaseData("\"2562047.7880152155022221450h\"", TimeSpan.FromTicks(92233720368547758)).SetName("nineteen_digit_fraction_below_positive_cap"),
        new TestCaseData("\"2562047.788015215502222145000000000h\"", TimeSpan.FromTicks(92233720368547758)).SetName("overflowing_fraction_retains_positive_cap"),
        new TestCaseData("\"2562047h47m16.854775807s\"", TimeSpan.FromTicks(92233720368547758)).SetName("mixed_segments_at_positive_cap"),
        new TestCaseData("\"-2562047h47m16.854775808s\"", TimeSpan.FromTicks(-92233720368547758)).SetName("mixed_segments_at_negative_cap"),
        new TestCaseData("\"0.0000000000277777778h\"", TimeSpan.FromTicks(1)).SetName("leading_zero_fraction_rounds_to_tick"),
        new TestCaseData("\"-0.0000000000277777778h\"", TimeSpan.FromTicks(-1)).SetName("negative_leading_zero_fraction_rounds_to_tick"),
        new TestCaseData("\"0.000000000027777777800000000000000000h\"", TimeSpan.FromTicks(1)).SetName("long_leading_zero_fraction_rounds_to_tick"),
        new TestCaseData("\"0.00000009999999999999999s\"", TimeSpan.FromTicks(1)).SetName("fraction_scale_matches_go_repeated_multiplication"),
        new TestCaseData("\"0.00000000000000000000000000000000000000000001h\"", TimeSpan.Zero).SetName("fraction_scale_beyond_ulong"),
        new TestCaseData("\"0.9223372036854775807h\"", TimeSpan.FromTicks(33204139332)).SetName("fraction_integer_below_cap"),
        new TestCaseData("\"0.9223372036854775808h\"", TimeSpan.FromTicks(33204139332)).SetName("fraction_integer_at_cap"),
        new TestCaseData("\"0.9223372036854775809h\"", TimeSpan.FromTicks(33204139332)).SetName("fraction_integer_above_cap"),
        new TestCaseData("\"0.922337203685477580899999999999h\"", TimeSpan.FromTicks(33204139332)).SetName("fraction_overflow_consumes_remaining_digits"),
        new TestCaseData("\"0.0000000000277777778h0.0000000000277777778h\"", TimeSpan.FromTicks(2)).SetName("mixed_fraction_segments_round_independently"),
    ];

    private static IEnumerable<TestCaseData> FractionalUnitCases()
    {
        (string Unit, long Ticks)[] units = [("ns", 0), ("us", 10), ("µs", 10), ("μs", 10),
            ("ms", 10_000), ("s", 10_000_000), ("m", 599_999_999), ("h", 36_000_000_000)];
        foreach ((string unit, long ticks) in units)
            foreach (int digits in new[] { 18, 19, 28 })
                if (unit != "h" || digits != 18) // rounds to exactly 1h, covered by fractional_hour_rounds_to_tick
                    yield return new TestCaseData($"\"0.{new string('9', digits)}{unit}\"", TimeSpan.FromTicks(ticks));
    }

    [TestCaseSource(nameof(ValidGoDurationCases))]
    [TestCaseSource(nameof(FractionalUnitCases))]
    public void read_go_duration_format_parses_correctly(string json, TimeSpan? expected) =>
        Assert.That(Deserialize(json), Is.EqualTo(expected));

    [TestCase("0.1s", 100)]
    [TestCase("1s", 1000)]
    [TestCase("10s", 10_000)]
    [TestCase("-1s", -1000)]
    public void read_ignores_current_culture_number_format(string text, int milliseconds)
    {
        CultureInfo culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.PositiveSign = "1";
        CultureInfo previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = culture;
        try
        {
            Assert.That(Deserialize($"\"{text}\""), Is.EqualTo(TimeSpan.FromMilliseconds(milliseconds)));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [TestCase("5s", 50_000_000L)]
    [TestCase("\\u0035s", 50_000_000L)]
    [TestCase("500µs", 5_000L)]
    [TestCase("500\\u03bcs", 5_000L)]
    [TestCase("bad", null)]
    public void read_segmented_duration_matches_contiguous_reader(string text, long? ticks)
    {
        byte[] json = Encoding.UTF8.GetBytes($"\"{text}\"");
        JsonSegment first = new(json.AsMemory(0, 3));
        JsonSegment last = new(json.AsMemory(3), first);
        Utf8JsonReader reader = new(new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length));
        Assert.That(reader.Read(), Is.True);

        ParsedTraceDuration parsed = CustomTimeDurationConverter.ReadDuration(ref reader);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed.Value?.Ticks, Is.EqualTo(ticks));
            Assert.That(parsed.RawText, Is.EqualTo(ticks is null ? text : null));
            Assert.That(parsed.Error is null, Is.EqualTo(ticks is not null));
        }
    }

    private sealed class JsonSegment : ReadOnlySequenceSegment<byte>
    {
        public JsonSegment(ReadOnlyMemory<byte> memory, JsonSegment? previous = null)
        {
            Memory = memory;
            if (previous is not null)
            {
                RunningIndex = previous.RunningIndex + previous.Memory.Length;
                previous.Next = this;
            }
        }
    }

    private static IEnumerable<TestCaseData> ValidCSharpTimeSpanCases() =>
    [
        new TestCaseData("\"5\"", TimeSpan.FromDays(5)).SetName("unitless_days"),
        new TestCaseData("\"00:00:05\"", TimeSpan.FromSeconds(5)).SetName("hh_mm_ss"),
        new TestCaseData("\"01:30:00\"", TimeSpan.FromMinutes(90)).SetName("hours_and_minutes"),
        new TestCaseData("\"00:00:00.100\"", TimeSpan.FromMilliseconds(100)).SetName("with_fractional_seconds"),
        new TestCaseData("\"1.02:03:04\"", new TimeSpan(1, 2, 3, 4)).SetName("days_hours_minutes_seconds"),
    ];

    [TestCaseSource(nameof(ValidCSharpTimeSpanCases))]
    public void read_csharp_timespan_format_parses_correctly(string json, TimeSpan? expected)
    {
        ParsedTraceDuration parsed = CustomTimeDurationConverter.Parse(JsonSerializer.Deserialize<string>(json)!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Deserialize(json), Is.EqualTo(expected));
            Assert.That(parsed.Value, Is.EqualTo(expected));
            Assert.That(parsed.Error, Is.Null);
            Assert.That(parsed.RawText, Is.Null);
        }
    }

    private static IEnumerable<TestCaseData> InvalidDurationCases() =>
    [
        new TestCaseData("\"abc\"").SetName("not_a_duration"),
        new TestCaseData("\"9223372036854775808ns\"").SetName("above_max_nanoseconds"),
        new TestCaseData("\"-9223372036854775809ns\"").SetName("below_min_nanoseconds"),
        new TestCaseData("\"2562047.788015215502222222h\"").SetName("fractional_hour_rounds_past_positive_cap"),
        new TestCaseData("\"2562047.788015215502222223h\"").SetName("fractional_hour_above_positive_cap"),
        new TestCaseData("\"-2562047.7880152155025h\"").SetName("fractional_hour_below_negative_cap"),
        new TestCaseData("\"2562047h47m16.854775808s\"").SetName("mixed_segments_above_positive_cap"),
        new TestCaseData("\"-2562047h47m16.854775809s\"").SetName("mixed_segments_below_negative_cap"),
        new TestCaseData("\"5x\"").SetName("unknown_unit"),
        new TestCaseData("\"\"").SetName("empty_string"),
        new TestCaseData("\"-\"").SetName("sign_only_minus"),
        new TestCaseData("\"+\"").SetName("sign_only_plus"),
        new TestCaseData("\"1.2.3s\"").SetName("double_fractional_separator"),
        new TestCaseData("\"5 s\"").SetName("whitespace_before_unit"),
        new TestCaseData("\"1ss\"").SetName("duplicated_unit_char"),
        new TestCaseData("\"9223372036854775808ns9223372036854775808ns\"").SetName("multi_segment_overflow_wraps_ulong"),
        new TestCaseData("\"" + new string('0', 200) + "s\"").SetName("input_exceeds_max_length"),
        new TestCaseData("123").SetName("non_string_token_number"),
        new TestCaseData("true").SetName("non_string_token_boolean"),
        new TestCaseData("{}").SetName("non_string_token_object"),
        new TestCaseData("[]").SetName("non_string_token_array"),
    ];

    [TestCaseSource(nameof(InvalidDurationCases))]
    public void read_invalid_duration_throws(string json)
    {
        Action act = () => Deserialize(json);
        Assert.That(act, Throws.TypeOf<JsonException>());
    }

    [TestCase("abc", "time: invalid duration \"abc\"")]
    [TestCase("1s5", "time: missing unit in duration \"1s5\"")]
    [TestCase("5x", "time: unknown unit \"x\" in duration \"5x\"")]
    [TestCase("1.2.3s", "time: missing unit in duration \"1.2.3s\"")]
    [TestCase("9223372036854775808ns", "time: invalid duration \"9223372036854775808ns\"")]
    [TestCase("1é", "time: unknown unit \"\\xc3\\xa9\" in duration \"1\\xc3\\xa9\"")]
    public void invalid_duration_reports_go_parse_error(string text, string expected)
    {
        ParsedTraceDuration parsed = CustomTimeDurationConverter.Parse(text);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed.Value, Is.Null);
            Assert.That(parsed.Error, Is.EqualTo(expected));
            Assert.That(parsed.RawText, Is.EqualTo(text));
        }
    }

    [Test]
    public void Trace_options_defer_duration_validation_and_preserve_record_clones([Values] bool withoutMetadata)
    {
        Utf8JsonReader reader = new("{\"timeout\":\"bad\",\"tracer\":\"callTracer\"}"u8);
        reader.Read();
        GethTraceOptions options = new GethTraceOptionsConverter().Read(ref reader, typeof(GethTraceOptions),
            withoutMetadata ? new JsonSerializerOptions(EthereumJsonSerializer.JsonOptions) { TypeInfoResolver = null } : EthereumJsonSerializer.JsonOptions);
        GethTraceOptions clone = options with { DisableStack = true };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clone.Tracer, Is.EqualTo("callTracer"));
            Assert.That(() => clone.ResolveTimeout(), Throws.TypeOf<TraceDurationFormatException>().With.Message.EqualTo("time: invalid duration \"bad\""));
            Assert.That((clone with { Timeout = TimeSpan.FromSeconds(1) }).ResolveTimeout(), Is.EqualTo(TimeSpan.FromSeconds(1)));
        }
    }

    [Test]
    public void read_oversized_multibyte_duration_reports_byte_limit()
    {
        string json = $"\"{new string('é', 33)}\"";

        JsonException exception = Assert.Throws<JsonException>(() => Deserialize(json))!;

        Assert.That(exception.Message, Does.Contain("64 bytes"));
    }

    private static IEnumerable<TestCaseData> WriteCases() =>
    [
        new TestCaseData((TimeSpan?)TimeSpan.Zero, "\"0s\"").SetName("zero"),
        new TestCaseData((TimeSpan?)TimeSpan.FromSeconds(5), "\"5s\"").SetName("whole_seconds"),
        new TestCaseData((TimeSpan?)TimeSpan.FromMilliseconds(100), "\"100ms\"").SetName("whole_milliseconds"),
        new TestCaseData((TimeSpan?)TimeSpan.FromMicroseconds(500), "\"500µs\"").SetName("whole_microseconds"),
        new TestCaseData((TimeSpan?)TimeSpan.FromTicks(2), "\"200ns\"").SetName("nanoseconds"),
        new TestCaseData((TimeSpan?)TimeSpan.FromMilliseconds(1500), "\"1.5s\"").SetName("fractional_seconds"),
        new TestCaseData((TimeSpan?)TimeSpan.FromMicroseconds(1500), "\"1.5ms\"").SetName("fractional_milliseconds"),
        new TestCaseData((TimeSpan?)TimeSpan.FromMinutes(90), "\"1h30m0s\"").SetName("hours_and_minutes"),
        new TestCaseData((TimeSpan?)new TimeSpan(1, 30, 45), "\"1h30m45s\"").SetName("hours_minutes_seconds"),
        new TestCaseData((TimeSpan?)TimeSpan.FromSeconds(-5), "\"-5s\"").SetName("negative"),
        new TestCaseData((TimeSpan?)null, "null").SetName("null"),
        new TestCaseData((TimeSpan?)TimeSpan.FromMilliseconds(-1500), "\"-1.5s\"").SetName("negative_fractional"),
        new TestCaseData((TimeSpan?)TimeSpan.FromMicroseconds(-500), "\"-500µs\"").SetName("negative_sub_second"),
        new TestCaseData((TimeSpan?)TimeSpan.FromTicks(1), "\"100ns\"").SetName("smallest_non_zero_tick"),
        new TestCaseData((TimeSpan?)TimeSpan.FromHours(1), "\"1h0m0s\"").SetName("exact_hour_boundary"),
        new TestCaseData((TimeSpan?)TimeSpan.FromSeconds(60), "\"1m0s\"").SetName("exact_minute_boundary"),
    ];

    [TestCaseSource(nameof(WriteCases))]
    public void write_serializes_as_go_duration_string(TimeSpan? value, string expected) =>
        Assert.That(Serialize(value), Is.EqualTo(expected));

    private static IEnumerable<TestCaseData> ExtremeWriteCases() =>
    [
        new TestCaseData(TimeSpan.MaxValue, "\"256204778h").SetName("timespan_max_value"),
        new TestCaseData(TimeSpan.MinValue, "\"-256204778h").SetName("timespan_min_value"),
        new TestCaseData(TimeSpan.FromDays(10000), "\"240000h").SetName("ten_thousand_days"),
        new TestCaseData(TimeSpan.FromDays(-10000), "\"-240000h").SetName("ten_thousand_days_negative"),
    ];

    [TestCaseSource(nameof(ExtremeWriteCases))]
    public void write_extreme_timespan_emits_correct_hour_prefix(TimeSpan value, string expectedPrefix)
    {
        string serialized = Serialize(value);
        Assert.That(serialized, Does.StartWith(expectedPrefix));
        Assert.That(serialized, Does.EndWith("s\""));
    }

    private static IEnumerable<TestCaseData> RoundTripCases() =>
    [
        new TestCaseData(TimeSpan.FromSeconds(5)).SetName("seconds"),
        new TestCaseData(TimeSpan.FromMilliseconds(100)).SetName("milliseconds"),
        new TestCaseData(TimeSpan.FromMicroseconds(500)).SetName("microseconds"),
        new TestCaseData(TimeSpan.FromTicks(2)).SetName("nanoseconds"),
        new TestCaseData(TimeSpan.FromMilliseconds(1500)).SetName("fractional_seconds"),
        new TestCaseData(new TimeSpan(1, 30, 45)).SetName("hours_minutes_seconds"),
        new TestCaseData(TimeSpan.Zero).SetName("zero"),
        new TestCaseData(TimeSpan.FromSeconds(-5)).SetName("negative"),
        new TestCaseData(TimeSpan.FromMicroseconds(1500)).SetName("microseconds_cross_unit"),
        new TestCaseData(TimeSpan.FromHours(24)).SetName("full_day"),
        new TestCaseData(TimeSpan.FromDays(100)).SetName("hundred_days"),
        new TestCaseData(TimeSpan.FromDays(-100)).SetName("hundred_days_negative"),
    ];

    [TestCaseSource(nameof(RoundTripCases))]
    public void round_trip_serialize_then_deserialize_returns_original(TimeSpan value)
    {
        string json = Serialize(value);
        Assert.That(Deserialize(json), Is.EqualTo(value));
    }
}
