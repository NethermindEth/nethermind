// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Sequencer;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX;

public class RollupXPoolGasTests
{
    private const ulong BlockGasLimit = 60_000_000;

    [TestCase(true, 40_000_000UL, 0UL, true, TestName = "FitsGas_Eip8037RegularDimensionLeftForTheCap_Admits")]
    [TestCase(false, 40_000_000UL, 0UL, false, TestName = "FitsGas_OneDimensionGasLeftBelowTheLimit_Skips")]
    [TestCase(true, 0UL, 40_000_000UL, false, TestName = "FitsGas_Eip8037StateDimensionLeftBelowTheLimit_Skips")]
    [TestCase(true, 50_000_000UL, 0UL, false, TestName = "FitsGas_Eip8037RegularDimensionLeftBelowTheCap_Skips")]
    public void FitsGas_ChecksEveryGasDimensionOfTheBlock(bool eip8037, ulong executionUsed, ulong stateUsed, bool fits)
    {
        Transaction transaction = Build.A.Transaction.WithGasLimit(30_000_000).TestObject;
        IReleaseSpec spec = eip8037 ? Amsterdam.Instance : Amsterdam.NoEip8037Instance;

        Assert.That(RollupXPoolTransactionsExecutor.FitsGas(BlockGasLimit, transaction, spec, executionUsed, stateUsed), Is.EqualTo(fits),
            "rX:crates/eez-node-common/src/payload_builder.rs:173");
    }
}
