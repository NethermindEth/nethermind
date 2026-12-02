// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core.Test.Builders;
using Nethermind.Specs;
using Nethermind.Specs.Forks;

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

    public static TestSpecProvider CreateSpecProvider() => new(Amsterdam.Instance) { AllowTestChainOverride = false };

    /// <summary>From an externally owned account: the test genesis gives <see cref="TestItem.AddressA"/> code, which EIP-3607
    /// rejects as a sender on Amsterdam.</summary>
    public static object Call(string to) => new { from = TestItem.AddressB.ToString(), to, gas = "0x186a0", input = Input };

    /// <param name="kind"><c>none</c>, <c>move</c> (Identity to <see cref="Destination"/>), or <c>code</c> (code returning 42 at Identity).</param>
    public static Dictionary<string, object>? Overrides(string kind) => kind switch
    {
        "none" => null,
        "move" => new() { [Origin] = new { movePrecompileToAddress = Destination } },
        "code" => new() { [Origin] = new { code = "0x602a60005260206000f3" } },
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };
}
