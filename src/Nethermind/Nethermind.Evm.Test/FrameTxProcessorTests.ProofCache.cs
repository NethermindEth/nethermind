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
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>A protocol verifier's verdict, reached once on pool admission, settles the claim again on block import.</summary>
public partial class FrameTxProcessorTests
{
    [Test]
    public void Execute_LeanClaimVerifiedOnAdmission_IsNotVerifiedAgainOnImport()
    {
        CountingLeanSphincsVerifier backend = new();
        LeanSphincsProtocolVerifier lean = new(backend);
        EthereumTransactionProcessor processor = BuildProcessor(_stateProvider, WithVerifier(_stateProvider, lean));
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 0, LeanProof(), SelfVerifyFrame());

        bool admitted = FrameTxProofVerifier.VerifyProtocolVerifierClaims(tx, Spec, preempt: null, out _, out string? error,
            address => address == Eip8141Constants.LeanSphincsVerifierAddress ? lean : FrameTxProofVerifier.GetProtocolVerifier(address));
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
        EthereumTransactionProcessor processor = BuildProcessor(tracedState, WithVerifier(tracedState, new LeanSphincsProtocolVerifier(backend)));
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));

        (ulong missGas, BlockAccessListAtIndex missBal) = ProcessTraced(nonce: 0);
        (ulong hitGas, BlockAccessListAtIndex hitBal) = ProcessTraced(nonce: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(backend.Calls, Is.EqualTo(1), "the second claim is settled from the cache");
            Assert.That(hitGas, Is.EqualTo(missGas));
            Assert.That(missBal.GetAccountChanges(Eip8141Constants.LeanSphincsVerifierAddress), Is.Null);
            Assert.That(hitBal.GetAccountChanges(Eip8141Constants.LeanSphincsVerifierAddress), Is.Null,
                "a protocol verifier enters the BAL on neither a hit nor a miss");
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
        LeanSphincsProtocolVerifier lean = new(backend);
        byte[] input = FrameTxTestFrames.LeanSphincsProofData(TestItem.KeccakB.Bytes);

        bool first = lean.Run(input, Spec);
        bool second = lean.Run(input, Spec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.EqualTo(accepted));
            Assert.That(second, Is.EqualTo(accepted));
            Assert.That(backend.Calls, Is.EqualTo(accepted ? 1 : 2), "only an accepted input is remembered");
        }
    }

    /// <summary>A verdict reached on a sig-hash claim's parts, as pool admission and import pass them, is the one
    /// <see cref="IPrecompile.Run"/> finds for the resolved input; a change to the key, the msg or a proof byte misses it.</summary>
    [TestCase(-1, true, 0, TestName = "LeanSphincsVerifier_SigHashClaimVerifiedOnItsParts_HitByTheResolvedInput")]
    [TestCase(0, false, 0, TestName = "LeanSphincsVerifier_SigHashClaimVerifiedOnItsParts_RejectedForAnotherKeyLength")]
    [TestCase(TxFrame.ClaimHeaderLength, true, 1, TestName = "LeanSphincsVerifier_SigHashClaimVerifiedOnItsParts_MissedByAnotherKey")]
    [TestCase(TxFrame.ClaimHeaderLength + Eip8141Constants.LeanSphincsPublicKeySize, true, 1,
        TestName = "LeanSphincsVerifier_SigHashClaimVerifiedOnItsParts_MissedByAnotherMsg")]
    [TestCase(TxFrame.ClaimHeaderLength + Eip8141Constants.LeanSphincsPublicKeySize + Eip8141Constants.LeanSphincsMessageSize, true, 1,
        TestName = "LeanSphincsVerifier_SigHashClaimVerifiedOnItsParts_MissedByAnotherProofByte")]
    public void LeanSphincsVerifier_SigHashClaimVerifiedOnItsParts_IsHitOnlyByTheSameClaim(int changedByte, bool holds, int verifications)
    {
        CountingLeanSphincsVerifier backend = new();
        LeanSphincsProtocolVerifier lean = new(backend);
        Transaction tx = FrameTx(nonce: 0, FrameTxTestFrames.LeanSphincsProof(default), SelfVerifyFrame());
        TxFrame frame = tx.Frames![0];
        byte[] sigHash = new byte[FrameTxSigHash.WideLength];
        FrameTxSigHash.Compute(tx, sigHash);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.ProvesSigHash, Is.True);
            Assert.That(lean.Verify(frame.GetProofKey(), sigHash, frame.Proof.Span, in frame.ProofDigest.ValueHash256, Spec), Is.True);
        }

        byte[] input = frame.Data.ToArray();
        sigHash.CopyTo(input.AsSpan(TxFrame.ClaimHeaderLength + Eip8141Constants.LeanSphincsPublicKeySize));
        if (changedByte >= 0) input[changedByte] ^= 1;
        int calls = backend.Calls;

        bool result = lean.Run(input, Spec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(holds));
            Assert.That(backend.Calls - calls, Is.EqualTo(verifications));
        }
    }

    private static TxFrame LeanProof() => FrameTxTestFrames.LeanSphincsProof(TestItem.KeccakB.Bytes);

    private static CacheCodeInfoRepository WithVerifier(IWorldState state, LeanSphincsProtocolVerifier lean)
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

        public bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
        {
            Calls++;
            return Accepts;
        }
    }
}
