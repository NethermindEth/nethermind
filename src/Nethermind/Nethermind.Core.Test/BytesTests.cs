// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Arm = System.Runtime.Intrinsics.Arm;
using x64 = System.Runtime.Intrinsics.X86;
using Nethermind.Core.Extensions;
using Nethermind.Int256;
using NUnit.Framework;

namespace Nethermind.Core.Test
{
    [TestFixture]
    public partial class BytesTests
    {
        [OneTimeSetUp]
        public void Check_instruction_set_expectations() => VectorIsaExpectations.AssertPinnedInstructionSet();

        private static string CreateHexString(int byteLength)
        {
            char[] chars = new char[byteLength * 2];
            for (int i = 0; i < byteLength; i++)
            {
                HexConverter.ToCharsBuffer((byte)i, chars, i * 2);
            }

            return new string(chars);
        }

        [TestCase("0x", "0x", 0)]
        [TestCase(null, null, 0)]
        [TestCase(null, "0x", -1)]
        [TestCase("0x", null, 1)]
        [TestCase("0x01", "0x01", 0)]
        [TestCase("0x01", "0x0102", -1)]
        [TestCase("0x0102", "0x01", 1)]
        public void Compares_bytes_properly(string? hexString1, string? hexString2, int expectedResult)
        {
            IComparer<byte[]> comparer = Bytes.Comparer;
            byte[]? x = hexString1 is null ? null : Bytes.FromHexString(hexString1);
            byte[]? y = hexString2 is null ? null : Bytes.FromHexString(hexString2);
            Assert.That(comparer.Compare(x, y), Is.EqualTo(expectedResult));
        }

        [TestCase("0x1", 1)]
        [TestCase("0x01", 1)]
        [TestCase("1", 1)]
        [TestCase("01", 1)]
        [TestCase("0x123", 1)]
        [TestCase("0x0123", 1)]
        [TestCase("123", 1)]
        [TestCase("0123", 1)]
        [TestCase("", 0)]
        public void FromHexString(string hexString, byte expectedResult)
        {
            byte[] bytes = Bytes.FromHexString(hexString);
            if (hexString == "")
                Assert.That(expectedResult, Is.EqualTo(bytes.Length), "Bytes array should be empty but is not");
            else
                Assert.That(expectedResult, Is.EqualTo(bytes[0]), "new");
        }

        [TestCase("1234", 2, new byte[] { 0x12, 0x34 })]
        [TestCase("0x1234", 2, new byte[] { 0x12, 0x34 })]
        [TestCase("1234", 4, new byte[] { 0x00, 0x00, 0x12, 0x34 })]
        [TestCase("123", 2, new byte[] { 0x01, 0x23 })]
        public void FromHexString_with_length_returns_requested_length(string hexString, int length, byte[] expected)
        {
            byte[] bytes = Bytes.FromHexString(hexString, length);

            Assert.That(bytes, Is.EqualTo(expected));
        }

        [Test]
        public void FromHexString_with_length_zero_pads_large_prefix()
        {
            byte[] bytes = Bytes.FromHexString("1234", 512);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(bytes, Has.Length.EqualTo(512));
                Assert.That(bytes[..510], Is.All.Zero);
                Assert.That(bytes[^2..], Is.EqualTo(new byte[] { 0x12, 0x34 }));
            }
        }

        [TestCase("", true)]
        [TestCase("0123456789abcdefABCDEF", true)]
        [TestCase("0123456789abcdefABCDEF0123456789abcdef", true)]
        [TestCase("0123456789abcdefg", false)]
        [TestCase("0123456789abcdef\u0100", false)]
        public void TryCopyHexToUtf8_validates_and_copies_hex_chars(string hex, bool expected)
        {
            byte[] utf8 = new byte[hex.Length];

            bool actual = HexConverter.TryCopyHexToUtf8(hex, utf8);

            Assert.That(actual, Is.EqualTo(expected));
            if (expected)
            {
                for (int i = 0; i < hex.Length; i++)
                {
                    Assert.That(utf8[i], Is.EqualTo((byte)hex[i]));
                }
            }
        }

        [Test]
        public void FromHexString_large_even_length_matches_expected_bytes([Values(32, 64, 128)] int byteLength)
        {
            string hex = CreateHexString(byteLength);

            byte[] bytes = Bytes.FromHexString(hex);

            Assert.That(bytes.Length, Is.EqualTo(byteLength));
            for (int i = 0; i < bytes.Length; i++)
            {
                Assert.That(bytes[i], Is.EqualTo((byte)i));
            }
        }

        [TestCase(null)]
        public void FromHexStringThrows(string? hexString) => Assert.That(() => Bytes.FromHexString(hexString!), Throws.TypeOf<ArgumentNullException>());

        [TestCase("0x07", "0x7", true, true)]
        [TestCase("0x07", "7", false, true)]
        [TestCase("0x07", "0x07", true, false)]
        [TestCase("0x07", "07", false, false)]
        [TestCase("0x77", "0x77", true, true)]
        [TestCase("0x77", "77", false, true)]
        [TestCase("0x77", "0x77", true, false)]
        [TestCase("0x77", "77", false, false)]
        [TestCase("0x0007", "0x7", true, true)]
        [TestCase("0x0007", "7", false, true)]
        [TestCase("0x0007", "0x0007", true, false)]
        [TestCase("0x0007", "0007", false, false)]
        [TestCase("0x0077", "0x77", true, true)]
        [TestCase("0x0077", "77", false, true)]
        [TestCase("0x0077", "0x0077", true, false)]
        [TestCase("0x0077", "0077", false, false)]
        [TestCase("0x0f", "0xF", true, true)]
        [TestCase("0x0F", "F", false, true)]
        [TestCase("0xFf", "0xFf", true, true)]
        [TestCase("0xff", "Ff", false, true)]
        [TestCase("0xfff", "0xFFF", true, true)]
        [TestCase("0xFFF", "FFF", false, true)]
        [TestCase("0xf7f", "0xf7F", true, true)]
        [TestCase("0xf7F", "f7F", false, true)]
        [TestCase("0xffffffaf9f", "0xfFFffFaF9F", true, true)]
        [TestCase("0xfFFffFaF9F", "fFFffFaF9F", false, true)]
        [TestCase("0xcfffffaff9f", "0xcFfFFFafF9F", true, true)]
        [TestCase("0xcFfFFFafF9F", "cFfFFFafF9F", false, true)]
        public void ToHexString(string input, string expectedResult, bool with0x, bool noLeadingZeros)
        {
            byte[] bytes = Bytes.FromHexString(input);
            if (!noLeadingZeros)
            {
                Assert.That(Bytes.ByteArrayToHexViaLookup32Safe(bytes, with0x), Is.EqualTo(expectedResult.ToLower()));
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(bytes.ToHexString(with0x, noLeadingZeros), Is.EqualTo(expectedResult.ToLower()));
                Assert.That(bytes.AsSpan().ToHexString(with0x, noLeadingZeros, withEip55Checksum: false), Is.EqualTo(expectedResult.ToLower()));
                Assert.That(new ReadOnlySpan<byte>(bytes).ToHexString(with0x, noLeadingZeros), Is.EqualTo(expectedResult.ToLower()));

                Assert.That(bytes.ToHexString(with0x, noLeadingZeros, withEip55Checksum: true), Is.EqualTo(expectedResult));
                Assert.That(bytes.AsSpan().ToHexString(with0x, noLeadingZeros, withEip55Checksum: true), Is.EqualTo(bytes.ToHexString(with0x, noLeadingZeros, withEip55Checksum: true)));
            }
        }

        [TestCase("0x", "0x", true)]
        [TestCase(null, null, true)]
        //        [TestCase(null, "0x", false)]
        //        [TestCase("0x", null, false)]
        [TestCase("0x01", "0x01", true)]
        [TestCase("0x01", "0x0102", false)]
        [TestCase("0x0102", "0x01", false)]
        public void Compares_bytes_equality_properly(string? hexString1, string? hexString2, bool expectedResult)
        {
            // interestingly, sequence equals that we have been using for some time returns 0x is null, null == 0x
            IEqualityComparer<byte[]> comparer = Bytes.EqualityComparer;
            byte[]? x = hexString1 is null ? null : Bytes.FromHexString(hexString1);
            byte[]? y = hexString2 is null ? null : Bytes.FromHexString(hexString2);
            Assert.That(comparer.Equals(x, y), Is.EqualTo(expectedResult));
        }

