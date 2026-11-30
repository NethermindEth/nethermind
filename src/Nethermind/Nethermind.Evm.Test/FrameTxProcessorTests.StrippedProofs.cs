// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Frozen;
using System.Collections.Generic;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.TransactionProcessing;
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
            [Eip8141Constants.LeanSphincsVerifierAddress] = new(new LeanSphincsVerifierPrecompile(new FaultingLeanSphincsVerifier()))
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
}
