// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>A verifier precompile's verdict, reached once on pool admission, settles the claim again on block import.</summary>
public partial class FrameTxProcessorTests
{
    [Test]
    public void Execute_LeanClaimVerifiedOnAdmission_IsNotVerifiedAgainOnImport()
    {
        CountingLeanSphincsVerifier backend = new();
        LeanSphincsVerifierPrecompile lean = new(backend);
        EthereumTransactionProcessor processor = BuildProcessor(_stateProvider, WithVerifier(_stateProvider, lean));
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 0, LeanProof(), SelfVerifyFrame());

        bool admitted = FrameTxProofVerifier.VerifyPrecompileClaims(tx, Spec, preempt: null, out _, out string? error,
            address => address == Eip8141Constants.LeanSphincsVerifierAddress ? lean : FrameTxProofVerifier.GetVerifierPrecompile(address));
        TransactionResult result = Process(processor, tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(admitted, Is.True, error);
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(backend.Calls, Is.EqualTo(1), "import settles the claim from the admission's verdict");
        }
    }

    /// <summary>A traced claim settled from the cache charges and records exactly what the verification it skips did.</summary>
    [Test]
    public void Execute_TracedLeanClaimSettledFromTheCache_ChargesAndRecordsAsTheVerification()
    {
        CountingLeanSphincsVerifier backend = new();
        TracedAccessWorldState tracedState = new(_stateProvider, false);
        EthereumTransactionProcessor processor = BuildProcessor(tracedState, WithVerifier(tracedState, new LeanSphincsVerifierPrecompile(backend)));
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));

        (ulong missGas, BlockAccessListAtIndex missBal) = ProcessTraced(nonce: 0);
        (ulong hitGas, BlockAccessListAtIndex hitBal) = ProcessTraced(nonce: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(backend.Calls, Is.EqualTo(1), "the second claim is settled from the cache");
            Assert.That(hitGas, Is.EqualTo(missGas));
            Assert.That(missBal.GetAccountChanges(Eip8141Constants.LeanSphincsVerifierAddress), Is.Not.Null);
            Assert.That(hitBal.GetAccountChanges(Eip8141Constants.LeanSphincsVerifierAddress), Is.Not.Null,
                "the verifier's access is recorded on a hit as on a miss");
        }

        (ulong Gas, BlockAccessListAtIndex Bal) ProcessTraced(ulong nonce)
        {
            BlockAccessListAtIndex bal = new();
            tracedState.SetGeneratingBlockAccessList(bal);
            Transaction tx = FrameTx(nonce, LeanProof(), SelfVerifyFrame());
            GethLikeTxMemoryTracer tracer = new(tx, GethTraceOptions.Default);
            TransactionResult result = Process(processor, tx, tracer: tracer);
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            return (tracer.BuildResult().Gas, bal);
        }
    }

    [Test]
    public void LeanSphincsVerifier_RunTwice_VerifiesAgainOnlyARejectedInput([Values] bool accepted)
    {
        CountingLeanSphincsVerifier backend = new() { Accepts = accepted };
        LeanSphincsVerifierPrecompile lean = new(backend);
        byte[] input = FrameTxTestFrames.ProofData(TestItem.KeccakA.Bytes, TestItem.KeccakB.Bytes, new byte[Eip8141Constants.LeanSphincsSignatureSize]);

        bool first = lean.Run(input, Spec);
        bool second = lean.Run(input, Spec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.EqualTo(accepted));
            Assert.That(second, Is.EqualTo(accepted));
            Assert.That(backend.Calls, Is.EqualTo(accepted ? 1 : 2), "only an accepted input is remembered");
        }
    }

    private static TxFrame LeanProof() =>
        FrameTxTestFrames.Proof(Eip8141Constants.LeanSphincsVerifierAddress, TestItem.KeccakA.Bytes, TestItem.KeccakB.Bytes,
            new byte[Eip8141Constants.LeanSphincsSignatureSize], Eip8038Constants.WarmAccess + Eip8141Constants.LeanSphincsVerifierGasCost);

    private static CacheCodeInfoRepository WithVerifier(IWorldState state, LeanSphincsVerifierPrecompile lean)
    {
        Dictionary<AddressAsKey, CodeInfo> precompiles = new(new EthereumPrecompileProvider().GetPrecompiles())
        {
            [Eip8141Constants.LeanSphincsVerifierAddress] = new(lean)
        };
        return new CacheCodeInfoRepository(state, new FixedPrecompileProvider(precompiles.ToFrozenDictionary()), new StaticCodeCache(16));
    }

    private sealed class CountingLeanSphincsVerifier : ILeanSphincsVerifier
    {
        public bool Accepts { get; init; } = true;

        public int Calls { get; private set; }

        public bool Verify(in ValueHash256 publicKey, in ValueHash256 message, ReadOnlySpan<byte> signature)
        {
            Calls++;
            return Accepts;
        }
    }
}
