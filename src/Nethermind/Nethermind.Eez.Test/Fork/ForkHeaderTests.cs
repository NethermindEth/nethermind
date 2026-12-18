// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.ExecutionRequest;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Eez.Test.Fork;

public class ForkHeaderTests
{
    private const ulong S0 = ForkChainFixture.FirstEraTimestamp;
    private const ulong N = ForkChainFixture.ForkNumber + 1;
    private const ulong ForkGasLimit = ForkChainFixture.GasLimit;
    private const ulong Target = ForkGasLimit / 2;
    private static readonly UInt256 ForkBaseFee = 1.GWei;
    private static readonly Address Beneficiary = TestItem.AddressF;
    private static readonly EezSettlementContext Context = new(1, 100, TestItem.AddressA, default, ForkChainFixture.BlockTimeSeconds, ForkChainFixture.EraGasLimit);

    [Test]
    public void FirstBlock_Built_HasS0AndFPrevRandao()
    {
        BlockHeader f = Fork();
        BlockHeader n = Rules(f).Build(f, Beneficiary, [], Keccak.Zero).Header;

        using (Assert.EnterMultipleScope())
        {
            Assert.That((n.Number, n.ParentHash), Is.EqualTo((N, f.Hash)), "the first era block is the fork block's child");
            Assert.That(n.Timestamp, Is.EqualTo(S0), "the first era timestamp, not the fork block's plus the block time");
            Assert.That(n.MixHash, Is.EqualTo(f.MixHash), "the fork block's prevRandao");
            Assert.That(n.GasLimit, Is.EqualTo(ForkChainFixture.EraGasLimit), "the era gas limit, without the parent bound");
            Assert.That(n.ParentBeaconBlockRoot, Is.EqualTo(Keccak.Zero), "a zero beacon root");
            Assert.That((n.Difficulty, n.Nonce, n.UnclesHash), Is.EqualTo((UInt256.Zero, 0UL, Keccak.OfAnEmptySequenceRlp)), "no proof-of-work fields");
        }
    }