        [Test]
        public void Hex_lookup_holds_both_lowercase_digits_of_every_byte([Range(0, 255)] int value)
        {
            string hex = value.ToString("x2");
            Assert.That(Bytes.Lookup32[value], Is.EqualTo(hex[0] + ((uint)hex[1] << 16)));
        }

        [Test]
        public void Stream_hex_works()
        {
            byte[] bytes = new byte[] { 15, 16, 255 };
            StreamWriter? sw = null;
            StreamReader? sr = null;

            try
            {
                using MemoryStream ms = new();
                sw = new StreamWriter(ms);
                sr = new StreamReader(ms);

                bytes.StreamHex(sw);
                sw.Flush();

                ms.Position = 0;

                string result = sr.ReadToEnd();
                Assert.That(result, Is.EqualTo("0f10ff"));
            }
            finally
            {
                sw?.Dispose();
                sr?.Dispose();
            }
        }

        [Test]
        public void Reversal()
        {
            if (System.Runtime.Intrinsics.X86.Avx2.IsSupported)
            {
                byte[] bytes = Bytes.FromHexString("0x000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f");
                byte[] before = (byte[])bytes.Clone();
                Assert.That(bytes.Length, Is.EqualTo(32));

                Bytes.Avx2Reverse256InPlace(bytes);
                for (int i = 0; i < 32; i++)
                {
                    Assert.That(bytes[32 - 1 - i], Is.EqualTo(before[i]));
                }

                TestContext.Out.WriteLine(before.ToHexString());
                TestContext.Out.WriteLine(bytes.ToHexString());
            }
        }

        [TestCase("0x00000000", 0U)]
        [TestCase("0x00000001", 1U)]
        [TestCase("0x00000100", 256U)]
        [TestCase("0x00010000", 256U * 256U)]
        [TestCase("0x01000000", 256U * 256U * 256U)]
        [TestCase("0x01", 1U)]
        [TestCase("0x0100", 256U)]
        [TestCase("0x010000", 256U * 256U)]
        [TestCase("0xffffffff", 4294967295U)]
        [TestCase("0x0000000000000000000000000000000000000000000000000000000000001000", 4096U)]
        public void ToUInt32(string hexString, uint expectedResult)
        {
            byte[] bytes = Bytes.FromHexString(hexString);
            Assert.That(bytes.AsSpan().ReadEthUInt32(), Is.EqualTo(expectedResult));
        }

        [TestCase("0x00000000", 0)]
        [TestCase("0x00000001", 1)]
        [TestCase("0x00000100", 256)]
        [TestCase("0x00010000", 256 * 256)]
        [TestCase("0x01000000", 256 * 256 * 256)]
        [TestCase("0x01", 1)]
        [TestCase("0x0100", 256)]
        [TestCase("0x010000", 256 * 256)]
        [TestCase("0xffffffff", -1)]
        [TestCase("0x0000000000000000000000000000000000000000000000000000000000001000", 4096)]
        public void ToInt32(string hexString, int expectedResult)
        {
            byte[] bytes = Bytes.FromHexString(hexString);
            Assert.That(bytes.AsSpan().ReadEthInt32(), Is.EqualTo(expectedResult));
        }

        [TestCase("0x00000000", 0U)]
        [TestCase("0x00000001", 1U)]
        [TestCase("0x00000100", 256U)]
        [TestCase("0x00010000", 256U * 256U)]
        [TestCase("0x01000000", 256U * 256U * 256U)]
        [TestCase("0x01", 1U)]
        [TestCase("0x0100", 256U)]
        [TestCase("0x010000", 256U * 256U)]
        [TestCase("0xffffffff", 4294967295U)]
        [TestCase("0x0000000000000000000000000000000000000000000000000000000010000000", 268435456U)]
        public void ToUInt64(string hexString, uint expectedResult)
        {
            byte[] bytes = Bytes.FromHexString(hexString);
            Assert.That(bytes.AsSpan().ReadEthUInt32(), Is.EqualTo(expectedResult));
        }

        [TestCase("0x0000000000000000", 0UL)]
        [TestCase("0x0000000000000001", 1UL)]
        [TestCase("0x0000000000000100", 256UL)]
        [TestCase("0x0000000000010000", 256UL * 256UL)]
        [TestCase("0x0000000001000000", 256UL * 256UL * 256UL)]
        [TestCase("0x0000000100000000", 256UL * 256UL * 256UL * 256UL)]
        [TestCase("0x0000010000000000", 256UL * 256UL * 256UL * 256UL * 256UL)]
        [TestCase("0x0001000000000000", 256UL * 256UL * 256UL * 256UL * 256UL * 256UL)]
        [TestCase("0x0100000000000000", 256UL * 256UL * 256UL * 256UL * 256UL * 256UL * 256UL)]
        [TestCase("0x01", 1UL)]
        [TestCase("0x0100", 256UL)]
        [TestCase("0x010000", 256UL * 256UL)]
        [TestCase("0x01000000", 256UL * 256UL * 256UL)]
        [TestCase("0x0100000000", 256UL * 256UL * 256UL * 256UL)]
        [TestCase("0x010000000000", 256UL * 256UL * 256UL * 256UL * 256UL)]
        [TestCase("0x01000000000000", 256UL * 256UL * 256UL * 256UL * 256UL * 256UL)]
        [TestCase("0xffffffffffffffff", 18446744073709551615UL)]
        [TestCase("0x0000000000000000000000000000000000000000000000000000000010000000", 268435456UL)]
        public void ToInt64(string hexString, ulong expectedResult)
        {
            byte[] bytes = Bytes.FromHexString(hexString);
            Assert.That(bytes.AsSpan().ReadEthUInt64(), Is.EqualTo(expectedResult));
        }

        [TestCase(0, 0)]
        [TestCase(1, 1)]
        [TestCase(2, 2)]
        [TestCase(4, 3)]
        [TestCase(8, 4)]
        [TestCase(16, 5)]
        [TestCase(32, 6)]
        [TestCase(64, 7)]
        [TestCase(128, 8)]
        [TestCase(255, 8)]
        [TestCase(79, 7)]
        public void Can_get_highest_bit_set(byte value, int expectedResult) => Assert.That(value.GetHighestSetBitIndex(), Is.EqualTo(expectedResult));

        [TestCase(255, 0, true)]
        [TestCase(255, 1, true)]
        [TestCase(255, 2, true)]
        [TestCase(255, 3, true)]
        [TestCase(255, 4, true)]
        [TestCase(255, 5, true)]
        [TestCase(255, 6, true)]
        [TestCase(255, 7, true)]
        [TestCase(0, 0, false)]
        [TestCase(0, 1, false)]
        [TestCase(0, 2, false)]
        [TestCase(0, 3, false)]
        [TestCase(0, 4, false)]
        [TestCase(0, 5, false)]
        [TestCase(0, 6, false)]
        [TestCase(0, 7, false)]
        public void Get_bit_works(byte value, int position, bool expectedResult) => Assert.That(value.GetBit(position), Is.EqualTo(expectedResult));

        [TestCase("0x", 0)]
        [TestCase("0x1000", 1)]
        [TestCase("0x100000", 2)]
        [TestCase("0x10000000", 3)]
        [TestCase("0x1000000000", 4)]
        [TestCase("0x100000000000", 5)]
        [TestCase("0x10000000000000", 6)]
        [TestCase("0x1000000000000000", 7)]
        [TestCase("0x100000000000000000", 8)]
        [TestCase("0x0000", 2)]
        [TestCase("0x000100", 1)]
        public void Trailing_zeros_count_works(string hex, int expectedResult) => Assert.That(Bytes.FromHexString(hex).TrailingZerosCount(), Is.EqualTo(expectedResult));

        [TestCase("0x", 0, "0")]
        [TestCase("0x1000", 2, "4096")]
        [TestCase("0x0000", 2, "0")]
        [TestCase("0x000100", 3, "256")]
        [TestCase("0x000100", 32, "256")]
        public void To_signed_big_int(string hex, int length, string expectedResult) => Assert.That(Bytes.FromHexString(hex).ToSignedBigInteger(length), Is.EqualTo(BigInteger.Parse(expectedResult)));

