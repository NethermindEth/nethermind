// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Numerics;
using Nethermind.Core.Extensions;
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
}
