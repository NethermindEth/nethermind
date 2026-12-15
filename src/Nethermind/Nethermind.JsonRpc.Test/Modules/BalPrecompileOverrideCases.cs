// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test.Modules;

/// <summary>A call whose output tells whether a moved or overridden precompile ran, on a chain with block-level access lists.</summary>
internal static class BalPrecompileOverrideCases
{
    /// <summary>Identity, which returns its input.</summary>
    public const string Origin = "0x0000000000000000000000000000000000000004";
    /// <summary>An empty ordinary account.</summary>
    public const string Destination = "0xc200000000000000000000000000000000000000";
    public const string Input = "0x010203";
    /// <summary>What <c>0x602a60005260206000f3</c> returns.</summary>
    public const string Word42 = "0x000000000000000000000000000000000000000000000000000000000000002a";

    /// <summary>An ordinary account whose code, <see cref="Return42"/>, returns 42.</summary>
    public const string SetCodeSource = "0xc300000000000000000000000000000000000000";
    /// <summary>An ordinary account whose code, <see cref="DriverCode"/>, calls <see cref="Origin"/> twice.</summary>
    public const string SetCodeDriver = "0xc400000000000000000000000000000000000000";
    public const string Return42 = "0x602a60005260206000f3";

    /// <summary>Adopts <see cref="SetCodeSource"/>'s code with <c>SETCODEFROM</c> (EIP-8298) and returns 7 times its result.</summary>
    /// <remarks>A 7 shows both a successful adoption and the old frame running on.</remarks>
    public static readonly byte[] AdoptingCode = Prepare.EvmCode
        .SETCODEFROM(new Address(SetCodeSource)).PushData(7).Op(Instruction.MUL).MSTORE(0).Return(32, 0).Done;

    /// <summary>What <see cref="SetCodeDriver"/> returns when <see cref="Origin"/> runs <see cref="AdoptingCode"/> twice: the adoption is written when the top-level call ends, so the second call still runs the old code.</summary>
    public static readonly string SetCodeFromResult = "0x" + 7.ToString("x64") + 7.ToString("x64");

    public static TestSpecProvider CreateSpecProvider() => new(Amsterdam.Instance) { AllowTestChainOverride = false };

    public static TestSpecProvider CreateSetCodeFromSpecProvider() => new(new Amsterdam { IsEip8298Enabled = true }) { AllowTestChainOverride = false };

    public static void AssertSetCodeFromOnBalPath(ISpecProvider specProvider, BlockHeader head)
    {
        IReleaseSpec spec = specProvider.GetSpec(head.Number + 1, head.Timestamp + 1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(spec.IsEip7928Enabled, Is.True, "EIP-7928");
            Assert.That(spec.IsEip8298Enabled, Is.True, "EIP-8298");
        }
    }

    /// <summary>From an externally owned account: the test genesis gives <see cref="TestItem.AddressA"/> code, which EIP-3607
    /// rejects as a sender on Amsterdam.</summary>
    public static object Call(string to) => new { from = TestItem.AddressB.ToString(), to, gas = "0x186a0", input = Input };

    public static object DriverCall() => new { from = TestItem.AddressB.ToString(), to = SetCodeDriver, gas = "0xf4240" };

    /// <param name="kind"><c>none</c>, <c>move</c> (Identity to <see cref="Destination"/>), or <c>code</c> (code returning 42 at Identity).</param>
    public static Dictionary<string, object>? Overrides(string kind) => kind switch
    {
        "none" => null,
        "move" => new() { [Origin] = new { movePrecompileToAddress = Destination } },
        "code" => new() { [Origin] = new { code = "0x602a60005260206000f3" } },
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };

    public static Dictionary<string, object> SetCodeFromOverrides() => new()
    {
        [Origin] = new { code = AdoptingCode.ToHexString(true) },
        [SetCodeSource] = new { code = Return42 },
        [SetCodeDriver] = new { code = DriverCode().ToHexString(true) },
    };

    /// <summary>Calls <see cref="Origin"/> twice, reverting unless each call succeeds with one word, and returns both words.</summary>
    private static byte[] DriverCode()
    {
        Prepare code = Prepare.EvmCode;
        foreach (ulong offset in (ulong[])[0, 32])
        {
            code.Call(new Address(Origin), 150_000)
                .Op(Instruction.RETURNDATASIZE).PushData(32).Op(Instruction.EQ).Op(Instruction.AND);
            // PUSH1 <destination> and JUMPI, then PUSH0 PUSH0 REVERT: the JUMPDEST is six bytes on.
            code.PushData((byte)(code.Done.Length + 6)).Op(Instruction.JUMPI)
                .Op(Instruction.PUSH0).Op(Instruction.PUSH0).Op(Instruction.REVERT)
                .Op(Instruction.JUMPDEST)
                .RETURNDATACOPY(offset, 0, 32);
        }

        return code.Return(64, 0).Done;
    }
}