        [TestCase("0x0123456789abcdef0123456789abcdef", "0xefcdab8967452301efcdab8967452301")]
        [TestCase(
            "0x0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            "0xefcdab8967452301efcdab8967452301efcdab8967452301efcdab8967452301")]
        public void Can_change_endianness(string hex, string expectedResult)
        {
            byte[] bytes = Bytes.FromHexString(hex);
            Bytes.ChangeEndianness8(bytes);
            Assert.That(bytes.ToHexString(true), Is.EqualTo(expectedResult));
        }

        [TestCase("0x0001020304050607080910111213141516171819202122232425262728293031")]
        public void Can_create_bit_array_from_bytes(string hex) => _ = Bytes.FromHexString(hex).AsSpan().ToBigEndianBitArray256();

        [TestCase("0x0001020304050607080910111213141516171819202122232425262728293031", "0x3130292827262524232221201918171615141312111009080706050403020100")]
        public void Can_create_bit_array_from_bytes(string hex, string expectedResult)
        {
            byte[] input = Bytes.FromHexString(hex);
            Bytes.ReverseInPlace(input);
            Assert.That(Bytes.FromHexString(expectedResult), Is.EqualTo(input));
        }

        [TestCase]
        public void Can_roundtrip_utf8_hex_conversion()
        {
            for (int i = 0; i < 2048; i++)
            {
                byte[] input = new byte[i];
                byte[] hex = new byte[i * 2];
                TestContext.CurrentContext.Random.NextBytes(input);

                Bytes.OutputBytesToByteHex(input, hex, extraNibble: false);

                byte[] output = Bytes.FromUtf8HexString(hex);

                Assert.That(output, Is.EqualTo(input));
            }
        }

        [Test]
        public void Invalid_utf8_hex_conversion_fails([Values(1, 2, 4, 8, 16, 32, 64, 128, 256, 512)] int length)
        {
            byte[] input = new byte[length];
            byte[] hex = new byte[length * 2];
            TestContext.CurrentContext.Random.NextBytes(input);

            Bytes.OutputBytesToByteHex(input, hex, extraNibble: false);

            for (int i = 0; i < hex.Length; i++)
            {
                byte b = hex[i];

                hex[i] = (byte)' ';
                Assert.Throws<FormatException>(() => Bytes.FromUtf8HexString(hex));

                hex[i] = b;
                byte[] output = Bytes.FromUtf8HexString(hex);
                Assert.That(output, Is.EqualTo(input));
            }
        }

        // 0-99 reaches every block size and overlapping tail; the rest run the block loops at both parities.
        private static IEnumerable<int> HexLengths => Enumerable.Range(0, 100).Concat([127, 128, 129, 255, 256, 257, 1000, 1001]);

        [Test]
        public void OutputBytesToByteHex_matches_reference([ValueSource(nameof(HexLengths))] int length, [Values] bool extraNibble)
        {
            if (length == 0 && extraNibble) return;
            byte[] input = new byte[length];
            // Adjacent bytes, and bytes 16 apart, differ in both nibbles.
            for (int i = 0; i < length; i++) input[i] = (byte)(i * 37 + (i >> 4) + length);
            string expected = Convert.ToHexStringLower(input)[(extraNibble ? 1 : 0)..];
            byte[] hex = new byte[expected.Length];

            Bytes.OutputBytesToByteHex(input, hex, extraNibble);

            Assert.That(System.Text.Encoding.ASCII.GetString(hex), Is.EqualTo(expected));
        }

        [Test]
        public void ToHexString_and_HexConverter_match_reference(
            [ValueSource(nameof(HexLengths))] int length,
            [Values] bool withZeroX,
            [Values] bool skipLeadingZeros)
        {
            byte[] input = new byte[length];
            for (int i = 0; i < length; i++) input[i] = (byte)(i * 37 + (i >> 4) + length);
            if (skipLeadingZeros && length > 0) input[0] = (byte)(length % 3 == 0 ? 0x00 : 0x0a);

            string lower = string.Concat(input.Select(static b => b.ToString("x2")));
            string upper = lower.ToUpperInvariant();
            string expected = lower;
            if (skipLeadingZeros)
            {
                expected = expected.TrimStart('0');
                if (expected.Length == 0) expected = "0";
            }

            string expectedArray = withZeroX ? $"0x{expected}" : expected;
            string expectedSpan = length == 0 ? string.Empty : expectedArray;

            char[] encodedLower = new char[length * 2];
            char[] encodedUpper = new char[length * 2];
            HexConverter.EncodeToUtf16(input, encodedLower, HexConverter.Casing.Lower);
            HexConverter.EncodeToUtf16(input, encodedUpper, HexConverter.Casing.Upper);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(input.ToHexString(withZeroX, skipLeadingZeros), Is.EqualTo(expectedArray));
                Assert.That(input.AsSpan().ToHexString(withZeroX, skipLeadingZeros, withEip55Checksum: false), Is.EqualTo(expectedSpan));
                Assert.That(new string(encodedLower), Is.EqualTo(lower));
                Assert.That(new string(encodedUpper), Is.EqualTo(upper));
                Assert.That(HexConverter.ToString(input, HexConverter.Casing.Lower), Is.EqualTo(lower));
                Assert.That(HexConverter.ToString(input, HexConverter.Casing.Upper), Is.EqualTo(upper));
            }
        }

        [Test]
        public void FromUtf8HexString_matches_reference([ValueSource(nameof(HexLengths))] int hexLength)
        {
            const string digits = "0123456789abcdefABCDEF";
            byte[] hex = new byte[hexLength];
            for (int i = 0; i < hexLength; i++) hex[i] = (byte)digits[(i * 7 + hexLength) % digits.Length];
            string text = System.Text.Encoding.ASCII.GetString(hex);

            byte[] actual = Bytes.FromUtf8HexString(hex);

            Assert.That(actual, Is.EqualTo(Convert.FromHexString(hexLength % 2 == 0 ? text : "0" + text)));
        }

        // Validity is merged across lanes, halves and tail blocks, so every position must be able to fail the call:
        // 'g', bit 7 set, just below '0', ':' just above '9', and 0x70 (an index past the 64-entry table).
        [Test]
        public void FromUtf8HexString_rejects_a_bad_byte_at_every_position([ValueSource(nameof(HexLengths))] int hexLength)
        {
            byte[] hex = new byte[hexLength];
            hex.AsSpan().Fill((byte)'a');
            for (int position = 0; position < hexLength; position++)
            {
                foreach (byte bad in new byte[] { (byte)'g', 0x80, (byte)'/', (byte)':', 0x70 })
                {
                    hex[position] = bad;
                    Assert.Throws<FormatException>(() => Bytes.FromUtf8HexString(hex), $"byte 0x{bad:x2} at {position}");
                }
                hex[position] = (byte)'a';
            }
        }

        [Test]
        public void FromUtf8HexString_rejects_every_non_hex_byte([ValueSource(nameof(HexLengths))] int hexLength)
        {
            if (hexLength == 0) return;
            byte[] hex = new byte[hexLength];
            hex.AsSpan().Fill((byte)'a');
            foreach (int position in new[] { 0, hexLength / 2, hexLength - 1 })
            {
                for (int value = 0; value < 256; value++)
                {
                    if (Uri.IsHexDigit((char)value)) continue;
                    hex[position] = (byte)value;
                    Assert.Throws<FormatException>(() => Bytes.FromUtf8HexString(hex), $"byte 0x{value:x2} at {position}");
                }
                hex[position] = (byte)'a';
            }
        }

        [TestCase("0x", 0L)]
        [TestCase("0x00", 0L)]
        [TestCase("0x0000", 0L)]
        [TestCase("0x0000000000000000", 0L)]
        [TestCase("0x000000000000000000", 0L)] // >8 but all prefix zeros -> still 0
        [TestCase("0x01", 1L)]
        [TestCase("0x7f", 127L)]
        [TestCase("0x80", 128L)]
        [TestCase("0xff", 255L)]
        // Leading zeros (any length)
        [TestCase("0x0001", 1L)]
        [TestCase("0x0000000000000001", 1L)]
        [TestCase("0x00000000000000000000000000000001", 1L)]
        // 2-7 bytes (never overflow long)
        [TestCase("0x0100", 256L)]
        [TestCase("0x7fff", 32767L)]
        [TestCase("0x8000", 32768L)]
        [TestCase("0xffffff", 16777215L)]
        [TestCase("0x01000000", 16777216L)]
        [TestCase("0x7fffffffffff", 140737488355327L)] // 6 bytes
        [TestCase("0xffffffffffffff", 72057594037927935L)] // 7 bytes
        // Exactly 8 bytes - valid only if top bit is 0
        [TestCase("0x0000000000000000", 0L)]
        [TestCase("0x0000000000000001", 1L)]
        [TestCase("0x00000000ffffffff", 4294967295L)]
        [TestCase("0x7fffffffffffffff", long.MaxValue)] // boundary
        // >8 bytes with zero-prefix then 8-byte tail
        [TestCase("0x00000000000000007fffffffffffffff", long.MaxValue)]
        [TestCase("0x000000000000000000000000000000007fffffffffffffff", long.MaxValue)]
        [TestCase("0x0000000000000000000000000000000000000000000000000000000000000001", 1L)]
        public void ToPositiveLong_Success(string hex, long expected)
        {
            byte[] bytes = Bytes.FromHexString(hex);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(bytes.ToPositiveLong(), Is.EqualTo(expected));
                Assert.That(bytes.AsSpan().ToPositiveLong(), Is.EqualTo(expected));
                Assert.That(new ReadOnlySpan<byte>(bytes).ToPositiveLong(), Is.EqualTo(expected));
            }
        }

