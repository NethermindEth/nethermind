// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.Blockchain;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Db;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Xdc.Contracts;
using NSubstitute;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using static Nethermind.Consensus.Processing.AutoReadOnlyTxProcessingEnvFactory;

namespace Nethermind.Xdc.Test.Contracts;

internal class MasternodeVotingContractTests
{
    /// <summary>The sole voter every candidate carries in <see cref="GenesisAllocation"/>.</summary>
    private static readonly Address GenesisVoter = new("0x381047523972c9fdc3aa343e0b96900a8e2fa765");

    [Test]
    public void GetCandidatesAndStake_GenesisSetup_CanReadExpectedCandidates()
    {
        (MasternodeVotingContract masterVoting, _, BlockHeader genesis) = DeployVotingContract();

        Address[] candidates = masterVoting.GetCandidates(genesis);
        Assert.That(candidates.Length, Is.EqualTo(3));

        foreach (Address candidate in candidates)
        {
            UInt256 stake = masterVoting.GetCandidateStake(genesis, candidate);
            Assert.That(stake, Is.EqualTo(10_000_000.Ether));
        }
    }

    /// <remarks>
    /// Reads the voter list and stakes straight from storage rather than through the EVM, so this pins the
    /// slot arithmetic — <c>voters</c> as a mapping to a dynamic array, and <c>validatorsState[c].voters</c>
    /// as the struct's third field — against a genuinely deployed contract's state.
    /// </remarks>
    [Test]
    public void GetVotersAndStake_GenesisSetup_ReadsTheVoterLayoutFromStorage()
    {
        (MasternodeVotingContract masterVoting, IReadOnlyTxProcessingEnvFactory envFactory, BlockHeader genesis) =
            DeployVotingContract();

        // Resolve the candidates before opening a scope of our own: the EVM path opens one internally.
        Address[] candidates = masterVoting.GetCandidates(genesis);
        Assert.That(candidates, Is.Not.Empty);

        Dictionary<Address, Address> owners = [];
        foreach (Address candidate in candidates)
        {
            owners.Add(candidate, masterVoting.GetCandidateOwner(genesis, candidate));
        }

        using IReadOnlyTxProcessorSource source = envFactory.Create();
        using IReadOnlyTxProcessingScope scope = source.Build(genesis);
        IWorldState worldState = scope.WorldState;

        foreach (Address candidate in candidates)
        {
            Address[] voters = masterVoting.GetVoters(worldState, candidate);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(voters, Is.EquivalentTo(new[] { GenesisVoter }), $"voters of {candidate}");
                Assert.That(masterVoting.GetCandidateOwner(worldState, candidate), Is.EqualTo(owners[candidate]));
                Assert.That(masterVoting.GetVoterStake(worldState, candidate, GenesisVoter),
                    Is.EqualTo(10_000_000.Ether), $"stake of {GenesisVoter} on {candidate}");
            }
        }
    }

    [Test]
    public void GetVoters_GenesisSetup_ReturnsEmptyForAnAddressNobodyVotedFor()
    {
        (MasternodeVotingContract masterVoting, IReadOnlyTxProcessingEnvFactory envFactory, BlockHeader genesis) =
            DeployVotingContract();

        using IReadOnlyTxProcessorSource source = envFactory.Create();
        using IReadOnlyTxProcessingScope scope = source.Build(genesis);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(masterVoting.GetVoters(scope.WorldState, TestItem.AddressD), Is.Empty);
            Assert.That(masterVoting.GetCandidateOwner(scope.WorldState, TestItem.AddressD), Is.EqualTo(Address.Zero));
            Assert.That(masterVoting.GetVoterStake(scope.WorldState, TestItem.AddressD, GenesisVoter), Is.EqualTo(UInt256.Zero));
        }
    }

    [Test]
    public void Transaction_processor_reads_match_constant_calls()
    {
        (MasternodeVotingContract masterVoting, IReadOnlyTxProcessingEnvFactory envFactory, BlockHeader genesis) = DeployVotingContract();
        Address[] expected = masterVoting.GetCandidates(genesis);
        using IReadOnlyTxProcessorSource source = envFactory.Create();
        using IReadOnlyTxProcessingScope scope = source.Build(genesis);
        Address[] candidates = masterVoting.GetCandidates(scope.TransactionProcessor, genesis);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(candidates, Is.EqualTo(expected));
            foreach (Address candidate in candidates)
            {
                Assert.That(masterVoting.GetCandidateStake(scope.TransactionProcessor, genesis, candidate), Is.EqualTo(10_000_000.Ether));
            }
        }
    }

    [Test]
    public void GetCandidateOwner_preserves_leading_zero_bytes()
    {
        (MasternodeVotingContract contract, IReadOnlyTxProcessingEnvFactory factory, BlockHeader genesis) = DeployVotingContract();
        using IReadOnlyTxProcessorSource source = factory.Create();
        using IReadOnlyTxProcessingScope scope = source.Build(genesis);
        Address candidate = new("0x25c65b4b379ac37cf78357c4915f73677022eaff");
        Address expected = new("0x00112233445566778899aabbccddeeff00112233");
        byte[] mappingKey = new byte[64];
        candidate.Bytes.CopyTo(mappingKey.AsSpan(12));
        mappingKey[^1] = 1;
        UInt256 ownerSlot = new(Keccak.Compute(mappingKey).Bytes, isBigEndian: true);
        scope.WorldState.Set(new StorageCell(TestItem.AddressC, ownerSlot), new UInt256(expected.Bytes, isBigEndian: true));
        Assert.That(contract.GetCandidateOwner(scope.WorldState, candidate), Is.EqualTo(expected));
    }

    private static readonly Address[] StakedCandidates =
    [
        new("0x25c65b4b379ac37cf78357c4915f73677022eaff"),
        new("0xc7d49d0a2cf198deebd6ce581af465944ec8b2bb"),
        new("0xcfccdea1006a5cfa7d9484b5b293b46964c265c0"),
    ];

    private static readonly UInt256[] StakedCandidateCaps = [10, 30, 20];

    private static readonly Address[] StakedCandidatesByStake = [StakedCandidates[1], StakedCandidates[2], StakedCandidates[0]];

    /// <remarks>
    /// The array keeps a zeroed slot for every resigned candidate. Past about 21k slots copying it through
    /// <c>getCandidates()</c> exceeds the 50M gas a constant call gets, so this pins that the candidates are read
    /// from storage.
    /// </remarks>
    [Test]
    public void GetCandidatesByStake_ReadsCandidatesPastTheConstantCallGasLimit([Values] bool subnetContract)
    {
        (MasternodeVotingContract masterVoting, _, BlockHeader genesis) =
            DeployVotingContract(subnetContract, resignedSlots: 25_000);

        Assert.That(masterVoting.GetCandidatesByStake(genesis), Is.EqualTo(StakedCandidatesByStake));
    }

    /// <remarks>
    /// Runs each layout's own contract code, so the slots read from storage are the ones its <c>getCandidates()</c>
    /// and <c>getCandidateCap</c> read.
    /// </remarks>
    [Test]
    public void GetCandidatesByStake_ReadsTheSlotsTheValidatorContractReads([Values] bool subnetContract)
    {
        (MasternodeVotingContract masterVoting, _, BlockHeader genesis) =
            DeployVotingContract(subnetContract, resignedSlots: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(masterVoting.GetCandidates(genesis), Is.EqualTo(new[] { Address.Zero }.Concat(StakedCandidates)));
            for (int i = 0; i < StakedCandidates.Length; i++)
            {
                Assert.That(masterVoting.GetCandidateStake(genesis, StakedCandidates[i]), Is.EqualTo(StakedCandidateCaps[i]));
            }
            Assert.That(masterVoting.GetCandidatesByStake(genesis), Is.EqualTo(StakedCandidatesByStake));
        }
    }

    /// <summary>
    /// Deploys the validator contract with <see cref="StakedCandidates"/> behind <paramref name="resignedSlots"/>
    /// resigned (zeroed) entries of its <c>candidates</c> array.
    /// </summary>
    private static (MasternodeVotingContract Contract, IReadOnlyTxProcessingEnvFactory EnvFactory, BlockHeader Genesis) DeployVotingContract(
        bool subnetContract, ulong resignedSlots)
    {
        UInt256 arraySlot = subnetContract ? MasternodeVotingContract.SubnetCandidatesSlot : MasternodeVotingContract.MainnetCandidatesSlot;
        UInt256 entriesSlot = new(Keccak.Compute(arraySlot.ToBigEndian()).Bytes, isBigEndian: true);
        Dictionary<UInt256, UInt256> candidatesArray = new() { [arraySlot] = resignedSlots + (ulong)StakedCandidates.Length };
        // Clear what the genesis allocation keeps at the head of the array, so the head reads as resigned.
        for (int i = 0; i < StakedCandidates.Length; i++)
        {
            candidatesArray[entriesSlot + (ulong)i] = UInt256.Zero;
        }

        for (int i = 0; i < StakedCandidates.Length; i++)
        {
            candidatesArray[entriesSlot + resignedSlots + (ulong)i] = new UInt256(StakedCandidates[i].Bytes, isBigEndian: true);
            candidatesArray[CandidateCapSlot(StakedCandidates[i])] = StakedCandidateCaps[i];
        }

        return DeployVotingContract(subnetContract, candidatesArray);
    }

    /// <summary>Locates <c>validatorsState[candidate].cap</c>, the second slot of the candidate's struct.</summary>
    private static UInt256 CandidateCapSlot(Address candidate)
    {
        byte[] mappingKey = new byte[64];
        candidate.Bytes.CopyTo(mappingKey.AsSpan(12));
        mappingKey[^1] = 1;
        return new UInt256(Keccak.Compute(mappingKey).Bytes, isBigEndian: true) + 1;
    }

    private static (MasternodeVotingContract Contract, IReadOnlyTxProcessingEnvFactory EnvFactory, BlockHeader Genesis) DeployVotingContract(
        bool subnetContract = false,
        IReadOnlyDictionary<UInt256, UInt256>? storageOverrides = null)
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        Address codeSource = TestItem.AddressC;

        ISpecProvider specProvider = new TestSpecProvider(Shanghai.Instance);
        IDbProvider memDbProvider = TestMemDbProvider.Init();
        IWorldState stateProvider = TestWorldStateFactory.CreateForTest(memDbProvider, LimboLogs.Instance);

        BlockHeader genesis;
        using (IDisposable _ = stateProvider.BeginScope(IWorldState.PreGenesis))
        {
            stateProvider.CreateAccount(sender.Address, 1.Ether);
            byte[] code = subnetContract ? SubnetValidatorContractData.RuntimeCode() : XdcContractData.XDCValidatorBin();
            stateProvider.CreateAccountIfNotExists(codeSource, 0);
            stateProvider.InsertCode(codeSource, ValueKeccak.Compute(code), code, Shanghai.Instance);

            // The allocation follows the mainnet layout.
            foreach (KeyValuePair<string, string> kvp in subnetContract ? [] : GenesisAllocation)
            {
                StorageCell cell = new(codeSource, UInt256.Parse(kvp.Key));
                stateProvider.Set(cell, new Nethermind.Int256.UInt256(Bytes.FromHexString(kvp.Value), isBigEndian: true));
            }

            foreach ((UInt256 slot, UInt256 value) in storageOverrides ?? new Dictionary<UInt256, UInt256>())
            {
                stateProvider.Set(new StorageCell(codeSource, slot), value);
            }

            stateProvider.Commit(specProvider.GenesisSpec);
            stateProvider.CommitTree(0);

            genesis = Build.A.XdcBlockHeader().WithStateRoot(stateProvider.StateRoot).TestObject;
        }

        EthereumCodeInfoRepository codeInfoRepository = new(stateProvider);
        VirtualMachine virtualMachine = new(new TestBlockhashProvider(specProvider), specProvider, LimboLogs.Instance);
        EthereumTransactionProcessor transactionProcessor = new(BlobBaseFeeCalculator.Instance, specProvider, stateProvider, virtualMachine, codeInfoRepository, LimboLogs.Instance);

        AutoReadOnlyTxProcessingEnv autoReadOnlyTxProcessingEnv = new(transactionProcessor, stateProvider, Substitute.For<ILifetimeScope>());

        IReadOnlyTxProcessingEnvFactory readOnlyTxProcessingEnvFactory = Substitute.For<IReadOnlyTxProcessingEnvFactory>();
        readOnlyTxProcessingEnvFactory.Create().Returns(autoReadOnlyTxProcessingEnv);

        ulong candidatesSlot = subnetContract ? MasternodeVotingContract.SubnetCandidatesSlot : MasternodeVotingContract.MainnetCandidatesSlot;
        return (new MasternodeVotingContract(codeSource, readOnlyTxProcessingEnvFactory, candidatesSlot),
            readOnlyTxProcessingEnvFactory, genesis);
    }

    private static Dictionary<string, string> GenesisAllocation =
        new()
        {
            ["0x0000000000000000000000000000000000000000000000000000000000000007"] = "0x0000000000000000000000000000000000000000000000000000000000000001",
            ["0x0000000000000000000000000000000000000000000000000000000000000008"] = "0x0000000000000000000000000000000000000000000000000000000000000003",
            ["0x0000000000000000000000000000000000000000000000000000000000000009"] = "0x0000000000000000000000000000000000000000000000000000000000000003",
            ["0x000000000000000000000000000000000000000000000000000000000000000a"] = "0x0000000000000000000000000000000000000000000000000000000000000001",
            ["0x000000000000000000000000000000000000000000000000000000000000000b"] = "0x000000000000000000000000000000000000000000084595161401484a000000",
            ["0x000000000000000000000000000000000000000000000000000000000000000c"] = "0x00000000000000000000000000000000000000000000054b40b1f852bda00000",
            ["0x000000000000000000000000000000000000000000000000000000000000000d"] = "0x0000000000000000000000000000000000000000000000000000000000000012",
            ["0x000000000000000000000000000000000000000000000000000000000000000e"] = "0x000000000000000000000000000000000000000000000000000000000013c680",
            ["0x000000000000000000000000000000000000000000000000000000000000000f"] = "0x0000000000000000000000000000000000000000000000000000000000069780",
            ["0x1cb68bf63bb3b55abf504ef789bb06e8b2b266a334ca39892e163225a47b8267"] = "0x000000000000000000000000000000000000000000084595161401484a000000",
            ["0x2c6b8fd5b2b39958a7e5a98eebf2c1c31122e89c7961ce1025e69a3d3f07fd20"] = "0x0000000000000000000000000000000000000000000000000000000000000001",
            ["0x3639e2dfabac2c6baff147abd66f76b8e526e974a9a2a14163169aa03d2f8d4b"] = "0x0000000000000000000000000000000000000000000000000000000000000001",
            ["0x473ba2a6d1aa200b3118a8abc51fe248a479e882e6c655ae014d9c66fbc181ed"] = "0x00000000000000000000000025c65b4b379ac37cf78357c4915f73677022eaff",
            ["0x473ba2a6d1aa200b3118a8abc51fe248a479e882e6c655ae014d9c66fbc181ee"] = "0x000000000000000000000000c7d49d0a2cf198deebd6ce581af465944ec8b2bb",
            ["0x473ba2a6d1aa200b3118a8abc51fe248a479e882e6c655ae014d9c66fbc181ef"] = "0x000000000000000000000000cfccdea1006a5cfa7d9484b5b293b46964c265c0",
            ["0x53dbb2c13e64ef254df4bb7c7b541e84dd24870927f98f151db88daa464fb4dc"] = "0x000000000000000000000000381047523972c9fdc3aa343e0b96900a8e2fa765",
            ["0x67a3292220e327ce969d100d7e4d83dd4b05efa763a5e4cdb04e0c0107736472"] = "0x000000000000000000000001381047523972c9fdc3aa343e0b96900a8e2fa765",
            ["0x67a3292220e327ce969d100d7e4d83dd4b05efa763a5e4cdb04e0c0107736473"] = "0x000000000000000000000000000000000000000000084595161401484a000000",
            ["0x78dfe8da08db00fe2cd4ddbd11f9cb7e4245ce35275d7734678593942034e181"] = "0x000000000000000000000001381047523972c9fdc3aa343e0b96900a8e2fa765",
            ["0x78dfe8da08db00fe2cd4ddbd11f9cb7e4245ce35275d7734678593942034e182"] = "0x000000000000000000000000000000000000000000084595161401484a000000",
            ["0x90e333b6971c3ecd09a0da09b031d63cdd2dc213d199a66955a8bf7df8a8142d"] = "0x000000000000000000000000000000000000000000084595161401484a000000",
            ["0xa66cc928b5edb82af9bd49922954155ab7b0942694bea4ce44661d9a8736c688"] = "0x000000000000000000000000381047523972c9fdc3aa343e0b96900a8e2fa765",
            ["0xac80bed7555f6f181a34915490d97d0bfe2c0e116d1c73b34523ca0d9749955c"] = "0x000000000000000000000000381047523972c9fdc3aa343e0b96900a8e2fa765",
            ["0xae7e2a864ae923819e93a9f6183bc7ca0dcee93a0759238acd92344ad3216228"] = "0x000000000000000000000000000000000000000000084595161401484a000000",
            ["0xb375859c4c97d60e8a699586dc5dd215f38f99e40430bb9261f085ee694ffb2c"] = "0x0000000000000000000000000000000000000000000000000000000000000001",
            ["0xd5d5b62da76a3a9f2df0e9276cbaf8973a778bf41f7f4942e06243f195493e99"] = "0x000000000000000000000000381047523972c9fdc3aa343e0b96900a8e2fa765",
            ["0xec8699f61c2c8bbdbc66463590788e526c60046dda98e8c70df1fb756050baa4"] = "0x0000000000000000000000000000000000000000000000000000000000000003",
            ["0xf3f7a9fe364faab93b216da50a3214154f22a0a2b415b23a84c8169e8b636ee3"] = "0x00000000000000000000000025c65b4b379ac37cf78357c4915f73677022eaff",
            ["0xf3f7a9fe364faab93b216da50a3214154f22a0a2b415b23a84c8169e8b636ee4"] = "0x000000000000000000000000c7d49d0a2cf198deebd6ce581af465944ec8b2bb",
            ["0xf3f7a9fe364faab93b216da50a3214154f22a0a2b415b23a84c8169e8b636ee5"] = "0x000000000000000000000000cfccdea1006a5cfa7d9484b5b293b46964c265c0",
            ["0xf4dd36495f675c407ac8f8d6dd8cc40162c854dba3ce4ce8919af34d0b1ed47c"] = "0x000000000000000000000001381047523972c9fdc3aa343e0b96900a8e2fa765",
            ["0xf4dd36495f675c407ac8f8d6dd8cc40162c854dba3ce4ce8919af34d0b1ed47d"] = "0x000000000000000000000000000000000000000000084595161401484a000000"
        };
}