    [Test]
    public void FirstBlock_PrevRandao_ComesFromTheForkBlockHeader()
    {
        BlockHeader f = Fork();
        f.MixHash = Keccak.Compute("another fork block randao");
        f.Hash = f.CalculateHash();
        BlockHeader n = Sealed(Rules(f).Build(f, Beneficiary, [], Keccak.Zero).Header);
        BlockHeader other = Sealed(Rules(f).Build(f, Beneficiary, [], Keccak.Zero).Header);
        other.MixHash = ForkChainFixture.PrevRandao;
        other.Hash = other.CalculateHash();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(n.MixHash, Is.EqualTo(f.MixHash), "the first era block copies the fork block's own prevRandao");
            Assert.That(Validator(f).Validate(n, f, false, out string? error), Is.True, error ?? "the copied value is accepted");
            Assert.That(Validator(f).Validate(other, f, false, out string? otherError), Is.False, "a value other than the fork block's is refused");
            Assert.That(otherError, Does.Contain("prevRandao"), "the node names the field");
        }
    }

    [Test]
    public void SecondBlock_PrevRandao_IsBranchWideSeed()
    {
        BlockHeader f = Fork();
        IDerivedHeaderRules rules = Rules(f);
        BlockHeader parent = Sealed(rules.Build(f, Beneficiary, [], Keccak.Zero).Header);

        for (int i = 0; i < 6; i++)
        {
            BlockHeader child = Sealed(rules.Build(parent, Beneficiary, [], Keccak.Zero).Header);
            Assert.That(child.MixHash, Is.EqualTo(rules.Seed(f)).And.EqualTo(new Rollup0HeaderRules(Specs(f), Context).Seed(f)),
                $"block N+{i + 1} carries the rollup0 seed, zero, until the prevRandao after the first era block is decided");
            parent = child;
        }
    }

    [Test]
    public void ForkHeaderRules_Build_NonZeroArgument()
    {
        BlockHeader f = Fork();
        IDerivedHeaderRules rules = Rules(f);
        Hash256 argument = Keccak.Compute("caller seed");

        Block n = Body(Sealed(rules.Build(f, Beneficiary, [], argument).Header));
        Block second = Body(Sealed(rules.Build(n.Header, Beneficiary, [], argument).Header));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(n.Header.MixHash, Is.EqualTo(f.MixHash), "the fork rules decide the first era block's prevRandao, not the caller");
            Assert.That(second.Header.MixHash, Is.EqualTo(Keccak.Zero), "the fork rules decide the next block's prevRandao, not the caller");
            Assert.That(rules.Mismatch(n, f), Is.Null, "the fork rules accept the first era block they build");
            Assert.That(rules.Mismatch(second, n.Header), Is.Null, "the fork rules accept the block after it");
            Assert.That(DerivedHeader.Mismatch(n, f, Specs(f).GetSpec(n.Header), Context), Is.Not.Null, "precondition: the rollup0 rules alone refuse the first era block");
        }
    }

    [Test]
    public void ForkHeaderRules_BuildOnAnotherBlockAtF_Throws()
    {
        BlockHeader f = Fork();
        BlockHeader sibling = Fork(extraData: [7]);

        Assert.That(() => Rules(f).Build(sibling, Beneficiary, [], Keccak.Zero), Throws.TypeOf<EezSettlementException>(),
            "only the fork block has the first era block as its child");
    }

    [TestCase(-1_000_000, TestName = "BelowTarget")]
    [TestCase(0, TestName = "AtTarget")]
    [TestCase(1_000_000, TestName = "AboveTarget")]
    public void FirstBlock_BaseFee_Uses2And50FromF(long overTarget)
    {
        BlockHeader f = Fork(gasUsed: (ulong)((long)Target + overTarget));
        UInt256 delta = ForkBaseFee * (ulong)Math.Abs(overTarget) / Target / 50;
        UInt256 expected = overTarget > 0 ? ForkBaseFee + UInt256.Max(delta, 1) : ForkBaseFee - delta;

        BlockHeader n = Sealed(Rules(f).Build(f, Beneficiary, [], Keccak.Zero).Header);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(n.BaseFeePerGas, Is.EqualTo(expected), "the target is half the fork block's gas limit and the denominator is the era's 50");
            Assert.That(Validator(f).Validate(n, f, false, out string? error), Is.True, error);
        }
    }

    [Test]
    public void FirstBlock_BlobGasReset_WhenFHasExcessBlobGas()
    {
        BlockHeader f = Fork(excessBlobGas: 10 * Eip4844Constants.GasPerBlob, blobGasUsed: 6 * Eip4844Constants.GasPerBlob);

        BlockHeader n = Sealed(Rules(f).Build(f, Beneficiary, [], Keccak.Zero).Header);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((n.BlobGasUsed, n.ExcessBlobGas), Is.EqualTo(((ulong?)0, (ulong?)0)), "the era starts with no blob gas");
            Assert.That(Validator(f).Validate(n, f, false, out string? error), Is.True, error);
        }
    }

    [Test]
    public void FirstBlock_GasLimit30M_ParentAbout17M_Accepted()
    {
        BlockHeader f = Fork();
        BlockHeader n = Sealed(Rules(f).Build(f, Beneficiary, [], Keccak.Zero).Header);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validator(f).Validate(n, f, false, out string? error), Is.True, error);
            Assert.That(Validator(f, Legacy(f)).Validate(n, f, false, out string? legacyError), Is.True, $"the legacy validator is not asked about an era block: {legacyError}");
            Assert.That(Legacy(f).Validate(n, f, false, out _), Is.False, "precondition: the parent-bound gas limit rule refuses the jump");
        }
    }

    public static IEnumerable<TestCaseData> FirstBlockFaults()
    {
        yield return Fault("OldTimestampRule", static (n, f) => n.Timestamp = f.Timestamp + 2, "not the first era timestamp");
        yield return Fault("ForkGasLimit", static (n, f) => n.GasLimit = f.GasLimit, "not the era gas limit");
        yield return Fault("ZeroPrevRandao", static (n, _) => n.MixHash = Keccak.Zero, "not the fork block's");
        yield return Fault("ExcessBlobGasFromF", static (n, _) => n.ExcessBlobGas = Eip4844Constants.GasPerBlob, "not the era's reset values");
        yield return Fault("BlobGasUsed", static (n, _) => n.BlobGasUsed = Eip4844Constants.GasPerBlob, "not the era's reset values");
        yield return Fault("NonzeroBeaconRoot", static (n, _) => n.ParentBeaconBlockRoot = Keccak.Compute("beacon"), "parent beacon block root");
        yield return Fault("NonemptyWithdrawalsRoot", static (n, _) => n.WithdrawalsRoot = Keccak.Compute("withdrawals"), "withdrawals root");
        yield return Fault("NonemptyRequestsHash", static (n, _) => n.RequestsHash = Keccak.Compute("requests"), "requests hash");
        yield return Fault("Difficulty", static (n, _) => n.Difficulty = 1, "proof-of-work fields");
    }

    [TestCaseSource(nameof(FirstBlockFaults))]
    public void FirstBlock_Fault_Rejected(Action<BlockHeader, BlockHeader> fault, string reason)
    {
        BlockHeader f = Fork();
        BlockHeader n = Rules(f).Build(f, Beneficiary, [], Keccak.Zero).Header;
        fault(Complete(n), f);
        n.Hash = n.CalculateHash();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validator(f).Validate(n, f, false, out string? error), Is.False, "the node refuses it");
            Assert.That(error, Does.Contain(reason), "the node names the field");
            Assert.That(Rules(f).Mismatch(Body(n), f), Does.Contain(reason), "derivation and the attester name the same field");
        }
    }

    [Test]
    public void FirstBlock_BaseFeeWithDenominator8_Rejected()
    {
        BlockHeader f = Fork(gasUsed: Target + 1_000_000);
        BlockHeader n = Rules(f).Build(f, Beneficiary, [], Keccak.Zero).Header;
        Complete(n).BaseFeePerGas = ForkBaseFee + ForkBaseFee * 1_000_000 / Target / 8;
        n.Hash = n.CalculateHash();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validator(f).Validate(n, f, false, out string? error), Is.False, "the node refuses Ethereum's denominator");
            Assert.That(error, Does.Contain("InvalidBaseFeePerGas"), "the base fee check names the field");
            Assert.That(Rules(f).Mismatch(Body(n), f), Does.Contain("base fee"), "derivation and the attester refuse it");
        }
    }

    [Test]
    public void FirstBlock_WrongParentHash_Rejected()
    {
        BlockHeader f = Fork();
        BlockHeader sibling = Fork(extraData: [7]);
        BlockHeader n = Rules(f).Build(f, Beneficiary, [], Keccak.Zero).Header;
        Complete(n).ParentHash = sibling.Hash;
        n.Hash = n.CalculateHash();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validator(f).Validate(n, sibling, false, out string? error), Is.False, "a child of another block at F is no first era block");
            Assert.That(error, Does.Contain("not the fork block"), "the node names the parent");
            Assert.That(Rules(f).Mismatch(Body(n), sibling), Does.Contain("not the fork block"), "derivation and the attester name the parent");
        }
    }

    [TestCase(false, TestName = "BadBloom")]
    [TestCase(true, TestName = "AccessListHash")]
    public void FirstBlock_BadBloomOrAccessListHash_StillRejected(bool accessListHash)
    {
        BlockHeader f = Fork(excessBlobGas: 10 * Eip4844Constants.GasPerBlob);
        BlockHeader n = Rules(f).Build(f, Beneficiary, [], Keccak.Zero).Header;
        Complete(n);
        if (accessListHash) n.BlockAccessListHash = Keccak.Compute("access list");
        else n.Bloom = Bloom.ZeroLength;
        n.Hash = n.CalculateHash();

        bool valid = Validator(f).Validate(n, f, false, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid, Is.False, "the gas limit jump and the blob gas reset skip nothing else");
            Assert.That(error, Does.Contain(accessListHash ? "BlockLevelAccessListHashNotEnabled" : "InvalidLogsBloom"), "the later header checks still run");
        }
    }

    [TestCase(0, true, TestName = "EraGasLimit")]
    [TestCase(1, false, TestName = "OneAbove")]
    [TestCase(-1, false, TestName = "OneBelow")]
    public void SecondBlock_GasLimitJump_Rejected(int offset, bool valid)
    {
        BlockHeader f = Fork();
        BlockHeader n = Sealed(Rules(f).Build(f, Beneficiary, [], Keccak.Zero).Header);
        BlockHeader second = Rules(f).Build(n, Beneficiary, [], Keccak.Zero).Header;
        Complete(second).GasLimit = (ulong)((long)ForkChainFixture.EraGasLimit + offset);
        second.Hash = second.CalculateHash();

        bool accepted = Validator(f).Validate(second, n, false, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(accepted, Is.EqualTo(valid), error);
            Assert.That(error, valid ? Is.Null : Does.Contain("gas limit"), "the era gas limit is exact after the first era block");
        }
    }

    public static IEnumerable<TestCaseData> SecondBlockFaults()
    {
        yield return SecondFault("NonzeroPrevRandao", static n => n.MixHash = ForkChainFixture.PrevRandao, "prevRandao", "prevRandao");
        yield return SecondFault("NonzeroBeaconRoot", static n => n.ParentBeaconBlockRoot = Keccak.Compute("beacon"), "parent beacon block root", "parent beacon block root");
        yield return SecondFault("NonemptyWithdrawalsRoot", static n => n.WithdrawalsRoot = Keccak.Compute("withdrawals"), "withdrawals root", "withdrawals root");
        yield return SecondFault("NonemptyRequestsHash", static n => n.RequestsHash = Keccak.Compute("requests"), "requests hash", "requests hash");
        yield return SecondFault("Difficulty", static n => n.Difficulty = 1, "proof-of-work fields", "proof-of-work fields");
        yield return SecondFault("ExcessBlobGas", static n => n.ExcessBlobGas = Eip4844Constants.GasPerBlob, "HeaderExcessBlobGasMismatch", null);
    }

    [TestCaseSource(nameof(SecondBlockFaults))]
    public void SecondBlock_Fault_Rejected(Action<BlockHeader> fault, string nodeReason, string? settlementReason)
    {
        BlockHeader f = Fork();
        BlockHeader n = Sealed(Rules(f).Build(f, Beneficiary, [], Keccak.Zero).Header);
        BlockHeader second = Rules(f).Build(n, Beneficiary, [], Keccak.Zero).Header;
        fault(Complete(second));
        second.Hash = second.CalculateHash();

        bool valid = Validator(f).Validate(second, n, false, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid, Is.False, "the node refuses it");
            Assert.That(error, Does.Contain(nodeReason), "the node names the field");
            if (settlementReason is not null)
                Assert.That(Rules(f).Mismatch(Body(second), n), Does.Contain(settlementReason), "derivation and the attester refuse the same field");
        }
    }

    [Test]
    public void EraBlock_ChildOfUnvalidatedOffGridParent_Rejected()
    {
        BlockHeader f = Fork();
        BlockHeader n = Sealed(Rules(f).Build(f, Beneficiary, [], Keccak.Zero).Header);
        BlockHeader offGrid = Rules(f).Build(n, Beneficiary, [], Keccak.Zero).Header;
        Complete(offGrid).Timestamp += ForkChainFixture.BlockTimeSeconds;
        offGrid.Hash = offGrid.CalculateHash();
        BlockHeader child = Sealed(Rules(f).Build(offGrid, Beneficiary, [], Keccak.Zero).Header);

        bool valid = Validator(f).Validate(child, offGrid, false, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(child.Timestamp, Is.EqualTo(offGrid.Timestamp + ForkChainFixture.BlockTimeSeconds), "precondition: the child follows its parent by the block time");
            Assert.That(valid, Is.False, "an era block carries its slot's timestamp, whatever its parent carries");
            Assert.That(error, Does.Contain("not its slot's"), "the era grid check names the field");
            Assert.That(Rules(f).Mismatch(Body(child), offGrid), Does.Contain("not its slot's"), "derivation and the attester refuse it too");
        }
    }

    [Test]
    public void OrphanedEraHeader_OffItsSlot_Rejected()
    {
        BlockHeader f = Fork();
        BlockHeader n = Sealed(Rules(f).Build(f, Beneficiary, [], Keccak.Zero).Header);
        BlockHeader offGrid = Rules(f).Build(n, Beneficiary, [], Keccak.Zero).Header;
        Complete(offGrid).Timestamp += ForkChainFixture.BlockTimeSeconds;
        offGrid.Hash = offGrid.CalculateHash();

        bool valid = Validator(f).ValidateOrphaned(offGrid, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid, Is.False, "an orphaned era header still carries its slot's timestamp");
            Assert.That(error, Does.Contain("not its slot's"), "the era grid check needs no parent");
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void OrphanedHeader_ValidatedWithoutParent(bool eraBlock)
    {
        BlockHeader f = Fork();
        BlockHeader header = eraBlock ? Sealed(Rules(f).Build(f, Beneficiary, [], Keccak.Zero).Header) : f;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validator(f, Always.Invalid).ValidateOrphaned(header, out _), Is.EqualTo(eraBlock), "only a header at or below F goes to the legacy validator");
            Assert.That(Validator(f, Always.Valid).ValidateOrphaned(header, out string? error), Is.True, error);
        }
    }

    [Test]
    public void EraHeader_TotalDifficulty_NotChecked()
    {
        BlockHeader f = Fork();
        f.TotalDifficulty = 1_000;
        BlockHeader n = Sealed(Rules(f).Build(f, Beneficiary, [], Keccak.Zero).Header);
        n.TotalDifficulty = 999;

        Assert.That(Validator(f).Validate(n, f, false, out string? error), Is.True, $"an era header is a proof-of-stake header, whose total difficulty is not checked: {error}");
    }

    [TestCase(0, TestName = "ParentIsNotF")]
    [TestCase(1, TestName = "ParentHashIsNotF")]
    [TestCase(2, TestName = "HeightIsNotN")]
    public void FirstBlock_ParentClauses_EachRejected(int clause)
    {
        BlockHeader f = Fork();
        BlockHeader sibling = Fork(extraData: [7]);
        BlockHeader n = Sealed(Rules(f).Build(f, Beneficiary, [], Keccak.Zero).Header);
        BlockHeader parent = clause == 0 ? sibling : f;
        if (clause == 1) n.ParentHash = sibling.Hash;
        if (clause == 2) n.Number = N + 1;

        Assert.That(ForkFirstBlock.Mismatch(n, parent, ChainRules(f).Fork!, Specs(f).GetSpec(n), ForkChainFixture.EraGasLimit),
            Does.Contain(clause == 2 ? "not the first era block" : "not the fork block"), "each parent clause refuses the block on its own");
    }

    [Test]
    public void FirstBlock_Withdrawals_Rejected()
    {
        BlockHeader f = Fork();
        BlockHeader n = Sealed(Rules(f).Build(f, Beneficiary, [], Keccak.Zero).Header);
        Block withdrawing = new(n, [], [], [Build.A.Withdrawal.WithAmount(1).TestObject]);

        Assert.That(Rules(f).Mismatch(withdrawing, f), Does.Contain("withdrawals"), "derivation and the attester refuse a first era block with withdrawals");
    }

    [TestCase(0, true, TestName = "OnTheSlot")]
    [TestCase(2, false, TestName = "LaterSlot")]
    public void SecondBlock_TimestampOffItsSlot_Rejected(int offset, bool valid)
    {
        BlockHeader f = Fork();
        BlockHeader n = Sealed(Rules(f).Build(f, Beneficiary, [], Keccak.Zero).Header);
        BlockHeader second = Rules(f).Build(n, Beneficiary, [], Keccak.Zero).Header;
        Complete(second).Timestamp = S0 + ForkChainFixture.BlockTimeSeconds + (ulong)offset;
        second.Hash = second.CalculateHash();

        bool accepted = Validator(f).Validate(second, n, false, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(accepted, Is.EqualTo(valid), error);
            Assert.That(error, valid ? Is.Null : Does.Contain("timestamp"), "an era block carries its slot's timestamp, the parent's plus the block time");
        }
    }

    [Test]
    public void ForkBlock_GasLimitJump_LegacyRulesStillApply()
    {
        BlockHeader f = Fork();
        BlockHeader parent = Build.A.BlockHeader.WithNumber(ForkChainFixture.ForkNumber - 1).WithGasLimit(ForkGasLimit).WithDifficulty(0).TestObject;
        BlockHeader jumped = Build.A.BlockHeader.WithParent(parent).WithGasLimit(ForkChainFixture.EraGasLimit).WithDifficulty(0)
            .WithTimestamp(parent.Timestamp + 5).TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validator(f, Legacy(f)).Validate(jumped, parent, false, out string? error), Is.False, "a block at F keeps the parent bound");
            Assert.That(error, Is.EqualTo(BlockErrorMessages.InvalidGasLimit), "the legacy validator decides it");
            Assert.That(Validator(f).Validate(jumped, parent, false, out string? ownError), Is.False, "without a legacy validator, a block at F still keeps the parent bound");
            Assert.That(ownError, Is.EqualTo(BlockErrorMessages.InvalidGasLimit), "the Ethereum gas limit rule decides it");
            Assert.That(Validator(f, Always.Valid).Validate(jumped, parent, false, out _), Is.True, "the legacy validator's verdict stands for a block at F");
            Assert.That(Validator(f, Always.Invalid).Validate(f, parent, false, out _), Is.False, "the fork validator never judges a block at F itself");
        }
    }

    private static TestCaseData SecondFault(string name, Action<BlockHeader> fault, string nodeReason, string? settlementReason) =>
        new TestCaseData(fault, nodeReason, settlementReason).SetName($"SecondBlock_Fault_Rejected({name})");

    private static TestCaseData Fault(string name, Action<BlockHeader, BlockHeader> fault, string reason) =>
        new TestCaseData(fault, reason).SetName($"FirstBlock_Fault_Rejected({name})");

    private static BlockHeader Fork(ulong gasUsed = Target, ulong excessBlobGas = 0, ulong blobGasUsed = 0, byte[]? extraData = null) =>
        Build.A.BlockHeader.WithNumber(ForkChainFixture.ForkNumber).WithGasLimit(ForkGasLimit).WithGasUsed(gasUsed).WithBaseFee(ForkBaseFee)
            .WithTimestamp(S0 - 7).WithMixHash(ForkChainFixture.PrevRandao).WithDifficulty(0).WithNonce(0).WithExtraData(extraData ?? [])
            .WithBlobGasUsed(blobGasUsed).WithExcessBlobGas(excessBlobGas).WithParentBeaconBlockRoot(Keccak.Compute("legacy beacon root"))
            .WithWithdrawalsRoot(Keccak.EmptyTreeHash).WithRequestsHash(ExecutionRequestExtensions.EmptyRequestsHash).TestObject;

    private static EezChainRules ChainRules(BlockHeader f) => ForkChainFixture.Rules(f, S0);

    private static ISpecProvider Specs(BlockHeader f) => new EezSpecProvider(new TestSpecProvider(Prague.Instance), ChainRules(f));

    private static ForkHeaderRules Rules(BlockHeader f) => new(Specs(f), ChainRules(f));

    private static ForkHeaderValidator Validator(BlockHeader f, IHeaderValidator? legacy = null) =>
        new(Build.A.BlockTree().OfChainLength(1).TestObject, Always.Valid, Specs(f), LimboLogs.Instance, ChainRules(f), legacy);

    private static HeaderValidator Legacy(BlockHeader f) => new(Build.A.BlockTree().OfChainLength(1).TestObject, Always.Valid, Specs(f), LimboLogs.Instance);

    private static BlockHeader Complete(BlockHeader header)
    {
        header.StateRoot = Keccak.EmptyTreeHash;
        header.ReceiptsRoot = Keccak.EmptyTreeHash;
        header.TxRoot = Keccak.EmptyTreeHash;
        header.Bloom = Bloom.Empty;
        header.BlobGasUsed = 0;
        header.WithdrawalsRoot = Keccak.EmptyTreeHash;
        header.RequestsHash = ExecutionRequestExtensions.EmptyRequestsHash;
        return header;
    }

    private static BlockHeader Sealed(BlockHeader header)
    {
        Complete(header).Hash = header.CalculateHash();
        return header;
    }

    private static Block Body(BlockHeader header) => new(header, [], [], []);
}