        [TestCase("0x8000000000000000")] // 8 bytes, top bit set (== 2^63)
        [TestCase("0xffffffffffffffff")] // 8 bytes, top bit set
        [TestCase("0x010000000000000000")] // 9 bytes, prefix non-zero (>= 2^64)
        [TestCase("0x00000000000000008000000000000000")] // >8, prefix zeros but tail top bit set
        [TestCase("0x0000000000000000ffffffffffffffff")] // >8, prefix zeros but tail top bit set
        [TestCase("0x000000000000000000000000000000008000000000000000")] // lots of leading zeros then overflow tail
        public void ToPositiveLong_Overflow(string hex)
        {
            byte[] bytes = Bytes.FromHexString(hex);

            Assert.Throws<OverflowException>(() => bytes.ToPositiveLong());
            Assert.Throws<OverflowException>(() => bytes.AsSpan().ToPositiveLong());
            Assert.Throws<OverflowException>(() => new ReadOnlySpan<byte>(bytes).ToPositiveLong());
        }

        // "Prefix non-zero but tail small" should still overflow (value has >64 bits)
        [TestCase("0x010000000000000001")] // prefix 0x01 then tail 1 - still huge
        [TestCase("0x0001ffffffffffffffff")] // prefix contains non-zero (0x01) before last 8 bytes
        [TestCase("0x00ff0000000000000001")] // prefix has 0xff, tail 1
        public void ToPositiveLong_PrefixNonZero_Overflow(string hex)
        {
            byte[] bytes = Bytes.FromHexString(hex);

            Assert.Throws<OverflowException>(() => bytes.ToPositiveLong());
        }

        // Some sanity checks for equivalence with BigInteger path on random-ish patterns.
        // (Not "exhaustive", but good at catching endian mistakes.)
        [TestCase("0x0123456789abcdef", 0x0123456789abcdefL)]
        [TestCase("0x000123456789abcdef", 0x0123456789abcdefL)]
        [TestCase("0x00000000000000000123456789abcdef", 0x0123456789abcdefL)]
        [TestCase("0x000000000000000000000000000000000000000000000000000123456789abcdef", 0x0123456789abcdefL)]
        public void ToPositiveLong_EndiannessAndLeadingZeros(string hex, long expected)
        {
            byte[] bytes = Bytes.FromHexString(hex);
            Assert.That(bytes.ToPositiveLong(), Is.EqualTo(expected));
        }

        public static IEnumerable<TestCaseData> BitwiseTests
        {
            get
            {
                byte[] GenerateRandom(int length)
                {
                    byte[] bytes = new byte[length];
                    TestContext.CurrentContext.Random.NextBytes(bytes);
                    return bytes;
                }

                TestCaseData GenerateTest(int length) => new(GenerateRandom(length), GenerateRandom(length));

                yield return GenerateTest(0);
                yield return GenerateTest(1);
                yield return GenerateTest(8 - 1);
                yield return GenerateTest(8);
                yield return GenerateTest(8 + 1);
                yield return GenerateTest(Vector128<byte>.Count - 1);
                yield return GenerateTest(Vector128<byte>.Count);
                yield return GenerateTest(Vector128<byte>.Count + 1);
                yield return GenerateTest(Vector256<byte>.Count - 1);
                yield return GenerateTest(Vector256<byte>.Count);
                yield return GenerateTest(Vector256<byte>.Count + 1);
                yield return GenerateTest(Vector256<byte>.Count + Vector128<byte>.Count - 1);
                yield return GenerateTest(Vector256<byte>.Count + Vector128<byte>.Count);
                yield return GenerateTest(Vector256<byte>.Count + Vector128<byte>.Count + 1);
                yield return GenerateTest(Vector512<byte>.Count - 1);
                yield return GenerateTest(Vector512<byte>.Count);
                yield return GenerateTest(Vector512<byte>.Count + 1);
                yield return GenerateTest(Vector512<byte>.Count + Vector256<byte>.Count - 1);
                yield return GenerateTest(Vector512<byte>.Count + Vector256<byte>.Count);
                yield return GenerateTest(Vector512<byte>.Count + Vector256<byte>.Count + 1);
                yield return GenerateTest(Vector512<byte>.Count + Vector256<byte>.Count + Vector128<byte>.Count - 1);
                yield return GenerateTest(Vector512<byte>.Count + Vector256<byte>.Count + Vector128<byte>.Count);
                yield return GenerateTest(Vector512<byte>.Count + Vector256<byte>.Count + Vector128<byte>.Count + 1);
                yield return GenerateTest(Vector512<byte>.Count * 2 - 1);
                yield return GenerateTest(Vector512<byte>.Count * 2);
                yield return GenerateTest(Vector512<byte>.Count * 2 + 1);
                yield return GenerateTest(Vector512<byte>.Count * 3 - 1);
                yield return GenerateTest(Vector512<byte>.Count * 3);
                yield return GenerateTest(Vector512<byte>.Count * 3 + 1);
            }
        }

        private static TestCaseData GenerateTestResult(TestCaseData test, Func<byte, byte, byte> calc)
        {
            byte[]? thisArray = test.Arguments[0] as byte[];
            byte[]? valueArray = test.Arguments[1] as byte[];
            byte[]? resultArray = [.. thisArray!.Zip(valueArray!, calc)];
            return new TestCaseData(thisArray, valueArray, resultArray);
        }

        public static IEnumerable OrTests
        {
            get
            {
                foreach (TestCaseData test in BitwiseTests)
                {
                    yield return GenerateTestResult(test, static (b1, b2) => (byte)(b1 | b2));
                }
            }
        }

        public static IEnumerable XorTests
        {
            get
            {
                foreach (TestCaseData test in BitwiseTests)
                {
                    yield return GenerateTestResult(test, static (b1, b2) => (byte)(b1 ^ b2));
                }
            }
        }

        [TestCaseSource(nameof(OrTests))]
        public void Or(byte[] first, byte[] second, byte[] expected)
        {
            first.AsSpan().Or(second);
            Assert.That(first, Is.EqualTo(expected));
        }

        // Hosts take a SIMD branch of Or for spans of 16 bytes or more, so the four-word loop runs only here.
        [TestCaseSource(nameof(OrTests))]
        public void OrScalar(byte[] first, byte[] second, byte[] expected)
        {
            Bytes.OrScalar(first, second);
            Assert.That(first, Is.EqualTo(expected));
        }

        [TestCaseSource(nameof(XorTests))]
        public void Xor(byte[] first, byte[] second, byte[] expected)
        {
            first.AsSpan().Xor(second);
            Assert.That(first, Is.EqualTo(expected));
        }

        [Test]
        public void NullableComparison() => Assert.That(Bytes.NullableEqualityComparer.Equals(null, null), Is.True);

        [Test]
        public void FastHash_EmptyInput_ReturnsZero()
        {
            ReadOnlySpan<byte> empty = ReadOnlySpan<byte>.Empty;
            Assert.That(empty.FastHash(), Is.EqualTo(0));
        }

        [Test]
        public void FastHash_SameInput_ReturnsSameHash()
        {
            byte[] input = new byte[100];
            TestContext.CurrentContext.Random.NextBytes(input);

            int hash1 = ((ReadOnlySpan<byte>)input).FastHash();
            int hash2 = ((ReadOnlySpan<byte>)input).FastHash();

            Assert.That(hash1, Is.EqualTo(hash2));
        }

        [Test]
        public void FastHash_DifferentInput_ReturnsDifferentHash()
        {
            byte[] input1 = new byte[100];
            byte[] input2 = new byte[100];
            TestContext.CurrentContext.Random.NextBytes(input1);
            Array.Copy(input1, input2, input1.Length);
            input2[50] ^= 0xFF; // Flip bits at position 50

            int hash1 = ((ReadOnlySpan<byte>)input1).FastHash();
            int hash2 = ((ReadOnlySpan<byte>)input2).FastHash();

            Assert.That(hash1, Is.Not.EqualTo(hash2));
        }

