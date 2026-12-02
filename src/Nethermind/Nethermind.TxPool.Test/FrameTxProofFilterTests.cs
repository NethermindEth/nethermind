// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm.Precompiles;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.Forks;
using Nethermind.TxPool.Filters;
using NSubstitute;
using NUnit.Framework;
using static Nethermind.Core.Test.Builders.FrameTxTestFrames;

namespace Nethermind.TxPool.Test;

/// <summary>The EIP-8141 acceptance step that evaluates the claims of precompile-verified proof frames before any
/// state is read.</summary>
// The cases assert against the shared rejection counter.
[NonParallelizable]
internal class FrameTxProofFilterTests
{
    /// <summary>The execution gas a proof frame needs to verify a P-256 signature: the warm access of its verifier
    /// precompile plus the precompile's cost.</summary>
    internal const ulong P256ProofGas = Eip8038Constants.WarmAccess + Eip8141Constants.P256VerifierGasCost;

    private static IEnumerable<TestCaseData> ProofCases()
    {
        static TestCaseData Case(string name, Func<Transaction> build, string? expectedError) =>
            new TestCaseData(build, expectedError).SetName($"Accept_{name}");

        yield return Case("ATransactionWithoutProofFramesPassesVacuously",
            static () => FrameTx(TestItem.AddressA, SelfVerify(PrefixFrameGas)), null);

        yield return Case("ASecp256k1ProofBySenderOverTheSignatureHashIsAdmissible",
            static () => Signed(TestItem.PrivateKeyA), null);

        yield return Case("ASecp256k1ProofOverAnExplicitDigestIsAdmissible",
            static () => FrameTx(TestItem.AddressA, DigestProof(TestItem.PrivateKeyB, 1), SelfVerify(PrefixFrameGas)), null);

        yield return Case("AP256ProofIsAdmissible",
            static () => FrameTx(TestItem.AddressA, P256DigestProof(1), SelfVerify(PrefixFrameGas)), null);

        yield return Case("ASenderProofAmongOtherPrecompileProofsIsAdmissible",
            static () => Signed(TestItem.PrivateKeyA, DigestProof(TestItem.PrivateKeyB, 1), P256DigestProof(2)), null);

        yield return Case("ASecp256k1ProofByAnotherKeyIsRejected",
            static () => Signed(TestItem.PrivateKeyB), FrameTxValidation.ProofClaimDoesNotHold);

        yield return Case("ASecp256k1ProofOfTheWrongLengthIsRejected",
            static () => FrameTx(TestItem.AddressA,
                Proof(Eip8141Constants.Secp256k1VerifierAddress, TestItem.AddressA.Bytes, default, new byte[Eip8141Constants.Secp256k1ProofLength - 1], Secp256k1ProofGas),
                SelfVerify(PrefixFrameGas)),
            FrameTxValidation.ProofClaimDoesNotHold);

        yield return Case("ALegacyRecoveryIdIsRejected",
            static () => WithProofByte(Signed(TestItem.PrivateKeyA), 0, static v => (byte)(v + 27)),
            FrameTxValidation.ProofClaimDoesNotHold);

        yield return Case("ATamperedSecp256k1ProofIsRejected",
            static () => WithProofByte(Signed(TestItem.PrivateKeyA), Eip8141Constants.Secp256k1ProofLength - 1, static b => (byte)(b ^ 1)),
            FrameTxValidation.ProofClaimDoesNotHold);

        yield return Case("ATamperedP256ProofIsRejected",
            static () => FrameTx(TestItem.AddressA, P256DigestProof(1, valid: false), SelfVerify(PrefixFrameGas)),
            FrameTxValidation.ProofClaimDoesNotHold);

        // The signature hash covers the frame list, so the pool must refuse a payload edited after signing.
        yield return Case("AFrameEditedAfterSigningIsRejected", static () =>
        {
            Transaction tx = Signed(TestItem.PrivateKeyA);
            tx.Frames![^1] = DefaultSelfVerify(0, PrefixFrameGas + 1);
            return tx;
        }, FrameTxValidation.ProofClaimDoesNotHold);

        // A precompile-verified frame pays its verifier's warm access and the precompile's gas from its own limit.
        yield return Case("ASecp256k1ProofFrameAtExactlyItsVerificationGasIsAdmissible",
            static () => SignedWithProof(TestItem.PrivateKeyA, Secp256k1Proof(TestItem.AddressA, Secp256k1ProofGas)), null);

        yield return Case("ASecp256k1ProofFrameOneGasBelowItsVerificationGasIsRejected",
            static () => SignedWithProof(TestItem.PrivateKeyA, Secp256k1Proof(TestItem.AddressA, Secp256k1ProofGas - 1)),
            FrameTxValidation.ProofClaimDoesNotHold);

        yield return Case("AP256ProofFrameOneGasBelowItsVerificationGasIsRejected",
            static () => FrameTx(TestItem.AddressA, P256DigestProof(1, gasLimit: P256ProofGas - 1), SelfVerify(PrefixFrameGas)),
            FrameTxValidation.ProofClaimDoesNotHold);

        // A contract verifier's claim depends on its code, so the filter leaves it to the validation-prefix simulation.
        yield return Case("AContractVerifiedProofIsLeftToSimulation",
            static () => FrameTx(TestItem.AddressA, ContractVerifiedProof(TestItem.AddressC), SelfVerify(PrefixFrameGas)), null);

        yield return Case("ASenderVerifiedProofIsLeftToSimulation",
            static () => FrameTx(TestItem.AddressA, ContractVerifiedProof(verifier: null), SelfVerify(PrefixFrameGas)), null);
    }

