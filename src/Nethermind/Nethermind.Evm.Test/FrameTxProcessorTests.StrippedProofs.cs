// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

public partial class FrameTxProcessorTests
{
    /// <summary>A stripped proof frame holds only once its block's EIP-8288 proof covers it, without running its verifier,
    /// and is charged its full limit either way.</summary>
    [Test]
    public void Execute_StrippedProofFrame_HoldsOnlyWhenTheBlockProofCoversIt([Values] bool aggregated)
    {
        Dictionary<AddressAsKey, CodeInfo> precompiles = new(new EthereumPrecompileProvider().GetPrecompiles())
        {
            [Eip8141Constants.LeanSphincsVerifierAddress] = new(new LeanSphincsProtocolVerifier(new FaultingLeanSphincsVerifier()))
        };
        EthereumTransactionProcessor processor = BuildProcessor(_stateProvider,
            new CacheCodeInfoRepository(_stateProvider, new FixedPrecompileProvider(precompiles.ToFrozenDictionary()), new StaticCodeCache(16)));
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        TxFrame stripped = Eip8288Dependencies.Strip(FrameTxTestFrames.Proof(Eip8141Constants.LeanSphincsVerifierAddress, TestItem.KeccakA.Bytes,
            TestItem.KeccakB.Bytes, new byte[Eip8141Constants.LeanSphincsSignatureSize], Eip8288Dependencies.StrippedFrameMinGas));
        stripped.IsProofAggregated = aggregated;
        Transaction tx = FrameTx(nonce: 0, stripped, SelfVerifyFrame());

        TransactionResult result = Process(processor, tx);

        if (aggregated) Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        else AssertProofClaimDoesNotHold(result);
    }

    /// <summary>A proof frame records the same block access list entries and gas whether its proof is inline or stripped,
    /// so a block a builder strips after executing it matches the block a validator executes.</summary>
    [Test]
    public void Execute_ProofFrame_RecordsTheSameAccessAndGasInlineOrStripped()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        TxFrame inline = FrameTxTestFrames.Proof(Eip8141Constants.LeanSphincsVerifierAddress, TestItem.KeccakA.Bytes,
            TestItem.KeccakB.Bytes, new byte[Eip8141Constants.LeanSphincsSignatureSize], Eip8288Dependencies.StrippedFrameMinGas);
        TxFrame stripped = Eip8288Dependencies.Strip(inline);
        stripped.IsProofAggregated = true;

        (bool inlineRead, ulong inlineGas) = ExecuteTraced(FrameTx(nonce: 0, inline, SelfVerifyFrame()));
        (bool strippedRead, ulong strippedGas) = ExecuteTraced(FrameTx(nonce: 1, stripped, SelfVerifyFrame()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(inlineRead, Is.False, "precondition: a protocol verifier enters no block access list");
            Assert.That(strippedRead, Is.EqualTo(inlineRead));
            Assert.That(strippedGas, Is.EqualTo(inlineGas));
        }
    }

    /// <returns>Whether the block access list records the leanSPHINCS verifier, and the gas <paramref name="tx"/> spent.</returns>
    private (bool VerifierRead, ulong Gas) ExecuteTraced(Transaction tx)
    {
        Dictionary<AddressAsKey, CodeInfo> precompiles = new(new EthereumPrecompileProvider().GetPrecompiles())
        {
            [Eip8141Constants.LeanSphincsVerifierAddress] = new(new LeanSphincsProtocolVerifier(new AcceptingLeanSphincsVerifier()))
        };
        TracedAccessWorldState tracedState = new(_stateProvider, parallel: false);
        tracedState.SetGeneratingBlockAccessList(new BlockAccessListAtIndex());
        EthereumTransactionProcessor processor = BuildProcessor(tracedState,
            new CacheCodeInfoRepository(tracedState, new FixedPrecompileProvider(precompiles.ToFrozenDictionary()), new StaticCodeCache(16)));
        Block block = Build.A.Block.WithNumber(1).WithBaseFeePerGas(0).WithBeneficiary(Beneficiary).WithTransactions(tx).WithGasLimit(30_000_000).TestObject;

        TransactionResult result = processor.Execute(tx, new BlockExecutionContext(block.Header, Spec), NullTxTracer.Instance);

        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        return (tracedState.GetGeneratingBlockAccessList()!.GetAccountChanges(Eip8141Constants.LeanSphincsVerifierAddress) is not null, tx.SpentGas);
    }

    private sealed class AcceptingLeanSphincsVerifier : ILeanSphincsVerifier
    {
        public bool Verify(in ValueHash256 publicKey, in ValueHash256 message, ReadOnlySpan<byte> signature) => true;
    }
}