        // Test cases for the fold-back bug fix: remaining in [49-63] after 64-byte initial load
        // For len=113 to 127, remaining = len-64 = 49 to 63, which requires the last64 fold-back
        [TestCase(113)] // remaining=49, boundary case for last64
        [TestCase(120)] // remaining=56, middle of the gap range
        [TestCase(127)] // remaining=63, upper boundary
        [TestCase(65)]  // remaining=1, lower boundary for >64 path
        [TestCase(80)]  // remaining=16
        [TestCase(96)]  // remaining=32
        [TestCase(112)] // remaining=48, boundary where last64 is NOT needed
        public void FastHash_AllBytesAreHashed_FoldBackCoverage(int length)
        {
            byte[] input = new byte[length];
            TestContext.CurrentContext.Random.NextBytes(input);

            int originalHash = ((ReadOnlySpan<byte>)input).FastHash();

            // Verify that changing any byte changes the hash
            // This catches the gap bug where bytes[64-71] weren't being hashed
            for (int i = 0; i < length; i++)
            {
                byte[] modified = (byte[])input.Clone();
                modified[i] ^= 0xFF;

                int modifiedHash = ((ReadOnlySpan<byte>)modified).FastHash();
                Assert.That(modifiedHash, Is.Not.EqualTo(originalHash), $"Changing byte at index {i} should change the hash for length {length}");
            }
        }

        // Specifically test the gap range that was buggy: bytes[64-71] for len=120
        [Test]
        public void FastHash_GapBytesAreHashed_Len120()
        {
            byte[] input = new byte[120];
            TestContext.CurrentContext.Random.NextBytes(input);

            int originalHash = ((ReadOnlySpan<byte>)input).FastHash();

            // The bug was that bytes[64-71] weren't hashed for len=120
            // Test each byte in the gap
            for (int i = 64; i < 72; i++)
            {
                byte[] modified = (byte[])input.Clone();
                modified[i] ^= 0xFF;

                int modifiedHash = ((ReadOnlySpan<byte>)modified).FastHash();
                Assert.That(modifiedHash, Is.Not.EqualTo(originalHash), $"Changing byte at index {i} (in gap range) should change the hash");
            }
        }

        // Test medium-large case (33-64 bytes) with overlap to verify it works
        [TestCase(50)] // Tests overlap in medium-large path
        public void FastHash_MediumLarge_AllBytesContribute(int length)
        {
            byte[] input = new byte[length];
            TestContext.CurrentContext.Random.NextBytes(input);

            int originalHash = ((ReadOnlySpan<byte>)input).FastHash();

            // Test ALL bytes to verify overlap handling works
            for (int i = 0; i < length; i++)
            {
                byte[] modified = (byte[])input.Clone();
                modified[i] ^= 0xFF;

                int modifiedHash = ((ReadOnlySpan<byte>)modified).FastHash();
                Assert.That(modifiedHash, Is.Not.EqualTo(originalHash), $"Changing byte at index {i} should change the hash for length {length}");
            }
        }

        private static readonly int[] FastHashLengths = [1, 4, 5, 7, 8, 15, 16, 31, 32, 33, 64, 128, 256, 500];

        [TestCaseSource(nameof(FastHashLengths))]
        public void FastHash_VariousLengths_AllBytesContribute(int length)
        {
            byte[] input = new byte[length];
            TestContext.CurrentContext.Random.NextBytes(input);

            int originalHash = ((ReadOnlySpan<byte>)input).FastHash();

            // Test first, middle, and last bytes to ensure all contribute
            int[] indicesToTest = [0, length / 2, length - 1];
            foreach (int i in indicesToTest)
            {
                byte[] modified = (byte[])input.Clone();
                modified[i] ^= 0xFF;

                int modifiedHash = ((ReadOnlySpan<byte>)modified).FastHash();
                Assert.That(modifiedHash, Is.Not.EqualTo(originalHash), $"Changing byte at index {i} should change the hash for length {length}");
            }
        }

        [Test]
        public void FastHash_FoldsFourLanesBeforeTheTail([Values(65, 128, 151)] int length)
        {
            Require(AesIsSupported, "AES path");
            byte[] input = new byte[length];
            for (int i = 0; i < length; i++) input[i] = (byte)i;
            Vector128<byte> seed = Vector128.Create(1234u).AsByte();

            Vector128<byte> Mix(Vector128<byte> state, int offset)
            {
                Vector128<byte> block = MemoryMarshal.Read<Vector128<byte>>(input.AsSpan(offset));
                return AesRound(AesRound(state ^ block) ^ seed) ^ seed;
            }

            int end = length / 64 * 64;
            Vector128<byte> Lane(int index)
            {
                Vector128<byte> state = seed;
                for (int offset = index * 16; offset < end; offset += 64) state = Mix(state, offset);
                return state;
            }

            Vector128<byte> left = AesRound(Lane(0)) ^ Lane(1);
            Vector128<byte> right = AesRound(Lane(2)) ^ Lane(3);
            Vector128<byte> folded = AesRound(AesRound(left) ^ right) ^ seed;
            for (int offset = end; offset < length; offset += 16) folded = Mix(folded, Math.Min(offset, length - 16));

            Vector128<ulong> result = (AesRound(folded) ^ SpanExtensions.ComputeAesFinalSeed()).AsUInt64();
            int expected = (int)SpanExtensions.MumFold(result.GetElement(0), result.GetElement(1));
            Assert.That(FastHashAes(input, 1234u), Is.EqualTo(expected));
        }

        [Test]
        public void Address_and_slot_use_distinct_round_keys()
        {
            Require(AesIsSupported, "AES path");
            byte[] input = new byte[52];
            for (int i = 0; i < input.Length; i++) input[i] = (byte)(i + 1);
            Vector128<byte> seed = SpanExtensions.ComputeAesPairSeed();
            Vector128<byte> final = SpanExtensions.ComputeAesFinalSeed();
            Vector128<byte> second = final ^ Vector128.Create(0x9E3779B97F4A7C15UL, 0xBF58476D1CE4E5B9UL).AsByte();
            Vector128<byte> third = seed ^ Vector128.Create(0x94D049BB133111EBUL, 0x2545F4914F6CDD1DUL).AsByte();
            Vector128<byte> fourth = final ^ Vector128.Create(0xD6E8FEB86659FD93UL, 0xA0761D6478BD642FUL).AsByte();
            Vector128<byte> fifth = seed ^ Vector128.Create(0xE7037ED1A0B428DBUL, 0x8EBC6AF09C88C6E3UL).AsByte();

            Vector128<byte> state = seed ^ MemoryMarshal.Read<Vector128<byte>>(input);
            state = AesRound(AesRound(state) ^ seed) ^ seed;
            state ^= Vector128.CreateScalar(MemoryMarshal.Read<uint>(input.AsSpan(16))).AsByte();
            state = AesRound(AesRound(state) ^ second) ^ second;
            state ^= MemoryMarshal.Read<Vector128<byte>>(input.AsSpan(20));
            state = AesRound(AesRound(state) ^ third) ^ third;
            state ^= MemoryMarshal.Read<Vector128<byte>>(input.AsSpan(36));
            Vector128<ulong> result = (AesRound(AesRound(state) ^ fourth) ^ fifth).AsUInt64();
            long expected = SpanExtensions.MumFold(result.GetElement(0), result.GetElement(1));
            Assert.That(SpanExtensions.FastHash64ForAddressAndSlot(ref input[0], ref input[20]), Is.EqualTo(expected));
        }

        [Test]
        public void FastHash_MixesEachBlockTwiceBeforeAddingMoreInput([Values(32, 48, 64)] int length)
        {
            Require(AesIsSupported, "AES path");
            byte[] input = new byte[length];
            for (int i = 0; i < length; i++) input[i] = (byte)i;

            Vector128<byte> seed = Vector128.Create(1234u).AsByte();
            Vector128<byte> state = seed;
            for (int offset = 0; offset < length; offset += 16)
            {
                state ^= MemoryMarshal.Read<Vector128<byte>>(input.AsSpan(offset));
                state = AesRound(state) ^ seed;
                state = AesRound(state) ^ seed;
            }

            Vector128<ulong> result = (AesRound(state) ^ SpanExtensions.ComputeAesFinalSeed()).AsUInt64();
            int expected = (int)SpanExtensions.MumFold(result.GetElement(0), result.GetElement(1));
            Assert.That(FastHashAes(input, 1234u), Is.EqualTo(expected));
        }

