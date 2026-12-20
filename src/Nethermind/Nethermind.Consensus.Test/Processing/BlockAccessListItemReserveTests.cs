// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Consensus.Test.Processing;

/// <summary>
/// The EIP-8483 predeploys moved to configured addresses: their code, not their address, tells the reserve how many
/// records each queue holds.
/// </summary>
public class BlockAccessListItemReserveTests
{
    private static readonly Address ValidatorContract = TestItem.AddressE;
    private static readonly Address BuilderContract = TestItem.AddressF;
    private static readonly byte[] UnknownCode = [0x00];

    // Each queue: its address and four header words, plus the slots of the records it dequeues (5 per validator
    // registration, 4 per builder registration, at most 1024 of each).
    [TestCase(true, 0, 0, 2 * 5, TestName = "Relocated predeploys with empty queues reserve their header words only")]
    [TestCase(false, 0, 0, 2 * 5 + 1024 * 5 + 1024 * 4, TestName = "Unknown code at the configured addresses reserves each queue's maximum")]
    [TestCase(true, 3, 1030, 2 * 5 + 3 * 5 + 1024 * 4, TestName = "Relocated predeploys reserve the queued records up to the per-block maximum")]
    public void Reserve_reads_relocated_queues_by_code_hash(bool knownCode, int validatorRecords, int builderRecords, long expected)
    {
        ReleaseSpec spec = ((ReleaseSpec)Eip8483Prototype.Instance).Clone();
        spec.IsEip7002Enabled = false;
        spec.IsEip7251Enabled = false;
        spec.IsEip8282Enabled = false;
        spec.Eip8483ValidatorContractAddress = ValidatorContract;
        spec.Eip8483BuilderContractAddress = BuilderContract;

        IWorldState state = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = state.BeginScope(IWorldState.PreGenesis);
        Deploy(state, spec, ValidatorContract, knownCode ? Eip8483TestConstants.PqValidatorRegistration.Code : UnknownCode, validatorRecords);
        Deploy(state, spec, BuilderContract, knownCode ? Eip8483TestConstants.PqBuilderRegistration.Code : UnknownCode, builderRecords);
        state.Commit(spec);

        long reserve = BlockAccessListItemReserve.Calculate(Build.A.Block.TestObject, spec, state, new GeneratedBlockAccessList());

        Assert.That(reserve, Is.EqualTo(expected));
    }

    private static void Deploy(IWorldState state, ReleaseSpec spec, Address contract, byte[] code, int records)
    {
        state.CreateAccount(contract, 0, 1);
        state.InsertCode(contract, ValueKeccak.Compute(code), code, spec);
        state.Set(new StorageCell(contract, 3), (UInt256)records);
    }
}
