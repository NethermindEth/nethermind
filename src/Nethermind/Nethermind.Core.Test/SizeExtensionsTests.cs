// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Extensions;
using NUnit.Framework;

namespace Nethermind.Core.Test;

[TestFixture]
public class SizeExtensionsTests
{
    // Int64.MaxValue / 1_000_000_000: the largest long whose GB product still fits in a long.
    private const long MaxGbLong = 9_223_372_036L;

    [TestCase(0L, 0L)]
    [TestCase(1L, 1_000_000_000L)]
    [TestCase(1000L, 1_000_000_000_000L)]
    [TestCase(MaxGbLong, 9_223_372_036_000_000_000L)]
    public void GB_long_multiplies_exactly(long input, long expected) => Assert.That(input.GB, Is.EqualTo(expected));

    // GB multiplies unchecked. One past the boundary wraps negative; callers must range-check first.
    [Test]
    public void GB_long_wraps_past_boundary() => Assert.That((MaxGbLong + 1).GB, Is.EqualTo(-9_223_372_036_709_551_616L));

    // An int input cannot overflow: it widens to long before the multiply.
    [TestCase(0, 0L)]
    [TestCase(1000, 1_000_000_000_000L)]
    [TestCase(int.MaxValue, 2_147_483_647_000_000_000L)]
    public void GB_int_multiplies_exactly(int input, long expected) => Assert.That(input.GB, Is.EqualTo(expected));

    // SizeToString computes in integer/decimal arithmetic so that this assembly contributes no
    // FPU instructions to the zkEVM guest. These pin the rendering, which is what the previous
    // double implementation produced - in particular that a rounded-away fraction prints no
    // trailing zero (1025 -> "1KiB", not "1.0KiB").
    [TestCase(0L, "0B")]
    [TestCase(1L, "1B")]
    [TestCase(1023L, "1023B")]
    [TestCase(1024L, "1KiB")]
    [TestCase(1025L, "1KiB")]
    [TestCase(1536L, "1.5KiB")]
    [TestCase(2048L, "2KiB")]
    [TestCase(1048576L, "1MiB")]
    [TestCase(1048577L, "1MiB")]
    [TestCase(1073741824L, "1GiB")]
    [TestCase(1610612736L, "1.5GiB")]
    [TestCase(-1025L, "-1KiB")]
    [TestCase(-1536L, "-1.5KiB")]
    [TestCase(long.MinValue, "-8388608TiB")]
    public void SizeToString_binary(long testCase, string expected) =>
        Assert.That(testCase.SizeToString(), Is.EqualTo(expected));

    [TestCase(0L, "0B")]
    [TestCase(999L, "999B")]
    [TestCase(1000L, "1KB")]
    [TestCase(1001L, "1KB")]
    [TestCase(1500L, "1.5KB")]
    [TestCase(1000000L, "1MB")]
    [TestCase(long.MinValue, "-9223372TB")]
    public void SizeToString_si(long testCase, string expected) =>
        Assert.That(testCase.SizeToString(useSi: true), Is.EqualTo(expected));

    [TestCase(1536L, 0, "2KiB")]
    [TestCase(1536L, 1, "1.5KiB")]
    [TestCase(1590L, 2, "1.55KiB")]
    [TestCase(1590L, 3, "1.553KiB")]
    public void SizeToString_precision(long testCase, int precision, string expected) =>
        Assert.That(testCase.SizeToString(precision: precision), Is.EqualTo(expected));

    [Test]
    public void SizeToString_addSpace() =>
        Assert.That(1536L.SizeToString(addSpace: true), Is.EqualTo("1.5 KiB"));

    // The largest suffix saturates rather than indexing past the array.
    [Test]
    public void SizeToString_saturates_at_largest_unit() =>
        Assert.That((1024L * 1024 * 1024 * 1024 * 512).SizeToString(), Is.EqualTo("512TiB"));
}