        [TestCaseSource(nameof(FastHashSeedCases))]
        public void FastHash_SeedAffectsOutput(int length, uint seed1, uint seed2)
        {
            Require(AesIsSupported, "AES path");

            byte[] input = new byte[length];
            for (int i = 0; i < length; i++)
                input[i] = (byte)(i * 0x17 + 0x42);

            Assert.That(FastHashAes(input, seed1), Is.Not.EqualTo(FastHashAes(input, seed2)), $"seeds {seed1} vs {seed2} for {length} bytes");
        }

        private static IEnumerable<TestCaseData> FastHashSeedCases()
        {
            foreach (int length in new int[] { 1, 8, 16, 20, 32, 33, 64, 65, 71, 79, 80, 128 })
                yield return new TestCaseData(length, 1000u, 2000u);

            yield return new TestCaseData(16, 0u, 1u);
            yield return new TestCaseData(16, 0u, uint.MaxValue);
        }

        private static int FastHashAes(byte[] input, uint seed)
        {
            ref byte start = ref MemoryMarshal.GetArrayDataReference(input);
            Vector128<byte> aesSeed = Vector128.Create(seed).AsByte();
            if (input.Length >= 16)
                return SpanExtensions.FastHashAes(ref start, input.Length, aesSeed);

            Vector128<byte> finalSeed = SpanExtensions.ComputeAesFinalSeed();
            return SpanExtensions.FastHashAesShort(ref start, input.Length, aesSeed, finalSeed);
        }

        /// <remarks>
        /// Covers the widths that have their own paths, not just a pair that shares one. 20 against 32
        /// is the case that matters: both are dominant key widths with dedicated handling, and a
        /// shorter key's tail read is the zero-extension of the longer one's, so a mixer whose
        /// constants do not vary with width maps the two forms to the same value.
        /// </remarks>
        [TestCase(8, 9)]
        [TestCase(20, 21)]
        [TestCase(20, 32)]
        [TestCase(31, 32)]
        [TestCase(32, 33)]
        [TestCase(32, 64)]
        [TestCase(64, 65)]
        public void FastHash_ShortPaddingIncludesLength(int length, int paddedLength)
        {
            byte[] input = new byte[length];
            for (int i = 0; i < length; i++)
            {
                input[i] = (byte)(i + 1);
            }

            byte[] padded = new byte[paddedLength];
            input.CopyTo(padded, 0);

            Assert.That(input.FastHash(), Is.Not.EqualTo(padded.FastHash()),
                $"{length} bytes and the same bytes zero-padded to {paddedLength}");
        }

        private const int HashDistributionSampleCount = 4096;
        private static readonly uint[] HashSeeds = [0u, 1u, 0xDEADBEEFu];
        private static bool AesIsSupported => x64.Aes.IsSupported || Arm.Aes.IsSupported;

        [Test]
        public void ComputeAesSeed_LengthAffectsSeed()
            => Assert.That(SpanExtensions.ComputeAesSeed(32), Is.Not.EqualTo(SpanExtensions.ComputeAesSeed(33)));

        [TestCase(32, 0, 4)]
        [TestCase(48, 20, 36)]
        [TestCase(64, 20, 36)]
        [TestCase(192, 68, 132)]
        [TestCase(208, 68, 132)]
        public void FastHashAes_StructuredWordsAreDistributed(int length, int offsetA, int offsetB)
        {
            Require(AesIsSupported, "AES path");

            byte[] input = new byte[length];
            AssertIntHashesAreDistributedForSeeds((value, seed) =>
            {
                BinaryPrimitives.WriteInt32LittleEndian(input.AsSpan(offsetA), value);
                BinaryPrimitives.WriteInt32LittleEndian(input.AsSpan(offsetB), value);
                return SpanExtensions.FastHashAes(
                    ref MemoryMarshal.GetArrayDataReference(input), length, Vector128.Create(seed).AsByte());
            }, $"{length}-byte structured inputs");
        }

        [Test]
        public void FastHashAes_StructuredFirstRoundInputsAreDistributed()
        {
            Require(AesIsSupported, "AES path");

            byte[] input = new byte[32];
            Vector128<byte> zeroRound = AesRound(Vector128<byte>.Zero);
            AssertIntHashesAreDistributed(value =>
            {
                BinaryPrimitives.WriteInt32LittleEndian(input.AsSpan(4), value);
                Vector128<byte> first = MemoryMarshal.Read<Vector128<byte>>(input);
                Vector128<byte> paired = zeroRound ^ AesRound(first);
                MemoryMarshal.Write(input.AsSpan(16), in paired);
                return SpanExtensions.FastHash(input);
            }, "counterbalanced first-round inputs");
        }

        [Test]
        public void StorageCell_GetHashCode_StructuredSlotsAreDistributed()
        {
            Require(AesIsSupported, "AES path");

            byte[] slotBytes = new byte[32];
            AssertIntHashesAreDistributed(value =>
            {
                Vector128<byte> second = Vector128.Create((uint)value, 0u, 0u, 0u).AsByte();
                Vector128<byte> first = AesRound(second);
                MemoryMarshal.Write(slotBytes, in first);
                MemoryMarshal.Write(slotBytes.AsSpan(16), in second);

                StorageCell cell = new(Address.Zero, new UInt256(slotBytes, isBigEndian: false));
                return cell.GetHashCode();
            }, "structured storage slots");
        }

        [Test]
        public void StorageCell_PairedAddressAndSlotHashesAreDistributed()
        {
            Require(AesIsSupported, "AES path");

            const uint lengthSeedDifference = Address.Size ^ 32;
            byte[] addressBytes = new byte[Address.Size];
            byte[] slotBytes = new byte[32];
            int[] intHashes = new int[HashDistributionSampleCount];
            long[] hashes = new long[HashDistributionSampleCount];
            int equalComponentHashes = 0;
            int inconsistentHashWidths = 0;

            for (int value = 0; value < HashDistributionSampleCount; value++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(addressBytes, value);
                for (int offset = 0; offset < 16; offset += sizeof(uint))
                {
                    uint word = BinaryPrimitives.ReadUInt32LittleEndian(addressBytes.AsSpan(offset)) ^ lengthSeedDifference;
                    BinaryPrimitives.WriteUInt32LittleEndian(slotBytes.AsSpan(offset), word);
                }
                addressBytes.AsSpan(16, sizeof(uint)).CopyTo(slotBytes.AsSpan(16));

                Address address = new(addressBytes);
                long indexHash = SpanExtensions.FastHash64For32Bytes(ref MemoryMarshal.GetArrayDataReference(slotBytes));
                equalComponentHashes += indexHash == address.GetHashCode64() ? 1 : 0;

                StorageCell cell = new(address, new UInt256(slotBytes, isBigEndian: false));
                intHashes[value] = cell.GetHashCode();
                hashes[value] = cell.GetHashCode64();
                ulong hash = (ulong)hashes[value];
                inconsistentHashWidths += intHashes[value] != (int)(hash ^ (hash >> 32)) ? 1 : 0;
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(equalComponentHashes, Is.LessThan(4), "fixed-size component hashes");
                Assert.That(inconsistentHashWidths, Is.Zero, "32-bit hashes");
                AssertIntHashesAreDistributed(value => intHashes[value], "paired storage cells");
                AssertHash64WindowsAreDistributed(hashes, "paired storage cells");
            }
        }

        [TestCase(0, TestName = "StorageCell_VaryingOnlyTheAddressHeadIsDistributed")]
        [TestCase(1, TestName = "StorageCell_VaryingOnlyTheLowSlotBytesIsDistributed")]
        [TestCase(2, TestName = "StorageCell_VaryingOnlyTheHighSlotBytesIsDistributed")]
        [TestCase(3, TestName = "StorageCell_VaryingOnlyTheAddressTailIsDistributed")]
        public void StorageCell_EveryPartOfTheKeyReachesTheHash(int varying)
        {
            // One chain hashes the address and both halves of the slot, so a part that never reached the mixer
            // would still leave the paired test above passing. Holding everything else fixed is what catches that.
            byte[] addressBytes = new byte[Address.Size];
            byte[] slotBytes = new byte[32];
            long[] hashes = new long[HashDistributionSampleCount];

            for (int value = 0; value < HashDistributionSampleCount; value++)
            {
                Span<byte> target = varying switch
                {
                    0 => addressBytes.AsSpan(0, sizeof(int)),
                    1 => slotBytes.AsSpan(0, sizeof(int)),
                    2 => slotBytes.AsSpan(24, sizeof(int)),
                    // The address tail is read separately from the head, so only this case catches it being dropped.
                    _ => addressBytes.AsSpan(16, sizeof(int))
                };
                BinaryPrimitives.WriteInt32LittleEndian(target, value);
                StorageCell cell = new(new Address(addressBytes), new UInt256(slotBytes, isBigEndian: false));
                hashes[value] = cell.GetHashCode64();
            }

            string context = varying switch
            {
                0 => "address heads over one slot",
                1 => "low slot bytes under one address",
                2 => "high slot bytes under one address",
                _ => "address tails over one slot"
            };
            using (Assert.EnterMultipleScope())
            {
                AssertIntHashesAreDistributed(value => (int)hashes[value], context);
                AssertHash64WindowsAreDistributed(hashes, context);
            }
        }

