// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Consensus.Stateless;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.ExecutionRequest;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Stateless;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class EezBlockValidatorTests
{
    private readonly EezBlockValidator _validator = new(Always.Valid, Always.Valid, Always.Valid, new TestSpecProvider(Osaka.Instance), LimboLogs.Instance);
    private readonly Rollup0NativeBlockValidator _rollup0 = new(Always.Valid, Always.Valid, Always.Valid, new TestSpecProvider(Osaka.Instance), LimboLogs.Instance, EezChainRules.Rollup0);

    [TestCaseSource(nameof(RejectedBlocks))]
    public void Validate_BlockBreakingAnEezRule_IsRejectedByThatRule(Block block, bool bodyOnly, string expected, string reason)
    {
        (bool isValid, string? error) = bodyOnly
            ? (_validator.ValidateBodyAgainstHeader(block.Header, block.Body, out string? bodyError), bodyError)
            : (_validator.ValidateOrphanedBlock(block, out string? blockError), blockError);
        Assert.That((isValid, error), Is.EqualTo((false, expected)), $"{reason}; the rule, not another check, rejects the block");
    }

    private static TestCaseData[] RejectedBlocks() =>
    [
        new(Build.A.Block.WithNumber(1).WithTransactions(Build.A.Transaction.WithShardBlobTxTypeAndFields().SignedAndResolved().TestObject).WithWithdrawals(0).TestObject,
            false, EezBlockValidator.BlobTransactionNotAllowed, "EEZ L2 blocks carry no blob transactions") { TestName = "ValidateOrphanedBlock_WithBlobTransaction_IsInvalid" },
        new(Build.A.Block.WithNumber(1).WithTransactions(new Transaction { Type = TxType.FrameTx, BlobVersionedHashes = [new byte[32]] }).WithWithdrawals(0).TestObject,
            false, EezBlockValidator.BlobTransactionNotAllowed, "blobs are rejected whatever transaction type carries them")
            { TestName = "ValidateOrphanedBlock_WithFrameTransactionCarryingBlobs_IsInvalid" },
        new(Build.A.Block.WithNumber(1).WithBlobGasUsed(0).WithExcessBlobGas(0).WithWithdrawals(1).TestObject,
            false, EezBlockValidator.WithdrawalsNotAllowed, "beacon withdrawals would mint L2 ether outside system transactions")
            { TestName = "ValidateOrphanedBlock_WithWithdrawals_IsInvalid" },
        new(Build.A.Block.WithNumber(1).WithBlobGasUsed(0).WithExcessBlobGas(0).WithWithdrawals(1).TestObject,
            true, EezBlockValidator.WithdrawalsNotAllowed, "bodies fetched for a known header follow the same withdrawal rule")
            { TestName = "ValidateBodyAgainstHeader_WithWithdrawals_IsInvalid" },
    ];

    [TestCase("L", false, "block ends inside an outbound load/user group", TestName = "ValidateOrphanedBlock_Rollup0BlockEndingAfterALoad_IsInvalid")]
    [TestCase("L", true, "block ends inside an outbound load/user group", TestName = "ValidateBodyAgainstHeader_Rollup0BlockEndingAfterALoad_IsInvalid")]
    [TestCase("LD", false, "native load must be followed immediately by its user transaction", TestName = "ValidateOrphanedBlock_Rollup0LoadFollowedByADelivery_IsInvalid")]
    [TestCase("S", false, "An ordinary Rollup0 transaction cannot use the system sender.", TestName = "ValidateOrphanedBlock_Rollup0OrdinaryTransactionFromTheSystemSender_IsInvalid")]
    [TestCase("S", true, "An ordinary Rollup0 transaction cannot use the system sender.", TestName = "ValidateBodyAgainstHeader_Rollup0OrdinaryTransactionFromTheSystemSender_IsInvalid")]
    [NonParallelizable]
    public void Validate_Rollup0BlockBreakingANativeGroupRule_IsInvalid(string layout, bool bodyOnly, string expected)
    {
        using NativeDecoderScope decoder = new(EezChainRules.Rollup0);
        Block block = Build.A.Block.WithNumber(1).WithBlobGasUsed(0).WithExcessBlobGas(0).WithTransactions(Rollup0Layout(layout)).WithWithdrawals(0).TestObject;
        (bool isValid, string? error) = bodyOnly
            ? (_rollup0.ValidateBodyAgainstHeader(block.Header, block.Body, out string? bodyError), bodyError)
            : (_rollup0.ValidateOrphanedBlock(block, out string? blockError), blockError);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(isValid, Is.False, "the native group rule rejects the block");
        Assert.That(error, Does.Contain(expected));
    }

    [Test]
    [NonParallelizable]
    public void ValidateOrphanedBlock_Rollup0LoadFollowedByItsUser_IsValid()
    {
        using NativeDecoderScope decoder = new(EezChainRules.Rollup0);
        Block block = Build.A.Block.WithNumber(1).WithBlobGasUsed(0).WithExcessBlobGas(0).WithTransactions(Rollup0Layout("LUD")).WithWithdrawals(0).TestObject;
        Assert.That(_rollup0.ValidateOrphanedBlock(block, out string? error), Is.True, $"a complete load/user group and a delivery are valid, got: {error}");
    }

    private static Transaction[] Rollup0Layout(string layout) => Array.ConvertAll(layout.ToCharArray(), static c => c switch
    {
        'L' => SystemTransactions.Native(1, data: Bytes.FromHexString(EezCalldata.LoadExecutionTableSelector.ToString("x8"))),
        'D' => SystemTransactions.Native(1, data: Bytes.FromHexString(EezCalldata.ExecuteIncomingCrossChainCallSelector.ToString("x8"))),
        'S' => Build.A.Transaction.WithSenderAddress(Address.SystemUser).TestObject,
        _ => Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyA).TestObject,
    });

    [Test]
    public void ValidateOrphanedBlock_WithEmptyWithdrawalsAndNoBlobs_IsValid()
    {
        Block block = Build.A.Block.WithNumber(1).WithBlobGasUsed(0).WithExcessBlobGas(0).WithTransactions(Build.A.Transaction.SignedAndResolved().TestObject).WithWithdrawals(0).TestObject;
        Assert.That(_validator.ValidateOrphanedBlock(block, out string? error), Is.True, $"an EEZ block with an empty withdrawal list is valid, got: {error}");
    }

    [TestCase("beacon")]
    [TestCase("requests")]
    [TestCase("difficulty")]
    [TestCase("nonce")]
    [TestCase("ommers")]
    public void Validate_L2OnlyProfile_RejectsConsensusClaims(string change)
    {
        EezBlockValidator validator = new(Always.Valid, Always.Valid, Always.Valid, new TestSpecProvider(Osaka.Instance), LimboLogs.Instance,
            EezChainRules.Rollup0.WithoutConsensusLayerCalls());
        Block block = L2ProfileBlock();
        Assert.That(validator.ValidateOrphanedBlock(block, out _), Is.True, "precondition: the unmodified L2 profile is accepted");
        Claim(block, change);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(validator.ValidateOrphanedBlock(block, out string? error), Is.False);
        Assert.That(error, Is.EqualTo(EezBlockValidator.ConsensusLayerFieldsNotAllowed));
        Assert.That(validator.ValidateBodyAgainstHeader(block.Header, block.Body, out string? bodyError), Is.False);
        Assert.That(bodyError, Is.EqualTo(error));
    }

    [TestCase("beacon")]
    [TestCase("requests")]
    public void StatelessEnvironment_RejectsConsensusClaims(string change)
    {
        EezStatelessExecutor executor = new(new TestSpecProvider(Osaka.Instance), EezChainRules.Rollup0.WithoutConsensusLayerCalls(), LimboLogs.Instance);
        using Witness witness = new() { Codes = new ArrayPoolList<byte[]>(0), State = new ArrayPoolList<byte[]>(0), Keys = new ArrayPoolList<byte[]>(0), Headers = new ArrayPoolList<byte[]>(0) };
        StatelessBlockProcessingEnv environment = executor.CreateEnvironment(witness);
        Block block = L2ProfileBlock();
        Claim(block, change);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(environment.BlockValidator.ValidateBodyAgainstHeader(block.Header, block.Body, out string? error), Is.False);
        Assert.That(error, Is.EqualTo(EezBlockValidator.ConsensusLayerFieldsNotAllowed));
    }

    private static Block L2ProfileBlock()
    {
        Block block = Build.A.Block.WithNumber(1).WithBlobGasUsed(0).WithExcessBlobGas(0).WithWithdrawals(0).TestObject;
        (block.Header.Difficulty, block.Header.Nonce) = (0, 0);
        (block.Header.ParentBeaconBlockRoot, block.Header.RequestsHash) = (Keccak.Zero, ExecutionRequestExtensions.EmptyRequestsHash);
        return block;
    }

    private static void Claim(Block block, string change)
    {
        switch (change)
        {
            case "beacon": block.Header.ParentBeaconBlockRoot = Keccak.Compute("nonzero beacon root"); break;
            case "requests": block.Header.RequestsHash = Keccak.Compute("nonempty requests"); break;
            case "difficulty": block.Header.Difficulty = 1; break;
            case "nonce": block.Header.Nonce = 1; break;
            case "ommers": block.Header.UnclesHash = Keccak.Zero; break;
        }
    }
}