    [TestCaseSource(nameof(ProofCases))]
    public void Accept_EvaluatesPrecompileClaimsBeforeAdmission(Func<Transaction> build, string? expectedError)
    {
        Transaction tx = build();
        long before = Metrics.PendingTransactionsFrameTxProofInvalid;

        AcceptTxResult result = Accept(tx, out bool verified);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result == AcceptTxResult.Accepted, Is.EqualTo(expectedError is null), result.ToString());
            if (expectedError is not null)
            {
                // A claim that does not hold has a result of its own, so a relay classifies it without reading the message.
                Assert.That(result, Is.EqualTo(expectedError == FrameTxValidation.ProofClaimDoesNotHold
                    ? AcceptTxResult.FrameTxProofClaimDoesNotHold
                    : AcceptTxResult.Invalid));
                Assert.That(result.ToString(), Does.Contain(expectedError));
            }

            Assert.That(verified, Is.EqualTo(expectedError is null));
            Assert.That(Metrics.PendingTransactionsFrameTxProofInvalid,
                Is.EqualTo(expectedError is null ? before : before + 1));
        }
    }

    [Test]
    public void Accept_LeavesANonFrameTransactionAlone()
    {
        Transaction tx = Build.A.Transaction.WithType(TxType.EIP1559).WithSenderAddress(TestItem.AddressA).TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Accept(tx, out bool verified), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(verified, Is.True);
        }
    }

    // The poll runs before every evaluation but the first, so its count tracks the claims evaluated.
    [TestCase(-1, 2, TestName = "Accept_EvaluatesEveryClaimWhenAllHold")]
    [TestCase(0, 0, TestName = "Accept_StopsAtAFailingFirstClaim")]
    [TestCase(1, 1, TestName = "Accept_StopsAtAFailingSecondClaim")]
    [TestCase(2, 2, TestName = "Accept_EvaluatesUpToAFailingLastClaim")]
    public void Accept_EvaluatesClaimsInFrameOrder(int failing, int expectedPolls)
    {
        TxFrame[] frames =
        [
            DigestProof(TestItem.PrivateKeyB, 1),
            ContractVerifiedProof(TestItem.AddressC),
            DigestProof(TestItem.PrivateKeyC, 2),
            DigestProof(TestItem.PrivateKeyD, 3),
            SelfVerify(PrefixFrameGas),
        ];
        int[] claimFrames = [0, 2, 3];
        if (failing >= 0)
        {
            int index = claimFrames[failing];
            frames[index] = WithProofByte(frames[index], Eip8141Constants.Secp256k1ProofLength - 1, static b => (byte)(b ^ 1));
        }

        Transaction tx = FrameTx(TestItem.AddressA, frames);
        IChainHeadInfoProvider headInfo = Substitute.For<IChainHeadInfoProvider>();
        TxFilteringState state = new(tx, Substitute.For<IAccountStateProvider>(), Eip8141Prototype.Instance);

        AcceptTxResult result = CreateFilter(headInfo).Accept(tx, ref state, TxHandlingOptions.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(failing < 0 ? AcceptTxResult.Accepted : AcceptTxResult.FrameTxProofClaimDoesNotHold), result.ToString());
            _ = headInfo.Received(expectedPolls).IsProcessingBlock;
        }
    }

    [TestCase(TxHandlingOptions.None, false, true, false)]
    [TestCase(TxHandlingOptions.None, false, true, true)]
    [TestCase(TxHandlingOptions.None, true, false, false)]
    [TestCase(TxHandlingOptions.PersistentBroadcast, false, false, false)]
    public void Accept_DuringBlockWork_DefersOnlyAGossipedVerification(TxHandlingOptions options, bool carriesBlobs, bool refetchable, bool building)
    {
        // Two proof frames: the first claim is always evaluated, so only a later one can yield.
        Transaction tx = FrameTx(TestItem.AddressA, DigestProof(TestItem.PrivateKeyB, 1), DigestProof(TestItem.PrivateKeyC, 2), SelfVerify(PrefixFrameGas));
        if (carriesBlobs) tx.BlobVersionedHashes = [TestItem.KeccakA.BytesToArray()];
        IChainHeadInfoProvider headInfo = Substitute.For<IChainHeadInfoProvider>();
        if (building) headInfo.IsBuildingBlock.Returns(true);
        else headInfo.IsProcessingBlock.Returns(true);
        bool deferred = options == TxHandlingOptions.None;
        long invalid = Metrics.PendingTransactionsFrameTxProofInvalid;
        long preempted = Metrics.FrameTxProofVerificationsPreempted;

        FrameTxProofFilter filter = CreateFilter(headInfo);
        TxFilteringState state = new(tx, Substitute.For<IAccountStateProvider>(), Eip8141Prototype.Instance);

        AcceptTxResult result = filter.Accept(tx, ref state, options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(deferred ? AcceptTxResult.FrameSimulationDeferred : AcceptTxResult.Accepted), result.ToString());
            if (deferred) Assert.That(result.ToString(), Does.Contain(TxPoolErrorMessages.FrameProofVerificationDeferred));
            Assert.That(state.FrameProofsVerified, Is.EqualTo(!deferred));
            Assert.That(state.FrameValidationYielded, Is.EqualTo(refetchable));
            Assert.That(state.FrameValidationRan, Is.EqualTo(!deferred), "a yield is not charged to the sending peer's validation budget");
            Assert.That(Metrics.PendingTransactionsFrameTxProofInvalid, Is.EqualTo(invalid), "a yield is not a verdict on the claim");
            Assert.That(Metrics.FrameTxProofVerificationsPreempted, Is.EqualTo(deferred ? preempted + 1 : preempted));
        }
    }

    [Test]
    public void Accept_DuringBlockWork_AdmitsASingleProofTransaction()
    {
        IChainHeadInfoProvider headInfo = Substitute.For<IChainHeadInfoProvider>();
        headInfo.IsProcessingBlock.Returns(true);
        headInfo.IsBuildingBlock.Returns(true);
        FrameTxProofFilter filter = CreateFilter(headInfo);
        Transaction tx = Signed(TestItem.PrivateKeyA);
        TxFilteringState state = new(tx, Substitute.For<IAccountStateProvider>(), Eip8141Prototype.Instance);

        AcceptTxResult result = filter.Accept(tx, ref state, TxHandlingOptions.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(state.FrameProofsVerified, Is.True);
        }
    }

    // The first claim is evaluated before any poll, so block work cannot turn its refutation into a deferral.
    [Test]
    public void Accept_DuringBlockWork_RejectsAFailingFirstClaim()
    {
        IChainHeadInfoProvider headInfo = Substitute.For<IChainHeadInfoProvider>();
        headInfo.IsProcessingBlock.Returns(true);
        FrameTxProofFilter filter = CreateFilter(headInfo);
        Transaction tx = FrameTx(TestItem.AddressA,
            WithProofByte(DigestProof(TestItem.PrivateKeyB, 1), Eip8141Constants.Secp256k1ProofLength - 1, static b => (byte)(b ^ 1)),
            DigestProof(TestItem.PrivateKeyC, 2),
            SelfVerify(PrefixFrameGas));
        TxFilteringState state = new(tx, Substitute.For<IAccountStateProvider>(), Eip8141Prototype.Instance);
        long invalid = Metrics.PendingTransactionsFrameTxProofInvalid;

        AcceptTxResult result = filter.Accept(tx, ref state, TxHandlingOptions.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ToString(), Does.Contain(FrameTxValidation.ProofClaimDoesNotHold));
            Assert.That(state.FrameValidationYielded, Is.False);
            Assert.That(state.FrameProofsVerified, Is.False);
            Assert.That(Metrics.PendingTransactionsFrameTxProofInvalid, Is.EqualTo(invalid + 1));
        }
    }

    // Explicit digests, so editing one frame leaves the other claim's resolved input, and with it its cache key, unchanged.
    [Test]
    public void Accept_HeldClaimResubmittedBesideAlteredClaim_VerifiesOnlyTheAlteredClaim()
    {
        CountingPrecompile secp256k1 = new(Secp256k1VerifierPrecompile.Instance);
        FrameTxProofFilter filter = CreateFilter(verifierPrecompiles: _ => secp256k1);
        TxFrame held = DigestProof(TestItem.PrivateKeyB, 1);
        TxFrame other = DigestProof(TestItem.PrivateKeyC, 2);
        Assert.That(Accept(filter, FrameTx(TestItem.AddressA, held, other, SelfVerify(PrefixFrameGas))), Is.EqualTo(AcceptTxResult.Accepted));

        TxFrame altered = WithProofByte(other, Eip8141Constants.Secp256k1ProofLength - 1, static b => (byte)(b ^ 1));
        int runs = secp256k1.Runs;
        AcceptTxResult result = Accept(filter, FrameTx(TestItem.AddressA, held, altered, SelfVerify(PrefixFrameGas)));
        int alteredRuns = secp256k1.Runs - runs;
        Accept(filter, FrameTx(TestItem.AddressA, held, altered, SelfVerify(PrefixFrameGas)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ToString(), Does.Contain(FrameTxValidation.ProofClaimDoesNotHold));
            Assert.That(alteredRuns, Is.EqualTo(1), "only the altered claim is verified");
            Assert.That(secp256k1.Runs - runs, Is.EqualTo(2), "a claim that does not hold is not remembered");
        }
    }

    [Test]
    public void Accept_HeldClaimWithLowerGasLimit_IsVerifiedAgain()
    {
        FrameTxProofFilter filter = CreateFilter();
        Assert.That(Accept(filter, FrameTx(TestItem.AddressA, DigestProof(TestItem.PrivateKeyB, 1), SelfVerify(PrefixFrameGas))),
            Is.EqualTo(AcceptTxResult.Accepted));

        AcceptTxResult starved = Accept(filter,
            FrameTx(TestItem.AddressA, DigestProof(TestItem.PrivateKeyB, 1, Secp256k1ProofGas - 1), SelfVerify(PrefixFrameGas)));

        Assert.That(starved.ToString(), Does.Contain(FrameTxValidation.ProofClaimDoesNotHold));
    }

    // Without EIP-2929 the verifier's access is free, so a frame limit of exactly the precompile's cost holds only before
    // the head moves to a spec that charges the access.
    [Test]
    public void Accept_HeldClaimAfterTheVerificationCostRises_IsVerifiedAgain()
    {
        IChainHeadSpecProvider specProvider = Substitute.For<IChainHeadSpecProvider>();
        specProvider.GetCurrentHeadSpec().Returns(new FreeAccessSpec(Eip8141Prototype.Instance), Eip8141Prototype.Instance);
        FrameTxProofFilter filter = new(specProvider, LimboLogs.Instance.GetClassLogger<FrameTxProofFilterTests>());
        static Transaction Tx() => FrameTx(TestItem.AddressA, DigestProof(TestItem.PrivateKeyB, 1, Eip8141Constants.Secp256k1VerifierGasCost), SelfVerify(PrefixFrameGas));
        Assert.That(Accept(filter, Tx()), Is.EqualTo(AcceptTxResult.Accepted));

        AcceptTxResult result = Accept(filter, Tx());

        Assert.That(result.ToString(), Does.Contain(FrameTxValidation.ProofClaimDoesNotHold));
    }

    private sealed class FreeAccessSpec(IReleaseSpec spec) : ReleaseSpecDecorator(spec)
    {
        public override bool IsEip2929Enabled => false;
    }

    private sealed class CountingPrecompile(IPrecompile inner) : IPrecompile
    {
        public int Runs { get; private set; }

        public ulong BaseGasCost(IReleaseSpec releaseSpec) => inner.BaseGasCost(releaseSpec);

        public ulong DataGasCost(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => inner.DataGasCost(inputData, releaseSpec);

        public Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec)
        {
            Runs++;
            return inner.Run(inputData, releaseSpec);
        }
    }

    /// <summary>A leanSPHINCS verifier that cannot reach a verdict defers the transaction without one, so a node missing
    /// the native backend neither rejects a valid claim nor charges the peer for it.</summary>
    [Test]
    public void Accept_LeanSphincsBackendFault_DefersWithoutAVerdict()
    {
        IChainHeadSpecProvider specProvider = Substitute.For<IChainHeadSpecProvider>();
        specProvider.GetCurrentHeadSpec().Returns(Eip8141Prototype.Instance);
        LeanSphincsVerifierPrecompile faulting = new(new FaultingLeanSphincsVerifier());
        FrameTxProofFilter filter = new(specProvider, LimboLogs.Instance.GetClassLogger<FrameTxProofFilterTests>(),
            verifierPrecompiles: address => address == Eip8141Constants.LeanSphincsVerifierAddress ? faulting : FrameTxProofVerifier.GetVerifierPrecompile(address));
        Transaction tx = SignedWithProof(TestItem.PrivateKeyA, Secp256k1Proof(TestItem.AddressA),
            Proof(Eip8141Constants.LeanSphincsVerifierAddress, TestItem.KeccakA.Bytes, TestItem.KeccakB.Bytes,
                new byte[Eip8141Constants.LeanSphincsSignatureSize], Eip8038Constants.WarmAccess + Eip8141Constants.LeanSphincsVerifierGasCost));
        TxFilteringState state = new(tx, Substitute.For<IAccountStateProvider>(), Eip8141Prototype.Instance);
        long invalid = Metrics.PendingTransactionsFrameTxProofInvalid;
        long unavailable = Metrics.FrameTxProofVerificationsUnavailable;

        AcceptTxResult result = filter.Accept(tx, ref state, TxHandlingOptions.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(AcceptTxResult.FrameSimulationDeferred));
            Assert.That(result.ToString(), Does.Contain(TxPoolErrorMessages.FrameProofVerificationUnavailable));
            Assert.That(state.FrameProofsVerified, Is.False);
            Assert.That(state.FrameValidationRan, Is.False);
            Assert.That(Metrics.PendingTransactionsFrameTxProofInvalid, Is.EqualTo(invalid));
            Assert.That(Metrics.FrameTxProofVerificationsUnavailable, Is.EqualTo(unavailable + 1));
        }
    }

    [Test]
    public void Accept_RefutedLeanSphincsProof_IsForgettableOnlyUnderTheEip8288Id([Values] bool idEnabled)
    {
        IReleaseSpec spec = idEnabled ? Eip8288Prototype.Instance : Eip8141Prototype.Instance;
        IChainHeadSpecProvider specProvider = Substitute.For<IChainHeadSpecProvider>();
        specProvider.GetCurrentHeadSpec().Returns(spec);
        LeanSphincsVerifierPrecompile refuting = new(new RefutingLeanSphincsVerifier());
        FrameTxProofFilter filter = new(specProvider, LimboLogs.Instance.GetClassLogger<FrameTxProofFilterTests>(),
            verifierPrecompiles: address => address == Eip8141Constants.LeanSphincsVerifierAddress ? refuting : FrameTxProofVerifier.GetVerifierPrecompile(address));
        Transaction tx = SignedWithProof(TestItem.PrivateKeyA, Secp256k1Proof(TestItem.AddressA), LeanSphincsProof(TestItem.KeccakA.Bytes, TestItem.KeccakB.Bytes));
        TxFilteringState state = new(tx, Substitute.For<IAccountStateProvider>(), spec);

        AcceptTxResult result = filter.Accept(tx, ref state, TxHandlingOptions.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(AcceptTxResult.FrameTxProofClaimDoesNotHold));
            Assert.That(state.SidecarRejected, Is.EqualTo(idEnabled), "only an id that omits the proof is shared with a valid copy");
        }
    }

    /// <summary>A stripped proof frame, as an EIP-8437 proof wrapper or a reorged block hands it, is admitted only by a node
    /// aggregating its mempool, only once EIP-8288 is active, and only while a held proof covers it, as EIP-8437 asks of a
    /// transaction a reorg returns with omitted proofs; otherwise it is unavailable rather than invalid.</summary>
    [TestCase(true, true, true, true)]
    [TestCase(false, true, true, false)]
    [TestCase(true, false, true, false)]
    [TestCase(true, true, false, false, TestName = "Accept_StrippedProof_NoHeldCoverage_IsUnavailable")]
    public void Accept_StrippedProof_OnlyWhileHeldCoverageProvesIt(bool aggregating, bool eip8288, bool covered, bool expected)
    {
        IChainHeadSpecProvider specProvider = Substitute.For<IChainHeadSpecProvider>();
        specProvider.GetCurrentHeadSpec().Returns(eip8288 ? Eip8288Prototype.Instance : Eip8141Prototype.Instance);
        FrameTxProofFilter filter = new(specProvider, LimboLogs.Instance.GetClassLogger<FrameTxProofFilterTests>(),
            aggregatedProofCoverage: aggregating ? Coverage(covered) : null);
        Transaction tx = Eip8288Dependencies.Strip(
            SignedWithProof(TestItem.PrivateKeyA, Secp256k1Proof(TestItem.AddressA), LeanSphincsProof(TestItem.KeccakA.Bytes, TestItem.KeccakB.Bytes)));
        TxFilteringState state = new(tx, Substitute.For<IAccountStateProvider>(), Eip8141Prototype.Instance);

        AcceptTxResult result = filter.Accept(tx, ref state, TxHandlingOptions.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(expected ? AcceptTxResult.Accepted : AcceptTxResult.AggregateNotCovered));
            Assert.That(state.FrameProofsVerified, Is.EqualTo(expected), "the inline secp256k1 proof is still verified");
            Assert.That(tx.Frames![1].IsProofAggregated, Is.EqualTo(expected));
        }
    }

    /// <summary>EIP-8288 bounds a transaction's distinct dependencies by <c>MAX_SIGS_PER_TX</c> at admission, once it is
    /// active; a repeated claim is one dependency.</summary>
    [TestCase(Eip8288Constants.MaxSigsPerTx, 0, true)]
    [TestCase(Eip8288Constants.MaxSigsPerTx, 1, true, TestName = "Accept_RepeatedClaimCountsOnce")]
    [TestCase(Eip8288Constants.MaxSigsPerTx + 1, 0, false)]
    public void Accept_BoundsDistinctDependenciesByMaxSigsPerTx(int distinct, int repeated, bool accepted)
    {
        IChainHeadSpecProvider specProvider = Substitute.For<IChainHeadSpecProvider>();
        specProvider.GetCurrentHeadSpec().Returns(Eip8288Prototype.Instance);
        FrameTxProofFilter filter = new(specProvider, LimboLogs.Instance.GetClassLogger<FrameTxProofFilterTests>(), aggregatedProofCoverage: Coverage(true));
        TxFrame[] lean = new TxFrame[distinct + repeated];
        for (int i = 0; i < lean.Length; i++) lean[i] = LeanSphincsProof(TestItem.KeccakA.Bytes, Keccak.Compute([(byte)(i % distinct)]).Bytes);
        Transaction tx = Eip8288Dependencies.Strip(SignedWithProof(TestItem.PrivateKeyA, Secp256k1Proof(TestItem.AddressA), lean));
        TxFilteringState state = new(tx, Substitute.For<IAccountStateProvider>(), Eip8141Prototype.Instance);

        AcceptTxResult result = filter.Accept(tx, ref state, TxHandlingOptions.None);

        Assert.That(result.ToString(), accepted ? Does.Not.Contain(TxPoolErrorMessages.TooManyAggregatedDependencies) : Does.Contain(TxPoolErrorMessages.TooManyAggregatedDependencies));
    }

    private sealed class RefutingLeanSphincsVerifier : ILeanSphincsVerifier
    {
        public bool Verify(in ValueHash256 publicKey, in ValueHash256 message, ReadOnlySpan<byte> signature) => false;
    }

    private sealed class FaultingLeanSphincsVerifier : ILeanSphincsVerifier
    {
        public bool Verify(in ValueHash256 publicKey, in ValueHash256 message, ReadOnlySpan<byte> signature) =>
            throw new NativeLeanBackendException("native Lean backend unavailable");
    }

    /// <summary>A P-256 proof frame over an explicit digest ending in <paramref name="fill"/>, signed by a fresh key.</summary>
    /// <param name="valid">When <see langword="false"/>, the signature is tampered with so the claim does not hold.</param>
    internal static TxFrame P256DigestProof(byte fill, bool valid = true, ulong gasLimit = P256ProofGas)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ECPoint q = key.ExportParameters(false).Q;
        byte[] publicKey = [.. q.X!, .. q.Y!];
        byte[] digest = new byte[Hash256.Size];
        digest[^1] = fill;
        byte[] signature = key.SignHash(digest);

        // The verifier admits only the low-s encoding.
        UInt256 s = new(signature.AsSpan(32, 32), isBigEndian: true);
        if (s > SecP256r1Curve.HalfN)
        {
            (SecP256r1Curve.N - s).ToBigEndian(signature.AsSpan(32, 32));
        }

        if (!valid) signature[0] ^= 1;
        return Proof(Eip8141Constants.P256VerifierAddress, Keccak.Compute(publicKey).Bytes[12..], digest, [.. signature, .. publicKey], gasLimit);
    }

    private static AcceptTxResult Accept(Transaction tx, out bool proofsVerified)
    {
        FrameTxProofFilter filter = CreateFilter();
        TxFilteringState state = new(tx, Substitute.For<IAccountStateProvider>(), Eip8141Prototype.Instance);

        AcceptTxResult result = filter.Accept(tx, ref state, TxHandlingOptions.None);
        proofsVerified = state.FrameProofsVerified;
        return result;
    }

    private static AcceptTxResult Accept(FrameTxProofFilter filter, Transaction tx)
    {
        TxFilteringState state = new(tx, Substitute.For<IAccountStateProvider>(), Eip8141Prototype.Instance);
        return filter.Accept(tx, ref state, TxHandlingOptions.None);
    }

    private static FrameTxProofFilter CreateFilter(IChainHeadInfoProvider? headInfo = null, Func<Address, IPrecompile?>? verifierPrecompiles = null)
    {
        IChainHeadSpecProvider specProvider = Substitute.For<IChainHeadSpecProvider>();
        specProvider.GetCurrentHeadSpec().Returns(Eip8141Prototype.Instance);
        return new FrameTxProofFilter(specProvider, LimboLogs.Instance.GetClassLogger<FrameTxProofFilterTests>(), headInfo, verifierPrecompiles);
    }

    /// <summary>A default-code self relay by <see cref="TestItem.AddressA"/> on its secp256k1 proof frame, led by
    /// <paramref name="otherProofs"/> and signed by <paramref name="key"/>.</summary>
    private static Transaction Signed(PrivateKey key, params TxFrame[] otherProofs) =>
        SignedWithProof(key, Secp256k1Proof(TestItem.AddressA), otherProofs);

    internal static Transaction SignedWithProof(PrivateKey key, TxFrame senderProof, params TxFrame[] otherProofs)
    {
        Transaction tx = FrameTx(TestItem.AddressA, [senderProof, .. otherProofs, DefaultSelfVerify(0, PrefixFrameGas)]);
        SignSecp256k1(tx, key);
        return tx;
    }

    /// <summary>A proof frame whose verifier is not a precompile: <paramref name="verifier"/>'s code, or the sender's for
    /// <see langword="null"/>.</summary>
    private static TxFrame ContractVerifiedProof(Address? verifier) =>
        new(FrameMode.Proof, FrameFlags.None, verifier, PrefixFrameGas, UInt256.Zero, ProofData(TestItem.AddressA.Bytes, default, [0xde, 0xad]));

    private static Transaction WithProofByte(Transaction tx, int offset, Func<byte, byte> edit)
    {
        tx.Frames![0] = WithProofByte(tx.Frames[0], offset, edit);
        return tx;
    }

    private static TxFrame WithProofByte(TxFrame frame, int offset, Func<byte, byte> edit)
    {
        byte[] proof = frame.Proof.ToArray();
        proof[offset] = edit(proof[offset]);
        return new TxFrame(frame.Mode, frame.Flags, frame.Target, frame.ExecutionGasLimit, frame.StateGasLimit, frame.Value,
            ProofData(frame.GetProofKey(), frame.GetProofMsg(), proof));
    }

    private static IAggregatedProofCoverage Coverage(bool covers)
    {
        IAggregatedProofCoverage coverage = Substitute.For<IAggregatedProofCoverage>();
        coverage.Covers(Arg.Any<Transaction>()).Returns(covers);
        return coverage;
    }
}