        [Test]
        public void MumFold_EqualInputsAreDistributed()
            => AssertIntHashesAreDistributed(
                value => (int)SpanExtensions.MumFold((uint)value, (uint)value),
                "equal input words");

        private static Vector128<byte> AesRound(Vector128<byte> state)
            => x64.Aes.IsSupported
                ? x64.Aes.Encrypt(state, Vector128<byte>.Zero)
                : Arm.Aes.MixColumns(Arm.Aes.Encrypt(state, Vector128<byte>.Zero));

        [Test]
        public void FastHashAes_StructuredTailInputsAreDistributed()
        {
            Require(AesIsSupported, "AES path");

            byte[] input0 = new byte[72];
            byte[] input1 = new byte[72];
            BinaryPrimitives.WriteUInt64LittleEndian(input1.AsSpan(64), SolveCrcInput(0));

            Assert.That(input0.FastHash(), Is.Not.EqualTo(input1.FastHash()));
        }

        [Test]
        public void FastHashAes_Twin16ByteHalvesAreDistributed()
        {
            Require(AesIsSupported, "AES path");

            byte[] input = new byte[32];
            AssertIntHashesAreDistributedForSeeds((value, seed) =>
            {
                BinaryPrimitives.WriteInt32LittleEndian(input.AsSpan(4), value);
                BinaryPrimitives.WriteInt32LittleEndian(input.AsSpan(20), value);
                return SpanExtensions.FastHashAes(
                    ref MemoryMarshal.GetArrayDataReference(input), input.Length, Vector128.Create(seed).AsByte());
            }, "twin-half inputs");
        }

        // Exercise mirrored values across both pairs of the 4-lane AES fold.
        [Test]
        public void FastHash_PairedSiblingBlocksAreDistributed()
        {
            Require(AesIsSupported, "AES lane fold");

            const int length = 96;       // exercises the 4-lane fold path (> 64 bytes)
            const int blockA = 32;       // 16-byte block feeding one fold-pair lane
            const int blockB = 48;       // 16-byte block feeding its pair
            const int mirrorOffset = 4;  // same offset inside both blocks
            byte[] input = new byte[length];
            AssertIntHashesAreDistributedForSeeds((value, seed) =>
            {
                // Keep the two blocks byte-identical while varying the mirrored value in both.
                BinaryPrimitives.WriteInt32LittleEndian(input.AsSpan(blockA + mirrorOffset), value);
                BinaryPrimitives.WriteInt32LittleEndian(input.AsSpan(blockB + mirrorOffset), value);
                return SpanExtensions.FastHashAes(
                    ref MemoryMarshal.GetArrayDataReference(input), length, Vector128.Create(seed).AsByte());
            }, "mirrored-block inputs");
        }

