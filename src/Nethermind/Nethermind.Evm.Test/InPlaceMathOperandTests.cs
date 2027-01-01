// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Numerics;
using Nethermind.Core.Extensions;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>
/// MUL, DIV, SDIV, MOD and SMOD read both operands in place from their stack slots; DUP1 puts equal operands in
/// adjacent slots, the case where an in-place read would first show an aliasing mistake.
/// </summary>
public class InPlaceMathOperandTests : VirtualMachineTestsBase
{
    [Test]
    public void Equal_operands_in_adjacent_slots(
        [Values(Instruction.MUL, Instruction.DIV, Instruction.SDIV, Instruction.MOD, Instruction.SMOD)] Instruction op,
        [Values("0x01",
            "0x0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            "0xfedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210")] string operand)
    {
        byte[] value = Bytes.FromHexString(operand);
        byte[] code = Prepare.EvmCode
            .PushData(value)
            .Op(Instruction.DUP1)
            .Op(op)
            .PushData(0)
            .Op(Instruction.SSTORE)
            .Done;

        _ = Execute(code);

        BigInteger x = new(value, isUnsigned: true, isBigEndian: true);
        BigInteger expected = op switch
        {
            Instruction.MUL => x * x % BigInteger.Pow(2, 256),
            Instruction.DIV or Instruction.SDIV => BigInteger.One,
            _ => BigInteger.Zero,
        };
        AssertStorage(UInt256.Zero, expected);
    }

    [Test]
    public void Wide_dividend_by_narrow_and_wide_divisor_matches_biginteger(
        [Values(Instruction.DIV, Instruction.MOD)] Instruction op,
        [Values(
            "0x00",
            "0x07",
            "0x0de0b6b3a7640000",
            "0xc097ce7bc90715b34b9f1000000000",
            "0xfffffffffffffffe0000000000000001",
            "0xffffffffffffffff0000000000000005",
            "0x0300000000000000000000000000000007",
            "0x0100000000000000000000000000000000000000000000000b",
            "0xffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff")] string dividendHex,
        [Values(
            "0x00",
            "0x01",
            "0x02",
            "0x03",
            "0x0100000000",
            "0x0de0b6b3a7640000",
            "0x8000000000000000",
            "0xffffffffffffffff",
            "0x010000000000000000",
            "0x01000000000000000000000000",
            "0x01000000010000000000000000",
            "0x0100000000000000000000000000000000",
            "0x010000000000000000000000000000000000000000",
            "0x0100000000000000000000000000000000000000000000000000000000",
            "0x8000000000000000000000000000000000000000000000000000000000000000",
            "0x8000000000000000800000000000000080000000000000000000000000000000")] string divisorHex)
    {
        byte[] dividendBytes = Bytes.FromHexString(dividendHex);
        byte[] divisorBytes = Bytes.FromHexString(divisorHex);
        byte[] code = Prepare.EvmCode
            .PushData(divisorBytes)
            .PushData(dividendBytes)
            .Op(op)
            .PushData(0)
            .Op(Instruction.SSTORE)
            .Done;

        _ = Execute(code);

        BigInteger a = new(dividendBytes, isUnsigned: true, isBigEndian: true);
        BigInteger b = new(divisorBytes, isUnsigned: true, isBigEndian: true);
        BigInteger expected = b.IsZero
            ? BigInteger.Zero
            : op == Instruction.DIV ? a / b : a % b;
        AssertStorage(UInt256.Zero, expected);
    }

    [Test]
    public void Byte_extraction_matches_reference_across_indices(
        [Values(
            "0x00", "0x01", "0x07", "0x08", "0x0f", "0x10", "0x17", "0x18", "0x1e", "0x1f",
            "0x20", "0x8000000000000000", "0x010000000000000000",
            "0x8000000000000000000000000000000000000000000000000000000000000005")] string indexHex)
    {
        byte[] word = Bytes.FromHexString("0x0102030405060708111213141516171821222324252627283132333435363738");
        byte[] indexBytes = Bytes.FromHexString(indexHex);
        byte[] code = Prepare.EvmCode
            .PushData(word)
            .PushData(indexBytes)
            .Op(Instruction.BYTE)
            .PushData(0)
            .Op(Instruction.SSTORE)
            .Done;

        _ = Execute(code);

        BigInteger idx = new(indexBytes, isUnsigned: true, isBigEndian: true);
        BigInteger expected = idx < 32 ? word[(int)idx] : BigInteger.Zero;
        AssertStorage(UInt256.Zero, expected);
    }

    [Test]
    public void SignExtend_matches_reference_across_all_limb_boundaries(
        [Values(
            "0x00", "0x01", "0x07", "0x08", "0x0f", "0x10", "0x17", "0x18", "0x1e", "0x1f",
            "0x20", "0x8000000000000000", "0x010000000000000000")] string posHex,
        [Values(
            "0x7f807f807f807f80807f807f807f807f7f807f807f807f80807f807f807f807f",
            "0x807f807f807f807f7f807f807f807f80807f807f807f807f7f807f807f807f80")] string wordHex)
    {
        byte[] wordBytes = Bytes.FromHexString(wordHex);
        byte[] posBytes = Bytes.FromHexString(posHex);
        byte[] code = Prepare.EvmCode
            .PushData(wordBytes)
            .PushData(posBytes)
            .Op(Instruction.SIGNEXTEND)
            .PushData(0)
            .Op(Instruction.SSTORE)
            .Done;

        _ = Execute(code);

        BigInteger pos = new(posBytes, isUnsigned: true, isBigEndian: true);
        byte[] expected = (byte[])wordBytes.Clone();
        if (pos < 31)
        {
            int signByteIndex = 31 - (int)pos;
            byte fill = (expected[signByteIndex] & 0x80) != 0 ? (byte)0xFF : (byte)0x00;
            for (int i = 0; i < signByteIndex; i++)
                expected[i] = fill;
        }
        AssertStorage(UInt256.Zero, expected);
    }

    [Test]
    public void Exp_power_of_two_and_ten_fast_paths_match_biginteger_traced_and_untraced(
        [Values("0x02", "0x0a")] string baseHex,
        [Values(
            "0x00", "0x01", "0x06", "0x08", "0x12", "0x13", "0x14",
            "0x3f", "0x40", "0x60", "0x7f", "0x80", "0xa0", "0xbf", "0xc0", "0xff", "0x0100", "0x0101",
            "0x010000000000000000", "0x010000000000000001")] string expHex)
    {
        byte[] baseBytes = Bytes.FromHexString(baseHex);
        byte[] expBytes = Bytes.FromHexString(expHex);
        byte[] code = Prepare.EvmCode
            .PushData(expBytes)
            .PushData(baseBytes)
            .Op(Instruction.EXP)
            .PushData(0)
            .Op(Instruction.SSTORE)
            .Done;

        Execute(NullTxTracer.Instance, code);

        BigInteger b = new(baseBytes, isUnsigned: true, isBigEndian: true);
        BigInteger e = new(expBytes, isUnsigned: true, isBigEndian: true);
        BigInteger mod = BigInteger.One << 256;
        BigInteger expected = BigInteger.ModPow(b, e, mod);
        AssertStorage(UInt256.Zero, expected);

        IReadOnlyList<(ulong Cost, bool HasSubtrace, int Pushes)> tracedOps = TraceVmOperations(code, streaming: false);
        Assert.That(tracedOps[2].Pushes, Is.EqualTo(1));
    }

    [Test]
    public void Signed_division_and_modulo_match_biginteger_across_narrow_and_wide_boundaries(
        [Values(Instruction.SDIV, Instruction.SMOD)] Instruction op,
        [Values(
            "0x00",
            "0x01",
            "0x07",
            "0x7fffffffffffffff",
            "0x8000000000000000",
            "0x0100000000000000000000000000000005",
            "0x7fffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff",
            "0x8000000000000000000000000000000000000000000000000000000000000000",
            "0xfffffffffffffffffffffffffffffffffffffffffffffffeffffffffffffffff",
            "0xffffffffffffffffffffffffffffffffffffffffffffffff7fffffffffffffff",
            "0xffffffffffffffffffffffffffffffffffffffffffffffff8000000000000000",
            "0xfffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff9",
            "0xffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff")] string dividendHex,
        [Values(
            "0x00",
            "0x01",
            "0x02",
            "0x03",
            "0x0de0b6b3a7640000",
            "0x7fffffffffffffff",
            "0x8000000000000000",
            "0x010000000000000000",
            "0x8000000000000000000000000000000000000000000000000000000000000000",
            "0xffffffffffffffffffffffffffffffffffffffffffffffff8000000000000000",
            "0xfffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffd",
            "0xfffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffe",
            "0xffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff")] string divisorHex)
    {
        byte[] dividendBytes = Bytes.FromHexString(dividendHex).PadLeft(32);
        byte[] divisorBytes = Bytes.FromHexString(divisorHex).PadLeft(32);
        byte[] code = Prepare.EvmCode
            .PushData(divisorBytes)
            .PushData(dividendBytes)
            .Op(op)
            .PushData(0)
            .Op(Instruction.SSTORE)
            .Done;

        Execute(NullTxTracer.Instance, code);

        BigInteger a = new(dividendBytes, isUnsigned: false, isBigEndian: true);
        BigInteger b = new(divisorBytes, isUnsigned: false, isBigEndian: true);
        BigInteger mask = (BigInteger.One << 256) - 1;
        BigInteger expected = b.IsZero
            ? BigInteger.Zero
            : (op == Instruction.SDIV ? a / b : a % b) & mask;
        AssertStorage(UInt256.Zero, expected);
    }

    [Test]
    public void AddMod_matches_biginteger_across_narrow_and_tied_moduli(
        [Values(
            "0x00",
            "0x01",
            "0x0000000000000000fffffffffffffffffffffffffffffffffffffffffffffffe",
            "0x30644e72e131a029b85045b68181585d97816a916871ca8d3c208c16d87cfd46",
            "0xfffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffe",
            "0xffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff")] string aHex,
        [Values(
            "0x00",
            "0x05",
            "0x0000000000000000fffffffffffffffffffffffffffffffffffffffffffffffe",
            "0x30644e72e131a029b85045b68181585d97816a916871ca8d3c208c16d87cfd46",
            "0xfffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffe",
            "0xffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff")] string bHex,
        [Values(
            "0x00",
            "0x01",
            "0x07",
            "0x0000000000000000ffffffffffffffffffffffffffffffffffffffffffffffff",
            "0x30644e72e131a029b85045b68181585d97816a916871ca8d3c208c16d87cfd47",
            "0xffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff")] string modHex)
    {
        byte[] aBytes = Bytes.FromHexString(aHex);
        byte[] bBytes = Bytes.FromHexString(bHex);
        byte[] modBytes = Bytes.FromHexString(modHex);
        byte[] code = Prepare.EvmCode
            .PushData(modBytes)
            .PushData(bBytes)
            .PushData(aBytes)
            .Op(Instruction.ADDMOD)
            .PushData(0)
            .Op(Instruction.SSTORE)
            .Done;

        Execute(NullTxTracer.Instance, code);

        BigInteger a = new(aBytes, isUnsigned: true, isBigEndian: true);
        BigInteger b = new(bBytes, isUnsigned: true, isBigEndian: true);
        BigInteger m = new(modBytes, isUnsigned: true, isBigEndian: true);
        BigInteger expected = m.IsZero ? BigInteger.Zero : (a + b) % m;
        AssertStorage(UInt256.Zero, expected);
    }
}
