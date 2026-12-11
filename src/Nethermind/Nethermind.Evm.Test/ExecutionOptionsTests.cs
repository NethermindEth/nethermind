// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Numerics;
using Nethermind.Evm.TransactionProcessing;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

public class ExecutionOptionsTests
{
    [Test]
    public void Single_bit_options_do_not_share_a_bit()
    {
        string[] singleBitNames = [.. Enum.GetNames<ExecutionOptions>()
            .Where(static name => BitOperations.IsPow2((int)Enum.Parse<ExecutionOptions>(name)))];

        Assert.That(singleBitNames.Select(static name => (int)Enum.Parse<ExecutionOptions>(name)), Is.Unique,
            string.Join(", ", singleBitNames));
    }
}