        // These paired words cancel within a CRC lane; the scalar mixer must separate them.
        [Test]
        public void FastHashScalar_StructuredLaneInputsAreDistributed()
        {
            const int length = 64;
            byte[] input = new byte[length];
            AssertIntHashesAreDistributed(value =>
            {
                ulong delta0 = (uint)value;
                uint target = BitOperations.Crc32C(BitOperations.Crc32C(0u, delta0), 0UL);
                ulong f = SolveCrcInput(target);
                BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(0), delta0);
                BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(32), f);
                return SpanExtensions.FastHashFallback(input);
            }, "CRC intra-lane inputs");
        }

        private static void Require(bool supported, string feature)
        {
            if (!supported)
                Assert.Ignore($"The {feature} is not available on this CPU.");
        }

        private static void AssertIntHashesAreDistributedForSeeds(Func<int, uint, int> getHash, string context)
        {
            foreach (uint seed in HashSeeds)
                AssertIntHashesAreDistributed(value => getHash(value, seed), $"{context} for seed {seed}");
        }

        private static void AssertIntHashesAreDistributed(Func<int, int> getHash, string context)
        {
            HashSet<int> hashes = [with(HashDistributionSampleCount)];
            for (int value = 0; value < HashDistributionSampleCount; value++)
                hashes.Add(getHash(value));

            Assert.That(hashes.Count, Is.GreaterThan(HashDistributionSampleCount - 32),
                $"{context} collapsed to {hashes.Count}/{HashDistributionSampleCount} distinct hashes");
        }

        // These correlated words cancel across CRC lanes.
        [Test]
        public void FastHash64For32BytesScalar_StructuredLaneInputsAreDistributed()
        {
            byte[] input = new byte[32];
            long[] hashes = new long[HashDistributionSampleCount];
            for (ulong c = 0; c < HashDistributionSampleCount; c++)
            {
                ulong e = SolveCrcInput(BitOperations.Crc32C(0u, c));
                BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(0), c);
                BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(16), e);
                hashes[c] = SpanExtensions.FastHash64For32BytesFallback(
                    ref MemoryMarshal.GetArrayDataReference(input));
            }

            AssertHash64WindowsAreDistributed(hashes, "32-byte CRC lane inputs");
        }

        [Test]
        public void FastHash64_CacheBitWindowsAreDistributed([Values(20, 32)] int length)
        {
            const int count = 4096;
            byte[] input = new byte[length];
            long[] hashes = new long[count];
            long[] scalarHashes = new long[count];
            for (ulong value = 0; value < count; value++)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(length - 8), value);
                ref byte start = ref MemoryMarshal.GetArrayDataReference(input);
                hashes[value] = length == 20
                    ? SpanExtensions.FastHash64For20Bytes(ref start)
                    : SpanExtensions.FastHash64For32Bytes(ref start);
                scalarHashes[value] = length == 20
                    ? SpanExtensions.FastHash64For20BytesFallback(ref start)
                    : SpanExtensions.FastHash64For32BytesFallback(ref start);
            }

            AssertHash64WindowsAreDistributed(hashes, $"{length}-byte hashes");
            AssertHash64WindowsAreDistributed(scalarHashes, $"{length}-byte scalar hashes");
        }

        private static void AssertHash64WindowsAreDistributed(long[] hashes, string context)
        {
            HashSet<long> fullHashes = [with(hashes.Length)];
            HashSet<int> way0Sets = [with(hashes.Length)];
            HashSet<int> signatures = [with(hashes.Length)];
            HashSet<int> way1Sets = [with(hashes.Length)];

            foreach (long hash in hashes)
            {
                ulong bits = (ulong)hash;
                fullHashes.Add(hash);
                way0Sets.Add((int)(bits & 0x3FFF));
                signatures.Add((int)((bits >> 22) & 0xF_FFFF));
                way1Sets.Add((int)((bits >> 42) & 0x3FFF));
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(fullHashes.Count, Is.GreaterThan(hashes.Length - 32), $"{context}: full hash");
                Assert.That(way0Sets.Count, Is.GreaterThan(hashes.Length * 3 / 4), $"{context}: bits 0-13");
                Assert.That(signatures.Count, Is.GreaterThan(hashes.Length - 32), $"{context}: bits 22-41");
                Assert.That(way1Sets.Count, Is.GreaterThan(hashes.Length * 3 / 4), $"{context}: bits 42-55");
            }
        }

        private static ulong SolveCrcInput(uint target)
        {
            Span<uint> pivBasis = stackalloc uint[32];
            Span<ulong> pivSrc = stackalloc ulong[32];
            pivBasis.Clear();
            ulong dependentInput = 0;
            for (int i = 0; i < 64; i++)
            {
                uint b = BitOperations.Crc32C(0u, 1UL << i);
                ulong s = 1UL << i;
                while (b != 0)
                {
                    int col = BitOperations.TrailingZeroCount(b);
                    if (pivBasis[col] == 0) { pivBasis[col] = b; pivSrc[col] = s; break; }
                    b ^= pivBasis[col];
                    s ^= pivSrc[col];
                }
                if (b == 0 && dependentInput == 0) dependentInput = s;
            }

            if (target == 0) return dependentInput;

            ulong f = 0;
            uint t = target;
            while (t != 0)
            {
                int col = BitOperations.TrailingZeroCount(t);
                if (pivBasis[col] == 0) break; // target not in column space (does not happen for CRC32C)
                t ^= pivBasis[col];
                f ^= pivSrc[col];
            }
            return f;
        }

        // ── CountZeros edge-case tests ──

        /// <summary>
        /// Validates CountZeros against a naive scalar count for sizes that exercise
        /// every codepath boundary: exact multiples of Vector128 (16), Vector256 (32),
        /// Vector512 (64), non-multiples with tails, and sizes below SIMD thresholds.
        /// </summary>
        [TestCase(0)]
        [TestCase(1)]
        [TestCase(7)]
        [TestCase(8)]
        [TestCase(15)]
        [TestCase(16)] // Exactly one Vector128
        [TestCase(17)] // One Vector128 + 1-byte scalar tail
        [TestCase(20)] // One Vector128 + 4-byte tail
        [TestCase(24)]
        [TestCase(31)]
        [TestCase(32)] // Exactly two Vector128 (or one Vector256 on x86)
        [TestCase(33)]
        [TestCase(48)] // Exactly three Vector128
        [TestCase(64)] // Exactly four Vector128 (or one Vector512 on x86)
        [TestCase(128)]
        [TestCase(256)]
        [TestCase(1024)]
        public void CountZeros_matches_naive_for_all_sizes(int length)
        {
            Random rng = new(42);
            byte[] data = new byte[length];
            for (int i = 0; i < length; i++)
            {
                int roll = rng.Next(10);
                data[i] = roll < 3 ? (byte)0 : roll < 6 ? (byte)1 : (byte)rng.Next(2, 256);
            }

            int expected = 0;
            foreach (byte t in data)
            {
                if (t == 0) expected++;
            }

            Assert.That(data.AsSpan().CountZeros(), Is.EqualTo(expected));
        }

        /// <summary>
        /// All-zero input at exact vector-width boundaries — every byte should be counted.
        /// Catches off-by-one bugs where the last SIMD chunk is skipped.
        /// </summary>
        [Test]
        public void CountZeros_all_zeros_exact_vector_multiples([Values(16, 32, 64, 128, 256, 512)] int length)
        {
            byte[] data = new byte[length];
            Assert.That(data.AsSpan().CountZeros(), Is.EqualTo(length));
        }

        /// <summary>
        /// All non-zero input — result should be zero. Ensures no false positives
        /// from SIMD comparison logic.
        /// </summary>
        [Test]
        public void CountZeros_no_zeros([Values(16, 32, 64, 128, 256, 512)] int length)
        {
            byte[] data = new byte[length];
            Array.Fill(data, (byte)0xFF);
            Assert.That(data.AsSpan().CountZeros(), Is.EqualTo(0));
        }

        /// <summary>
        /// Single zero at each position in a 32-byte buffer — verifies every lane
        /// of the SIMD comparison is working. On x86 with AVX2, 32 bytes = one
        /// Vector256 iteration; on ARM, two Vector128 iterations.
        /// </summary>
        [Test]
        public void CountZeros_single_zero_per_position()
        {
            for (int pos = 0; pos < 32; pos++)
            {
                byte[] data = new byte[32];
                Array.Fill(data, (byte)0xFF);
                data[pos] = 0;
                Assert.That(data.AsSpan().CountZeros(), Is.EqualTo(1), $"single zero at position {pos} should be counted");
            }
        }

        /// <summary>
        /// The scalar loop the vector paths leave only a short tail to on the host: lengths span several of its
        /// lane-count chunks, the fills hit the byte values its per-lane carry logic distinguishes, and the starts
        /// put the first word boundary at each end of the bytes it counts one by one.
        /// </summary>
        [Test]
        public void CountZerosWordAtATime_matches_naive(
            [Values(0, 7, 8, 31, 32, 39, 223, 224, 225, 231, 247, 248, 249, 255, 256, 257, 496, 1000, 2049)] int length,
            [Values(-1, 0x00, 0x01, 0x7F, 0x80, 0xFF)] int fill,
            [Values(0, 1, 2, 3, 7)] int start)
        {
            Random rng = new(length);
            byte[] buffer = new byte[start + length];
            buffer.AsSpan(0, start).Fill(0xFF);
            int expected = 0;
            for (int i = start; i < buffer.Length; i++)
            {
                buffer[i] = fill >= 0 ? (byte)fill : rng.Next(3) == 0 ? (byte)0 : (byte)rng.Next(256);
                if (buffer[i] == 0) expected++;
            }

            ReadOnlySpan<byte> data = buffer.AsSpan(start);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Bytes.CountZerosWordAtATime(data), Is.EqualTo(expected));
                // The 32-bit form the guest takes, which reads the bytes before a word boundary one by one.
                Assert.That(Bytes.CountZerosInAlignedWords(data), Is.EqualTo(expected));
            }
        }

        private static IEnumerable<TestCaseData> LeadingZerosCountCases()
        {
            yield return new TestCaseData(Array.Empty<byte>(), 0).Returns(0).SetName("empty");
            yield return new TestCaseData(new byte[] { 0 }, 0).Returns(1).SetName("single zero");
            yield return new TestCaseData(new byte[32], 0).Returns(32).SetName("all-zero word");
            yield return new TestCaseData(new byte[] { 1 }, 0).Returns(0).SetName("single non-zero");
            yield return new TestCaseData(new byte[] { 0, 1 }, 0).Returns(1).SetName("one leading zero");
            yield return new TestCaseData(new byte[] { 1, 0 }, 0).Returns(0).SetName("trailing zero only");
            byte[] word = new byte[32];
            word[31] = 0xFF;
            yield return new TestCaseData(word, 0).Returns(31).SetName("value in last byte of word");
            yield return new TestCaseData(new byte[] { 0, 0, 1 }, 1).Returns(1).SetName("start index skips first byte");
            yield return new TestCaseData(new byte[] { 0, 0 }, 1).Returns(1).SetName("start index in all-zero");
        }

        [TestCaseSource(nameof(LeadingZerosCountCases))]
        public int LeadingZerosCount_cases(byte[] bytes, int startIndex) =>
            new ReadOnlySpan<byte>(bytes).LeadingZerosCount(startIndex);

        private static IEnumerable<TestCaseData> WithoutLeadingZerosCases()
        {
            yield return new TestCaseData(Array.Empty<byte>()).Returns(new byte[] { 0 }).SetName("empty keeps one zero byte");
            yield return new TestCaseData(new byte[] { 0 }).Returns(new byte[] { 0 }).SetName("single zero");
            yield return new TestCaseData(new byte[32]).Returns(new byte[] { 0 }).SetName("all-zero word keeps one zero byte");
            yield return new TestCaseData(new byte[] { 0, 1 }).Returns(new byte[] { 1 }).SetName("one leading zero");
            yield return new TestCaseData(new byte[] { 1, 0 }).Returns(new byte[] { 1, 0 }).SetName("trailing zero kept");
            byte[] word = new byte[32];
            word[31] = 0xFF;
            yield return new TestCaseData(word).Returns(new byte[] { 0xFF }).SetName("value in last byte of word");
        }

        [TestCaseSource(nameof(WithoutLeadingZerosCases))]
        public byte[] WithoutLeadingZeros_cases(byte[] bytes) =>
            new ReadOnlySpan<byte>(bytes).WithoutLeadingZeros().ToArray();

        [TestCase("default", true)]
        [TestCase("null array", true)]
        [TestCase("empty array", false)]
        [TestCase("empty slice", false)]
        [TestCase("memory manager", false)]
        public void ReadOnlyMemory_IsNull_tells_missing_from_empty(string source, bool expected)
        {
            // Code reads return default when not served and empty memory for an account without code; confusing the
            // two would skip the by-address fallback or run nothing.
            byte[]? none = null;
            ReadOnlyMemory<byte> memory = source switch
            {
                "default" => default,
                "null array" => none,
                "empty array" => Array.Empty<byte>(),
                "empty slice" => new byte[] { 1, 2 }.AsMemory(2),
                _ => Nethermind.Core.Buffers.ArrayMemoryManager.From([1])!.Memory,
            };

            Assert.That(memory.IsNull(), Is.EqualTo(expected));
        }

        [Test]
        public void SliceWithZeroPaddingEmptyOnError_is_empty_when_length_exceeds_int_range([Values(0x8000_0000u, uint.MaxValue)] uint length)
        {
            ReadOnlySpan<byte> sliced = new ReadOnlySpan<byte>([1, 2, 3]).SliceWithZeroPaddingEmptyOnError(2u, length);

            Assert.That(sliced.IsEmpty, Is.True);
        }
    }
}
