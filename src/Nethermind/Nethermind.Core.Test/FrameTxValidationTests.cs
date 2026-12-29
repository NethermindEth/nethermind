// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Core.Test;

/// <summary>One case per assert of EIP-8141 §Constraints plus the expiry-verifier frame rules, so every spec
/// constraint is pinned by name. A case resting on a rule stated outside §Constraints cites where it comes from.</summary>
public class FrameTxValidationTests
{
    [TestCaseSource(nameof(ConstraintCases))]
    public void IsWellFormed_SpecConstraintMatrix_ReturnsExpectedError(Action<Transaction> mutate, string? expectedError)
    {
        Transaction tx = CreateValidFrameTx(mutate);

        bool wellFormed = FrameTxValidation.IsWellFormed(tx, assertEnabled: true, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(wellFormed, Is.EqualTo(expectedError is null));
            Assert.That(error, Is.EqualTo(expectedError));
        }
    }

    [TestCase(true, null)]
    [TestCase(false, FrameTxValidation.AssertFrameNotEnabled)]
    public void IsWellFormed_AssertFrameGatedByItsFork_ReturnsExpectedError(bool assertEnabled, string? expectedError)
    {
        Transaction tx = CreateValidFrameTx(static tx =>
            tx.Frames = [SelfVerifyFrame(), Frame(mode: FrameMode.Assert)]);

        bool wellFormed = FrameTxValidation.IsWellFormed(tx, assertEnabled, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(wellFormed, Is.EqualTo(expectedError is null));
            Assert.That(error, Is.EqualTo(expectedError));
        }
    }

    [TestCase(32, 32, 66, ExpectedResult = 66)]
    [TestCase(32, 40, 139, ExpectedResult = 74)]
    [TestCase(64, 64, 130, ExpectedResult = 130)]
    [TestCase(31, 32, 200, ExpectedResult = -1)]
    [TestCase(32, 31, 200, ExpectedResult = -1)]
    [TestCase(65, 32, 200, ExpectedResult = -1)]
    [TestCase(32, 65, 200, ExpectedResult = -1)]
    [TestCase(32, 32, 0, ExpectedResult = -1)]
    [TestCase(32, 32, 1, ExpectedResult = -1)]
    [TestCase(40, 32, 41, ExpectedResult = -1)]
    [TestCase(32, 40, 73, ExpectedResult = -1)]
    public int TryGetClaimLength_FieldLengthsInRangeAndBothFieldsPresent(int keyLength, int msgLength, int dataLength)
    {
        byte[] data = new byte[dataLength];
        if (dataLength > 0) data[0] = (byte)keyLength;
        if (dataLength > 1) data[1] = (byte)msgLength;

        return TxFrame.TryGetClaimLength(data, out int length) ? length : -1;
    }

    [Test]
    public void ProvesSigHash_OnlyAZeroMsgOf32Or40Bytes([Range(32, 64)] int msgLength, [Values] bool zeroMsg)
    {
        byte[] msg = new byte[msgLength];
        if (!zeroMsg) msg[^1] = 1;
        TxFrame frame = FrameTxTestFrames.Proof(TestItem.AddressC, TestItem.AddressB.Bytes, msg, [0xde, 0xad], 50_000);

        Assert.That(frame.ProvesSigHash, Is.EqualTo(zeroMsg && msgLength is 32 or 40));
    }

    [Test]
    public void ResolveClaim_ZeroMsgOf40Bytes_TakesTheWholeWideSigHash()
    {
        byte[] sigHash40 = new byte[40];
        for (int i = 0; i < sigHash40.Length; i++) sigHash40[i] = (byte)(i + 1);
        TxFrame frame = FrameTxTestFrames.Proof(TestItem.AddressC, TestItem.AddressB.Bytes, new byte[40], [0xde, 0xad], 50_000);
        byte[] resolved = new byte[frame.ClaimLength];

        TxFrame.ResolveClaim(frame.GetClaim(), sigHash40, resolved);

        Assert.That(resolved, Is.EqualTo([.. frame.GetClaim()[..34].ToArray(), .. sigHash40]));
    }

    private static IEnumerable<TestCaseData> ConstraintCases()
    {
        yield return Case("MinimalSelfVerifyFrame_Valid",
            static tx => { }, null);

        // assert len(tx.frames) > 0 and len(tx.frames) <= MAX_FRAMES
        yield return Case("NullFrames_MissingFrames",
            static tx => tx.Frames = null, FrameTxValidation.MissingFrames);
        yield return Case("EmptyFrames_MissingFrames",
            static tx => tx.Frames = [], FrameTxValidation.MissingFrames);
        yield return Case("MaxFramesCount_Valid",
            static tx => tx.Frames = DefaultModeFrames(Eip8141Constants.MaxFrames), null);
        yield return Case("MaxFramesExceeded_MissingFrames",
            static tx => tx.Frames = DefaultModeFrames(Eip8141Constants.MaxFrames + 1),
            FrameTxValidation.MissingFrames);

        // assert len(tx.sender) == 20 — a null sender is the decoded-form equivalent.
        yield return Case("NullSender_MissingSender",
            static tx => tx.SenderAddress = null, FrameTxValidation.MissingSender);

        yield return Case("MaxFeeBelow2To128_Valid",
            static tx => tx.MaxFee = (UInt256.One << 128) - 1, null);
        yield return Case("MaxFeeAt2To128_FeeTooHigh",
            static tx => tx.MaxFee = UInt256.One << 128, FrameTxValidation.FeeTooHigh);

        yield return Case("MaxPriorityFeeBelow2To128_Valid",
            static tx => tx.GasPrice = (UInt256.One << 128) - 1, null);
        yield return Case("MaxPriorityFeeAt2To128_FeeTooHigh",
            static tx => tx.GasPrice = UInt256.One << 128, FrameTxValidation.FeeTooHigh);

        // assert frame.mode < 4 (EIP-7906 widened it from 3)

        // ASSERT frames form a trailing suffix; the approval scope they may carry is enforced at the
        // opcode, so an unexercised permission bit is not an envelope defect.
        yield return Case("AssertFrameSuffix_Valid",
            static tx => tx.Frames = [SelfVerifyFrame(), Frame(mode: FrameMode.Assert), Frame(mode: FrameMode.Assert)], null);
        yield return Case("AssertFrameFollowedByDefault_AssertFrameNotTrailing",
            static tx => tx.Frames = [SelfVerifyFrame(), Frame(mode: FrameMode.Assert), DefaultModeFrame()],
            FrameTxValidation.AssertFrameNotTrailing);
        yield return Case("AssertFrameAllowedToApprove_Valid",
            static tx => tx.Frames = [SelfVerifyFrame(), Frame(mode: FrameMode.Assert, flags: FrameFlags.ApprovePayment)],
            null);

        // assert frame.flags < 8
        yield return Case("FrameFlagsEight_InvalidFlags",
            static tx => tx.Frames = [Frame(flags: (FrameFlags)8)], FrameTxValidation.InvalidFlags);

        // assert frame.mode == SENDER or frame.value == 0
        yield return Case("ValueOnDefaultFrame_ValueOutsideSenderMode",
            static tx => tx.Frames = [Frame(mode: FrameMode.Default, value: UInt256.One)],
            FrameTxValidation.ValueOutsideSenderMode);
        yield return Case("ValueOnVerifyFrame_ValueOutsideSenderMode",
            static tx => tx.Frames = [Frame(mode: FrameMode.Verify, value: UInt256.One)],
            FrameTxValidation.ValueOutsideSenderMode);
        yield return Case("ValueOnSenderFrame_Valid",
            static tx => tx.Frames = [SelfVerifyFrame(), Frame(mode: FrameMode.Sender, target: TestItem.AddressB, value: UInt256.One)],
            null);

        // if frame.flags & APPROVE_EXECUTION: assert frame.target is None or frame.target == tx.sender
        yield return Case("ExecutionApprovalTargetsThirdParty_ExecutionApprovalWrongTarget",
            static tx => tx.Frames = [Frame(mode: FrameMode.Verify, flags: FrameFlags.ApproveExecution, target: TestItem.AddressB)],
            FrameTxValidation.ExecutionApprovalWrongTarget);
        yield return Case("ExecutionApprovalTargetsSenderExplicitly_Valid",
            static tx => tx.Frames = [Frame(mode: FrameMode.Verify, flags: FrameFlags.ApproveExecution, target: TestItem.AddressA)],
            null);
        // Only the execution bit binds the target; a payment-only approval may name a third party.
        yield return Case("PaymentApprovalTargetsThirdParty_Valid",
            static tx => tx.Frames = [Frame(mode: FrameMode.Verify, flags: FrameFlags.ApprovePayment, target: TestItem.AddressB)],
            null);
        yield return Case("ExecutionAndPaymentApprovalTargetsThirdParty_ExecutionApprovalWrongTarget",
            static tx => tx.Frames = [Frame(mode: FrameMode.Verify, flags: FrameFlags.ApproveExecutionAndPayment, target: TestItem.AddressB)],
            FrameTxValidation.ExecutionApprovalWrongTarget);

        // if frame.flags & ATOMIC_BATCH_FLAG: assert i + 1 < len(tx.frames)
        yield return Case("AtomicBatchFlagOnLastFrame_AtomicBatchOnLastFrame",
            static tx => tx.Frames = [SelfVerifyFrame(), Frame(flags: FrameFlags.AtomicBatch)],
            FrameTxValidation.AtomicBatchOnLastFrame);
        yield return Case("AtomicBatchFlagOnSoleFrame_AtomicBatchOnLastFrame",
            static tx => tx.Frames = [Frame(flags: FrameFlags.AtomicBatch)],
            FrameTxValidation.AtomicBatchOnLastFrame);
        yield return Case("AtomicBatchFlagOnInnerFrame_Valid",
            static tx => tx.Frames = [SelfVerifyFrame(), Frame(flags: FrameFlags.AtomicBatch), DefaultModeFrame()],
            null);

        // EIP-8141: atomic batches contain only non-VERIFY frames.
        yield return Case("AtomicBatchFlagOnVerifyFrame_AtomicBatchOnVerifyFrame",
            static tx => tx.Frames = [Frame(mode: FrameMode.Verify, flags: FrameFlags.AtomicBatch), DefaultModeFrame()],
            FrameTxValidation.AtomicBatchOnVerifyFrame);
        yield return Case("AtomicBatchFlagOnAssertFrame_AtomicBatchOnAssertFrame",
            static tx => tx.Frames = [SelfVerifyFrame(), Frame(mode: FrameMode.Assert, flags: FrameFlags.AtomicBatch), Frame(mode: FrameMode.Assert)],
            FrameTxValidation.AtomicBatchOnAssertFrame);
        yield return Case("AtomicBatchFollowedByVerifyFrame_AtomicBatchFollowedByVerifyFrame",
            static tx => tx.Frames = [SelfVerifyFrame(), Frame(flags: FrameFlags.AtomicBatch), Frame(mode: FrameMode.Verify)],
            FrameTxValidation.AtomicBatchFollowedByVerifyFrame);
        yield return Case("AtomicBatchFollowedByAssertFrame_AtomicBatchFollowedByAssertFrame",
            static tx => tx.Frames = [SelfVerifyFrame(), Frame(flags: FrameFlags.AtomicBatch), Frame(mode: FrameMode.Assert)],
            FrameTxValidation.AtomicBatchFollowedByAssertFrame);

        // EIP-8141: a frame belonging to an atomic batch (flagged, or the terminating frame following
        // a flagged one) must not carry approval scope.
        yield return Case("ApprovePaymentOnBatchFrame_ApprovalScopeInAtomicBatch",
            static tx => tx.Frames = [SelfVerifyFrame(), Frame(flags: FrameFlags.ApprovePayment | FrameFlags.AtomicBatch), DefaultModeFrame()],
            FrameTxValidation.ApprovalScopeInAtomicBatch);
        yield return Case("ApproveExecutionOnBatchFrame_ApprovalScopeInAtomicBatch",
            static tx => tx.Frames = [SelfVerifyFrame(), Frame(flags: FrameFlags.ApproveExecution | FrameFlags.AtomicBatch), DefaultModeFrame()],
            FrameTxValidation.ApprovalScopeInAtomicBatch);
        yield return Case("ApprovalOnBatchTerminatingFrame_ApprovalScopeInAtomicBatch",
            static tx => tx.Frames = [SelfVerifyFrame(), Frame(flags: FrameFlags.AtomicBatch), Frame(flags: FrameFlags.ApprovePayment)],
            FrameTxValidation.ApprovalScopeInAtomicBatch);
        yield return Case("BatchWithoutApprovalScope_Valid",
            static tx => tx.Frames = [SelfVerifyFrame(), Frame(flags: FrameFlags.AtomicBatch), DefaultModeFrame()],
            null);
        // The whole flags byte at its maximum is scope plus batch, which the batch rule refuses together.
        yield return Case("FrameFlagsSeven_ApprovalScopeInAtomicBatch",
            static tx => tx.Frames = [SelfVerifyFrame(), Frame(flags: (FrameFlags)7), DefaultModeFrame()],
            FrameTxValidation.ApprovalScopeInAtomicBatch);

        // total_frame_gas accumulated across frames must not overflow 2^64 - 1
        yield return Case("TotalFrameGasOverflows_FrameGasOverflow",
            static tx => tx.Frames = [Frame(gasLimit: ulong.MaxValue), Frame(gasLimit: 1)],
            FrameTxValidation.FrameGasOverflow);
        // The two limits of a single frame are summed first, so one frame alone can overflow.
        yield return Case("FrameExecutionPlusStateGasOverflows_FrameGasOverflow",
            static tx => tx.Frames = [new TxFrame(FrameMode.Default, flags: FrameFlags.None, target: null, ulong.MaxValue, 1, UInt256.Zero, default)],
            FrameTxValidation.FrameGasOverflow);
        yield return Case("TotalFrameGasAtItsMaximum_Valid",
            static tx => tx.Frames = [Frame(gasLimit: ulong.MaxValue - 1), Frame(gasLimit: 1)],
            null);

        // Proof frames: leading, no flags, no state gas, and a 64-byte claim with a non-zero key.
        yield return Case("ProofFrameLeading_Valid",
            static tx => tx.Frames = [ProofFrame(), ProofFrame(), SelfVerifyFrame()], null);
        yield return Case("ProofFrameAfterAnotherFrame_ProofFrameNotLeading",
            static tx => tx.Frames = [SelfVerifyFrame(), ProofFrame()], FrameTxValidation.ProofFrameNotLeading);
        yield return Case("ProofFrameAfterNonProofBehindProof_ProofFrameNotLeading",
            static tx => tx.Frames = [ProofFrame(), SelfVerifyFrame(), ProofFrame()], FrameTxValidation.ProofFrameNotLeading);
        yield return Case("ProofFrameWithApprovalScope_InvalidFlags",
            static tx => tx.Frames = [ProofFrame(flags: FrameFlags.ApprovePayment), SelfVerifyFrame()], FrameTxValidation.InvalidFlags);
        yield return Case("ProofFrameWithAtomicBatch_InvalidFlags",
            static tx => tx.Frames = [ProofFrame(flags: FrameFlags.AtomicBatch), SelfVerifyFrame()], FrameTxValidation.InvalidFlags);
        yield return Case("ProofFrameWithReservedFlag_InvalidFlags",
            static tx => tx.Frames = [ProofFrame(flags: (FrameFlags)0x20), SelfVerifyFrame()], FrameTxValidation.InvalidFlags);
        // Bit 4, PROOF_READ_FLAG until EIP-8141 removed it, is reserved.
        yield return Case("ProofFrameWithBit4_InvalidFlags",
            static tx => tx.Frames = [ProofFrame(flags: (FrameFlags)0x10), SelfVerifyFrame()], FrameTxValidation.InvalidFlags);
        yield return Case("ProofFrameWithBit3_InvalidFlags",
            static tx => tx.Frames = [ProofFrame(flags: (FrameFlags)0x08), SelfVerifyFrame()], FrameTxValidation.InvalidFlags);
        yield return Case("ProofFrameWithStateGas_ProofFrameWithStateGas",
            static tx => tx.Frames = [new TxFrame(FrameMode.Proof, FrameFlags.None, Eip8141Constants.Secp256k1VerifierAddress, 10_000, 1, UInt256.Zero, ProofData(0x01, 0x00)), SelfVerifyFrame()],
            FrameTxValidation.ProofFrameWithStateGas);
        yield return Case("ProofFrameWithValue_ValueOutsideSenderMode",
            static tx => tx.Frames = [Frame(FrameMode.Proof, target: Eip8141Constants.Secp256k1VerifierAddress, value: 1, data: ProofData(0x01, 0x00)), SelfVerifyFrame()],
            FrameTxValidation.ValueOutsideSenderMode);
        yield return Case("ProofFrameDataShorterThanClaim_ProofFrameWithoutClaim",
            static tx => tx.Frames = [Frame(FrameMode.Proof, target: Eip8141Constants.Secp256k1VerifierAddress, data: new byte[63]), SelfVerifyFrame()],
            FrameTxValidation.ProofFrameWithoutClaim);
        yield return Case("ProofFrameDataOnlyClaim_Valid",
            static tx => tx.Frames = [Frame(FrameMode.Proof, target: Eip8141Constants.Secp256k1VerifierAddress, data: ProofData(0x01, 0x00, proofLength: 0)), SelfVerifyFrame()],
            null);
        yield return Case("ProofFrameZeroKey_ProofFrameZeroKey",
            static tx => tx.Frames = [Frame(FrameMode.Proof, target: Eip8141Constants.Secp256k1VerifierAddress, data: ProofData(0x00, 0x01)), SelfVerifyFrame()],
            FrameTxValidation.ProofFrameZeroKey);
        yield return Case("ProofModeAboveProof_InvalidMode",
            static tx => tx.Frames = [Frame((FrameMode)5)], FrameTxValidation.InvalidMode);

        yield return Case("BlobHashes_Valid",
            static tx => tx.BlobVersionedHashes = [new byte[32]], null);

        // Expiry verifier frame: flags == 0, value == 0, len(data) == EXPIRY_DATA_LENGTH, at most one.
        yield return Case("ExpiryFrameWellFormed_Valid",
            static tx => tx.Frames = [SelfVerifyFrame(), ExpiryFrame()], null);
        yield return Case("ExpiryFrameWithFlags_InvalidExpiryFrame",
            static tx => tx.Frames = [Frame(mode: FrameMode.Verify, flags: FrameFlags.ApprovePayment, target: Eip8141Constants.ExpiryVerifierAddress, data: new byte[Eip8141Constants.ExpiryDataLength])],
            FrameTxValidation.InvalidExpiryFrame);
        yield return Case("ExpiryFrameWithShortData_InvalidExpiryFrame",
            static tx => tx.Frames = [Frame(mode: FrameMode.Verify, target: Eip8141Constants.ExpiryVerifierAddress, data: new byte[Eip8141Constants.ExpiryDataLength - 1])],
            FrameTxValidation.InvalidExpiryFrame);
        yield return Case("ExpiryFrameWithStateGas_InvalidExpiryFrame",
            static tx => tx.Frames = [new TxFrame(FrameMode.Verify, flags: FrameFlags.None, Eip8141Constants.ExpiryVerifierAddress, 30_000, 1, UInt256.Zero, new byte[Eip8141Constants.ExpiryDataLength])],
            FrameTxValidation.InvalidExpiryFrame);
        yield return Case("ExpiryFrameWithLongData_InvalidExpiryFrame",
            static tx => tx.Frames = [Frame(mode: FrameMode.Verify, target: Eip8141Constants.ExpiryVerifierAddress, data: new byte[Eip8141Constants.ExpiryDataLength + 1])],
            FrameTxValidation.InvalidExpiryFrame);
        // The mode rule claims a valued expiry frame first, so its own value rule never decides one.
        yield return Case("ExpiryFrameWithValue_ValueOutsideSenderMode",
            static tx => tx.Frames = [Frame(mode: FrameMode.Verify, target: Eip8141Constants.ExpiryVerifierAddress, value: UInt256.One, data: new byte[Eip8141Constants.ExpiryDataLength])],
            FrameTxValidation.ValueOutsideSenderMode);
        yield return Case("TwoExpiryFrames_MultipleExpiryFrames",
            static tx => tx.Frames = [SelfVerifyFrame(), ExpiryFrame(), ExpiryFrame()],
            FrameTxValidation.MultipleExpiryFrames);
        // Only VERIFY-mode frames targeting the verifier are expiry frames; a DEFAULT-mode call
        // to the same address is an ordinary frame.
        yield return Case("DefaultModeCallToExpiryVerifier_Valid",
            static tx => tx.Frames = [Frame(mode: FrameMode.Default, target: Eip8141Constants.ExpiryVerifierAddress, data: new byte[3])],
            null);

        // Frame ordering is a public-mempool rule, not a validity one: a block carrying any of these stays
        // valid, and the pool filters are what refuse them.
        yield return Case("SenderFrameAheadOfTheApproval_Valid",
            static tx => tx.Frames = [Frame(mode: FrameMode.Sender, target: TestItem.AddressB), SelfVerifyFrame()], null);
        yield return Case("VerifyFrameBehindTheValidationPrefix_Valid",
            static tx => tx.Frames = [SelfVerifyFrame(), Frame(mode: FrameMode.Sender, target: TestItem.AddressB), SelfVerifyFrame()], null);
        yield return Case("ExpiryFrameBehindTheLeadingFrame_Valid",
            static tx => tx.Frames = [SelfVerifyFrame(), Frame(mode: FrameMode.Sender, target: TestItem.AddressB), ExpiryFrame()], null);
    }

    private static IEnumerable<TestCaseData> PrefixWalkCases()
    {
        static TestCaseData Walk(string name, TxFrame[] frames, bool boundaryFound, Address? paymaster, ulong workGas) =>
            new TestCaseData(frames, boundaryFound, paymaster, workGas).SetName($"PrefixWalks_{name}");

        // Frame gas limits are distinct powers of two, so the summed validation work names exactly which
        // frames the recognized-prefix walk counted.
        static TxFrame At(FrameMode mode, FrameFlags flags, Address? target, ulong gas) =>
            new(mode, flags, target, gas, UInt256.Zero, default);

        Address sponsor = TestItem.AddressC;

        // All three agree: a recognized prefix, its approving frame, and its priced length.
        yield return Walk("SelfRelay_AllThreeAgree",
            [At(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, null, 1), At(FrameMode.Sender, FrameFlags.None, TestItem.AddressB, 2)],
            true, null, 1);
        yield return Walk("CanonicalPaymasterBehindAnExpiry_AllThreeAgree",
            [ExpiryFrame(1), At(FrameMode.Verify, FrameFlags.ApproveExecution, null, 2),
             At(FrameMode.Verify, FrameFlags.ApprovePayment, sponsor, 4), At(FrameMode.Sender, FrameFlags.None, TestItem.AddressB, 8)],
            true, sponsor, 7);
        yield return Walk("PaymasterBehindADeploy_GrammarAloneDiverges",
            [ExpiryFrame(1), FrameTxTestFrames.Deploy(2), At(FrameMode.Verify, FrameFlags.ApproveExecution, null, 4),
             At(FrameMode.Verify, FrameFlags.ApprovePayment, sponsor, 8), At(FrameMode.Sender, FrameFlags.None, TestItem.AddressB, 16)],
            true, sponsor, 31);

        // No frame may approve payment at all, so there is no boundary for a trailing VERIFY frame to sit behind.
        yield return Walk("NoApprovingFrame_NoBoundaryToSitBehind",
            [At(FrameMode.Verify, FrameFlags.ApproveExecution, null, 1), At(FrameMode.Sender, FrameFlags.None, TestItem.AddressB, 2)],
            false, null, 3);
        yield return Walk("LoneDeployFrame_NoBoundaryToSitBehind",
            [At(FrameMode.Default, FrameFlags.None, TestItem.AddressD, 1)],
            false, null, 1);
        yield return Walk("LoneFactoryDeploy_NoBoundaryToSitBehind",
            [FrameTxTestFrames.Deploy(1)],
            false, null, 1);

        // An extra leading VERIFY frame: the boundary and the payer still agree, the grammar no longer matches.
        yield return Walk("ExtraLeadingVerifyFrame_GrammarAloneDiverges",
            [At(FrameMode.Verify, FrameFlags.None, TestItem.AddressD, 1), At(FrameMode.Verify, FrameFlags.ApprovePayment, sponsor, 2), At(FrameMode.Sender, FrameFlags.None, TestItem.AddressB, 4)],
            true, sponsor, 7);
        yield return Walk("CheckBetweenOnlyVerifyAndPay_GrammarAloneDiverges",
            [At(FrameMode.Verify, FrameFlags.ApproveExecution, null, 1), At(FrameMode.Verify, FrameFlags.None, TestItem.AddressD, 2),
             At(FrameMode.Verify, FrameFlags.ApprovePayment, sponsor, 4), At(FrameMode.Sender, FrameFlags.None, TestItem.AddressB, 8)],
            true, sponsor, 15);

        // A non-VERIFY approving frame ends the payer walk but must still bound the VERIFY-behind-prefix scan.
        yield return Walk("ApprovingDefaultFrame_OnlyTheBoundaryWalkFindsIt",
            [At(FrameMode.Default, FrameFlags.ApprovePayment, sponsor, 1), At(FrameMode.Sender, FrameFlags.None, TestItem.AddressB, 2)],
            true, null, 3);
        yield return Walk("PayFrameBehindASenderFrame_OnlyTheBoundaryWalkFindsIt",
            [At(FrameMode.Sender, FrameFlags.None, TestItem.AddressB, 1), At(FrameMode.Verify, FrameFlags.ApprovePayment, sponsor, 2)],
            true, null, 3);
        yield return Walk("ApprovingDefaultBehindADeploy_OnlyTheBoundaryWalkFindsIt",
            [At(FrameMode.Default, FrameFlags.None, TestItem.AddressD, 1), At(FrameMode.Default, FrameFlags.ApproveExecutionAndPayment, null, 2),
             At(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, null, 4)],
            true, null, 7);
        yield return Walk("ApprovingDefaultBehindAFactoryDeploy_OnlyTheBoundaryWalkFindsIt",
            [FrameTxTestFrames.Deploy(1), At(FrameMode.Default, FrameFlags.ApproveExecutionAndPayment, null, 2),
             At(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, null, 4)],
            true, null, 7);
    }

    /// <summary>The three prefix walks answer different questions and are meant to disagree; a consolidation
    /// that aligned any two of them would break a case here.</summary>
    [TestCaseSource(nameof(PrefixWalkCases))]
    public void PrefixWalks_AnswerTheirOwnQuestionsIndependently(TxFrame[] frames, bool boundaryFound, Address? paymaster, ulong workGas)
    {
        Transaction tx = CreateValidFrameTx(t => (t.SenderAddress, t.Frames) = (FrameTxTestFrames.DeployedSender, frames));
        // A trailing VERIFY frame is rejected only when the boundary walk found somewhere for it to sit behind.
        Transaction probed = CreateValidFrameTx(t => (t.SenderAddress, t.Frames) = (FrameTxTestFrames.DeployedSender, [.. frames, Frame(mode: FrameMode.Verify, flags: FrameFlags.ApproveExecution)]));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxValidation.IsWellFormed(tx, assertEnabled: true, out string? error), Is.True, error);
            Assert.That(FrameTxValidation.HasVerifyFrameAfterPrefix(probed), Is.EqualTo(boundaryFound));
            Assert.That(FrameTxValidation.GetPrefixPaymaster(tx), Is.EqualTo(paymaster));
            Assert.That(FrameTxValidation.ValidationWorkGas(tx), Is.EqualTo(workGas));
        }
    }

    private static TestCaseData Case(string name, Action<Transaction> mutate, string? expectedError) =>
        new TestCaseData(mutate, expectedError).SetName($"IsWellFormed_{name}");

    private static Transaction CreateValidFrameTx(Action<Transaction> mutate)
    {
        Transaction tx = new()
        {
            Type = TxType.FrameTx,
            SenderAddress = TestItem.AddressA,
            Frames = [SelfVerifyFrame()],
        };
        mutate(tx);
        return tx;
    }

    private static TxFrame SelfVerifyFrame() =>
        new(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 100_000, UInt256.Zero, default);

    private static TxFrame DefaultModeFrame() => Frame();

    private static TxFrame[] DefaultModeFrames(int count)
    {
        TxFrame[] frames = new TxFrame[count];
        for (int i = 0; i < frames.Length; i++)
        {
            frames[i] = DefaultModeFrame();
        }

        return frames;
    }

    private static TxFrame ExpiryFrame(ulong gasLimit = 30_000) =>
        new(FrameMode.Verify, flags: FrameFlags.None, Eip8141Constants.ExpiryVerifierAddress, gasLimit, UInt256.Zero, new byte[Eip8141Constants.ExpiryDataLength]);

    private static TxFrame Frame(FrameMode mode = FrameMode.Default, FrameFlags flags = FrameFlags.None, Address? target = null, ulong gasLimit = 50_000, UInt256 value = default, byte[]? data = null) =>
        new(mode, flags, target, gasLimit, value, data ?? Array.Empty<byte>());

    /// <summary>A proof frame's data with a 32-byte key and msg, each holding its one-byte value in its low byte.</summary>
    private static byte[] ProofData(byte key, byte msg, int proofLength = 65)
    {
        byte[] data = new byte[TxFrame.MinClaimLength + proofLength];
        data[0] = TxFrame.MinClaimFieldLength;
        data[1] = TxFrame.MinClaimFieldLength;
        data[TxFrame.ClaimHeaderLength + 31] = key;
        data[TxFrame.ClaimHeaderLength + 63] = msg;
        return data;
    }

    private static TxFrame ProofFrame(FrameFlags flags = FrameFlags.None, ulong gasLimit = 3_100) =>
        new(FrameMode.Proof, flags, Eip8141Constants.Secp256k1VerifierAddress, gasLimit, UInt256.Zero, ProofData(0x01, 0x00));

    private static IEnumerable<TestCaseData> ValidationWorkCases()
    {
        static TestCaseData Work(string name, TxFrame[] frames, ulong expected) =>
            new TestCaseData(frames, expected).SetName($"ValidationWorkGas_{name}");

        static TxFrame OnlyVerifyFrame() =>
            Frame(FrameMode.Verify, FrameFlags.ApproveExecution, gasLimit: 40_000);

        static TxFrame PayFrame() =>
            Frame(FrameMode.Verify, FrameFlags.ApprovePayment, TestItem.AddressB, gasLimit: 30_000);

        // The prefix ends at the self-verify frame; the execution frame behind it is paid for out of
        // the transaction's own gas and is outside the budget.
        yield return Work("SelfVerify_CountsOnlyThePrefix",
            [SelfVerifyFrame(), Frame(FrameMode.Sender, target: TestItem.AddressB, gasLimit: 5_000_000)],
            100_000);

        // The expiry verifier frame is skipped when matching the shape, but its work is still the
        // node's to do before any gas is paid.
        yield return Work("ExpiryThenSelfVerify_CountsBoth",
            [ExpiryFrame(), SelfVerifyFrame()], 130_000);

        yield return Work("DeployThenSelfVerify_CountsBoth",
            [DefaultModeFrame(), SelfVerifyFrame()], 150_000);
        yield return Work("FactoryDeployThenSelfVerify_SkipsBody",
            [FrameTxTestFrames.Deploy(50_000), SelfVerifyFrame(), Frame(FrameMode.Sender, gasLimit: 900_000)], 150_000);

        yield return Work("OnlyVerifyThenPay_CountsBothPrefixFrames",
            [OnlyVerifyFrame(), PayFrame(), Frame(FrameMode.Sender, target: TestItem.AddressC, gasLimit: 900_000)],
            70_000);

        yield return Work("DeployThenOnlyVerifyThenPay_CountsAllThree",
            [DefaultModeFrame(), OnlyVerifyFrame(), PayFrame()], 120_000);
        yield return Work("DeployThenOnlyVerifyThenPay_ChargesTheWholeList",
            [FrameTxTestFrames.Deploy(50_000), OnlyVerifyFrame(), PayFrame(), Frame(FrameMode.Sender, gasLimit: 900_000)], 1_020_000);

        yield return Work("ProofFramesCountAgainstTheBudget",
            [ProofFrame(gasLimit: 3_100), ProofFrame(gasLimit: 7_000), SelfVerifyFrame()],
            100_000 + 3_100 + 7_000);

        yield return Work("ProofFramesThenExpiryThenSelfVerify_CountsAll",
            [ProofFrame(gasLimit: 3_100), ExpiryFrame(), SelfVerifyFrame()],
            100_000 + 3_100 + 30_000);

        yield return Work("OverflowingPrefixGas_Saturates",
            [DefaultModeFrame(), Frame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, gasLimit: ulong.MaxValue)],
            ulong.MaxValue);

        // Approving flags on a DEFAULT frame do not end a prefix: whether the target approves depends on code the
        // sender controls, so the frames behind it may still run unpaid and the whole list is charged.
        yield return Work("DefaultFrameWithApprovingFlags_ChargesTheWholeList",
            [Frame(flags: FrameFlags.ApproveExecutionAndPayment, gasLimit: 1_000), Frame(gasLimit: 3_000_000)],
            3_001_000);

        // APPROVE rejects a payment approval that no execution approval precedes.
        yield return Work("PayBeforeOnlyVerify_ChargesTheWholeList",
            [PayFrame(), OnlyVerifyFrame()], 70_000);

        // A verifier the sender does not control is third-party mutable state.
        yield return Work("SelfVerifyTargetingAThirdParty_ChargesTheWholeList",
            [Frame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, TestItem.AddressB), Frame(gasLimit: 900_000)],
            950_000);

        yield return Work("PrefixFrameInAnAtomicBatch_ChargesTheWholeList",
            [Frame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment | FrameFlags.AtomicBatch), Frame(gasLimit: 900_000)],
            950_000);

        yield return Work("OnlyVerifyWithoutPay_ChargesTheWholeList",
            [OnlyVerifyFrame(), Frame(FrameMode.Sender, gasLimit: 900_000)], 940_000);

        yield return Work("NoApprovingFrameAtAll_ChargesTheWholeList",
            [Frame(gasLimit: 10_000), Frame(gasLimit: 20_000)], 30_000);

        yield return Work("RecentRootThenSelfVerify_CountsBoth",
            [RecentRootFrame(), SelfVerifyFrame()], 120_000);

        yield return Work("ExpiryThenRecentRootThenOnlyVerifyThenPay_CountsAllFour",
            [ExpiryFrame(), RecentRootFrame(), OnlyVerifyFrame(), PayFrame(), Frame(FrameMode.Sender, gasLimit: 900_000)], 120_000);

        yield return Work("RecentRootThenDeployThenSelfVerify_CountsAllThree",
            [RecentRootFrame(), DefaultModeFrame(), SelfVerifyFrame()], 170_000);
        yield return Work("RecentRootThenFactoryDeployThenSelfVerify_SkipsBody",
            [RecentRootFrame(), FrameTxTestFrames.Deploy(50_000), SelfVerifyFrame(), Frame(FrameMode.Sender, gasLimit: 900_000)], 170_000);

        yield return Work("RecentRootAheadOfTheExpiryFrame_ChargesTheWholeList",
            [RecentRootFrame(), ExpiryFrame(), SelfVerifyFrame(), Frame(gasLimit: 900_000)], 1_050_000);
    }

    private static TxFrame RecentRootFrame(int tuples = 1, UInt256 value = default, ulong stateGasLimit = 0, FrameFlags flags = FrameFlags.None) =>
        new(FrameMode.Verify, flags, Eip8272Constants.RecentRootAddress, executionGasLimit: 20_000, stateGasLimit, value,
            new byte[tuples * Eip8272Constants.RecentRootTupleLength]);

    private static IEnumerable<TestCaseData> RecentRootPlacementCases()
    {
        static TestCaseData Placement(string name, bool misplaced, params TxFrame[] frames) =>
            new TestCaseData(frames, misplaced).SetName($"HasMisplacedRecentRootVerifyFrame_{name}");

        yield return Placement("NoRecentRootFrame_IsFalse", false, SelfVerifyFrame());
        yield return Placement("Leading_IsFalse", false, RecentRootFrame(), SelfVerifyFrame());
        yield return Placement("BehindTheExpiryFrame_IsFalse", false, ExpiryFrame(), RecentRootFrame(), SelfVerifyFrame());
        yield return Placement("MaxTuples_IsFalse", false, RecentRootFrame(Eip8272Constants.MaxRecentRootReferences), SelfVerifyFrame());
        yield return Placement("BehindTheSelfVerifyFrame_IsTrue", true, SelfVerifyFrame(), RecentRootFrame());
        yield return Placement("AheadOfTheExpiryFrame_IsLeftToTheExpiryPlacementRule", false, RecentRootFrame(), ExpiryFrame(), SelfVerifyFrame());
        yield return Placement("Repeated_IsTrue", true, RecentRootFrame(), RecentRootFrame(), SelfVerifyFrame());
        yield return Placement("NoTuples_IsTrue", true, RecentRootFrame(tuples: 0), SelfVerifyFrame());
        yield return Placement("TooManyTuples_IsTrue", true, RecentRootFrame(Eip8272Constants.MaxRecentRootReferences + 1), SelfVerifyFrame());
        yield return Placement("PartialTuple_IsTrue", true,
            new TxFrame(FrameMode.Verify, FrameFlags.None, Eip8272Constants.RecentRootAddress, gasLimit: 20_000, UInt256.Zero, new byte[Eip8272Constants.RecentRootTupleLength + 1]),
            SelfVerifyFrame());
        yield return Placement("CarryingValue_IsTrue", true, RecentRootFrame(value: 1), SelfVerifyFrame());
        yield return Placement("BudgetingStateGas_IsTrue", true, RecentRootFrame(stateGasLimit: 1), SelfVerifyFrame());
        yield return Placement("CarryingFlags_IsTrue", true, RecentRootFrame(flags: FrameFlags.ApprovePayment), SelfVerifyFrame());
    }

    [TestCaseSource(nameof(RecentRootPlacementCases))]
    public void HasMisplacedRecentRootVerifyFrame_AdmitsOneWellFormedFrameBehindTheOptionalExpiryFrame(TxFrame[] frames, bool expected)
    {
        Transaction tx = CreateValidFrameTx(t => t.Frames = frames);

        Assert.That(FrameTxValidation.HasMisplacedRecentRootVerifyFrame(tx), Is.EqualTo(expected));
    }

    [TestCase(false, true, TestName = "TryGetRecentRootTuples_BehindTheExpiryFrame_ReadsTheTuples")]
    [TestCase(true, false, TestName = "TryGetRecentRootTuples_BehindTheSelfVerifyFrame_FindsNone")]
    public void TryGetRecentRootTuples_ReadsOnlyTheAdmittedPosition(bool behindSelfVerify, bool expected)
    {
        TxFrame recentRoot = RecentRootFrame(tuples: 2);
        Transaction tx = CreateValidFrameTx(t => t.Frames = behindSelfVerify
            ? [ExpiryFrame(), SelfVerifyFrame(), recentRoot]
            : [ExpiryFrame(), recentRoot, SelfVerifyFrame()]);

        bool found = FrameTxValidation.TryGetRecentRootTuples(tx, out ReadOnlyMemory<byte> tuples);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.EqualTo(expected));
            Assert.That(tuples.Length, Is.EqualTo(expected ? recentRoot.Data.Length : 0));
        }
    }

    [TestCase(true, true, true)]
    [TestCase(false, true, false)]
    [TestCase(true, false, false)]
    public void HasRecognizedValidationPrefix_DeployFrameMustCreateTheSenderThroughTheFactory(bool targetsFactory, bool derivesSender, bool expected)
    {
        Address factory = Eip8141Constants.Eip7997FactoryAddress;
        byte[] data = new byte[Hash256.Size + 3];
        data[^1] = 0x01;
        Address created = Nethermind.Evm.ContractAddress.From(factory, data.AsSpan(0, Hash256.Size), data.AsSpan(Hash256.Size));
        Address sender = derivesSender ? created : TestItem.AddressA;
        Transaction tx = CreateValidFrameTx(candidate =>
        {
            candidate.SenderAddress = sender;
            candidate.Frames = [Frame(target: targetsFactory ? factory : TestItem.AddressB, data: data), SelfVerifyFrame()];
        });

        Assert.That(FrameTxValidation.HasRecognizedValidationPrefix(tx), Is.EqualTo(expected));
    }

    [TestCase(Hash256.Size - 1, false)]
    [TestCase(Hash256.Size, true)]
    public void HasRecognizedValidationPrefix_DeployFrameDataMustHoldASalt(int dataLength, bool expected)
    {
        byte[] data = new byte[dataLength];
        Address sender = Nethermind.Evm.ContractAddress.From(Eip8141Constants.Eip7997FactoryAddress, new byte[Hash256.Size], []);
        Transaction tx = CreateValidFrameTx(candidate =>
        {
            candidate.SenderAddress = sender;
            candidate.Frames = [Frame(target: Eip8141Constants.Eip7997FactoryAddress, data: data), SelfVerifyFrame()];
        });

        Assert.That(FrameTxValidation.HasRecognizedValidationPrefix(tx), Is.EqualTo(expected));
    }

    [TestCase(true, 0UL, true)]
    [TestCase(true, 1UL, false)]
    [TestCase(false, 1UL, true)]
    public void HasRecognizedValidationPrefix_DeployFrameRequiresAZeroNonce(bool deploy, ulong nonce, bool expected)
    {
        Transaction tx = CreateValidFrameTx(candidate =>
        {
            candidate.SenderAddress = FrameTxTestFrames.DeployedSender;
            candidate.Nonce = nonce;
            candidate.Frames = deploy ? [FrameTxTestFrames.Deploy(), SelfVerifyFrame()] : [SelfVerifyFrame()];
        });

        Assert.That(FrameTxValidation.HasRecognizedValidationPrefix(tx), Is.EqualTo(expected));
    }

    [TestCase(false, true)]
    [TestCase(true, false)]
    public void HasRecognizedValidationPrefix_VerifyThenPayOnlyWithoutADeployFrame(bool deploy, bool expected)
    {
        Transaction tx = CreateValidFrameTx(candidate =>
        {
            candidate.SenderAddress = FrameTxTestFrames.DeployedSender;
            TxFrame[] verifyThenPay = [Frame(FrameMode.Verify, FrameFlags.ApproveExecution), FrameTxTestFrames.Pay(TestItem.AddressB)];
            candidate.Frames = deploy ? [FrameTxTestFrames.Deploy(), .. verifyThenPay] : verifyThenPay;
        });

        Assert.That(FrameTxValidation.HasRecognizedValidationPrefix(tx), Is.EqualTo(expected));
    }

    [TestCaseSource(nameof(ValidationWorkCases))]
    public void ValidationWorkGas_BoundsThePrefixAndItsProofFrames(TxFrame[] frames, ulong expected)
    {
        Transaction tx = CreateValidFrameTx(t => (t.SenderAddress, t.Frames) = (FrameTxTestFrames.DeployedSender, frames));

        Assert.That(FrameTxValidation.ValidationWorkGas(tx), Is.EqualTo(expected));
    }

    private static IEnumerable<TestCaseData> AdmissionGasCases()
    {
        const ulong prefixAndIntrinsic = 100_000 + (ulong)Eip8141Constants.IntrinsicGasCost + (ulong)Eip8141Constants.PerFrameGasCost;
        static TestCaseData Admission(string name, Action<Transaction> mutate, ulong expected) =>
            new TestCaseData(mutate, expected).SetName($"AdmissionGas_{name}");

        yield return Admission("PrefixLimitsOnTopOfIntrinsicGas", static _ => { }, prefixAndIntrinsic);
        yield return Admission("FrameDataAtTheCalldataRate",
            static t => t.Frames = [new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 100_000, UInt256.Zero, new byte[] { 0, 1 })],
            prefixAndIntrinsic + GasCostOf.TxDataZero + GasCostOf.TxDataNonZeroEip2028);
        yield return Admission("OneAccessCostPerNonceKey", static t => t.NonceKeys = [UInt256.One, (UInt256)2], prefixAndIntrinsic + 2 * Eip8250Constants.KeyedNonceAccessCost);
        yield return Admission("AccountNonceAccessesNoNonceKey", static t => t.NonceKeys = [], prefixAndIntrinsic);
        yield return Admission("RecentRootFrameAtItsDeclaredLimit",
            static t => t.Frames = [RecentRootFrame(), SelfVerifyFrame()],
            prefixAndIntrinsic + (ulong)Eip8141Constants.PerFrameGasCost + 20_000 + Eip8272Constants.RecentRootTupleLength * GasCostOf.TxDataZero);
    }

    [TestCaseSource(nameof(AdmissionGasCases))]
    public void AdmissionGas_ChargesDataNonceKeysAndRecentRootsOnTopOfTheValidationPrefix(Action<Transaction> mutate, ulong expected)
    {
        IReleaseSpec spec = ReleaseSpecSubstitute.Create();
        spec.IsEip2028Enabled.Returns(true);
        spec.IsEip8250Enabled.Returns(true);
        spec.IsEip8272Enabled.Returns(true);

        Assert.That(FrameTxValidation.AdmissionGas(CreateValidFrameTx(mutate), spec), Is.EqualTo(expected));
    }

    [Test]
    public void TryGetExpiryDeadline_ReadsBigEndianDeadlineFromExpiryFrame()
    {
        const ulong expected = 0x0102_0304_0506_0708UL;
        byte[] data = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08];
        Transaction tx = CreateValidFrameTx(t => t.Frames =
        [
            new TxFrame(FrameMode.Verify, flags: FrameFlags.None, Eip8141Constants.ExpiryVerifierAddress, gasLimit: 30_000, UInt256.Zero, data),
            SelfVerifyFrame(),
        ]);

        bool found = FrameTxValidation.TryGetExpiryDeadline(tx, out ulong deadline);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.True);
            Assert.That(deadline, Is.EqualTo(expected));
        }
    }

    // The deadline is read from the leading frame alone, so a frame the placement rule bars carries none.
    [Test]
    public void TryGetExpiryDeadline_ExpiryFrameBehindTheLeadingFrame_ReturnsFalse()
    {
        byte[] data = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08];
        Transaction tx = CreateValidFrameTx(t => t.Frames =
        [
            SelfVerifyFrame(),
            new TxFrame(FrameMode.Verify, flags: FrameFlags.None, Eip8141Constants.ExpiryVerifierAddress, gasLimit: 30_000, UInt256.Zero, data),
        ]);

        bool found = FrameTxValidation.TryGetExpiryDeadline(tx, out ulong deadline);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.False);
            Assert.That(deadline, Is.EqualTo(0UL));
        }
    }

    [TestCase(0, false, TestName = "a leading expiry frame is correctly placed")]
    [TestCase(1, true, TestName = "an expiry frame behind the leading frame is misplaced")]
    [TestCase(2, true, TestName = "an expiry frame at the tail is misplaced")]
    public void HasMisplacedExpiryFrame_TracksTheExpiryFramePosition(int expiryIndex, bool expected)
    {
        List<TxFrame> frames = [SelfVerifyFrame(), DefaultModeFrame()];
        frames.Insert(expiryIndex, ExpiryFrame());

        Transaction tx = CreateValidFrameTx(t => t.Frames = [.. frames]);

        Assert.That(FrameTxValidation.HasMisplacedExpiryFrame(tx), Is.EqualTo(expected));
    }

    [Test]
    public void HasMisplacedExpiryFrame_WithoutAnExpiryFrame_IsFalse() =>
        Assert.That(FrameTxValidation.HasMisplacedExpiryFrame(CreateValidFrameTx(static _ => { })), Is.False);

    [Test]
    public void TryGetExpiryDeadline_WithoutExpiryFrame_ReturnsFalse()
    {
        Transaction tx = CreateValidFrameTx(static _ => { });

        bool found = FrameTxValidation.TryGetExpiryDeadline(tx, out ulong deadline);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.False);
            Assert.That(deadline, Is.EqualTo(0UL));
        }
    }

    [Test]
    public void TryGetExpiryDeadline_NoFrames_ReturnsFalse()
    {
        Transaction tx = new() { Type = TxType.FrameTx, Frames = null };

        bool found = FrameTxValidation.TryGetExpiryDeadline(tx, out ulong deadline);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.False);
            Assert.That(deadline, Is.EqualTo(0UL));
        }
    }

    [Test]
    public void TryCalculateGasBudget_AfterCalldataStatsAreMeasured_RepricesRatherThanReusingTheUnmeasuredMemo()
    {
        // A transaction built field by field over eth_sendTransaction carries no calldata statistics, so the
        // pool prices it from zero; measuring them later must not be answered from that first reading.
        IReleaseSpec spec = ReleaseSpecSubstitute.Create();
        spec.IsEip8250Enabled.Returns(true);
        Transaction tx = CreateValidFrameTx(static t => t.NonceKeys = [UInt256.One]);

        Assert.That(FrameTxValidation.TryCalculateGasBudget(tx, spec, out ulong unmeasuredIntrinsic, out _, out _), Is.True);

        tx.FrameCalldataStats = (ZeroBytes: 8, NonZeroBytes: 24);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxValidation.TryCalculateGasBudget(tx, spec, out ulong measuredIntrinsic, out _, out _), Is.True);

            Assert.That(measuredIntrinsic, Is.GreaterThan(unmeasuredIntrinsic),
                "the measured calldata must be priced, not served from the memo taken before it was set");
        }
    }

    /// <summary>EIP-8250 prices <c>nonce_calldata</c> for the empty key set too, which a decoded transaction carries as
    /// <see langword="null"/>.</summary>
    [Test]
    public void TryCalculateGasBudget_AfterEip8250_PricesTheNonceCalldataOfAnAbsentKeySetAsEmpty()
    {
        IReleaseSpec spec = ReleaseSpecSubstitute.Create();
        spec.IsEip8250Enabled.Returns(true);
        Transaction absent = FrameTxDecoderTests.EncodeDecode(CreateValidFrameTx(static _ => { }));
        Transaction empty = CreateValidFrameTx(static t => { t.NonceKeys = []; t.FrameCalldataStats = (ZeroBytes: 0, NonZeroBytes: 2); });
        Transaction unmeasured = CreateValidFrameTx(static _ => { });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(absent.NonceKeys, Is.Null);
            Assert.That(absent.FrameCalldataStats, Is.EqualTo(empty.FrameCalldataStats), "the decoder must measure an absent key set");
        }

#pragma warning disable NUnit2045 // Later checks require these output variables in the enclosing scope.
        Assert.That(FrameTxValidation.TryCalculateGasBudget(absent, spec, out ulong absentIntrinsic, out _, out _), Is.True);
        Assert.That(FrameTxValidation.TryCalculateGasBudget(empty, spec, out ulong emptyIntrinsic, out _, out _), Is.True);
        Assert.That(FrameTxValidation.TryCalculateGasBudget(unmeasured, spec, out ulong unmeasuredIntrinsic, out _, out _), Is.True);
#pragma warning restore NUnit2045
        using (Assert.EnterMultipleScope())
        {
            Assert.That(absentIntrinsic, Is.EqualTo(emptyIntrinsic));
            Assert.That(absentIntrinsic, Is.GreaterThan(unmeasuredIntrinsic));
        }
    }

    [TestCase(new ulong[] { }, 0ul)]
    [TestCase(new ulong[] { 0 }, 12_100ul)]
    [TestCase(new ulong[] { 1 }, 12_100ul)]
    [TestCase(new ulong[] { 1, 2 }, 24_200ul)]
    public void TryCalculateGasBudget_ChargesKeyedNonceAccessInIntrinsicGasAndTheCalldataFloor(ulong[] nonceKeys, ulong accessCost)
    {
        IReleaseSpec spec = ReleaseSpecSubstitute.Create();
        spec.IsEip7623Enabled.Returns(true);
        spec.IsEip8250Enabled.Returns(true);
        Transaction keyless = CreateValidFrameTx(static _ => { });
        Transaction keyed = CreateValidFrameTx(t => t.NonceKeys = Array.ConvertAll(nonceKeys, static key => (UInt256)key));

#pragma warning disable NUnit2045 // Later checks and actions require these output variables in the enclosing scope.
        Assert.That(FrameTxValidation.TryCalculateGasBudget(keyless, spec, out ulong keylessIntrinsic, out ulong keylessFloor, out _), Is.True);
#pragma warning restore NUnit2045
        Assert.That(FrameTxValidation.TryCalculateGasBudget(keyed, spec, out ulong intrinsic, out ulong floor, out _), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(intrinsic, Is.EqualTo(keylessIntrinsic + accessCost));
            Assert.That(floor, Is.EqualTo(keylessFloor + accessCost));
        }
    }

    /// <summary>A proof is priced by its length alone, as if every byte were non-zero, while its claim and every other
    /// frame's data are priced byte by byte; the floor prices every byte alike.</summary>
    [TestCase(FrameMode.Proof, true)]
    [TestCase(FrameMode.Default, false)]
    public void TryCalculateGasBudget_ProofPricedByLengthOnly(FrameMode mode, bool samePrice)
    {
        IReleaseSpec spec = ReleaseSpecSubstitute.Create();
        spec.IsEip7623Enabled.Returns(true);
        spec.IsEip7976Enabled.Returns(true);
        byte[] zeros = ProofData(0x01, 0x00);
        byte[] ones = ProofData(0x01, 0x00);
        Array.Fill(ones, (byte)0xff, TxFrame.MinClaimLength, ones.Length - TxFrame.MinClaimLength);
        Transaction zeroProof = CreateValidFrameTx(t => t.Frames = [Frame(mode, target: Eip8141Constants.Secp256k1VerifierAddress, data: zeros), SelfVerifyFrame()]);
        Transaction oneProof = CreateValidFrameTx(t => t.Frames = [Frame(mode, target: Eip8141Constants.Secp256k1VerifierAddress, data: ones), SelfVerifyFrame()]);

        bool zerosBudgeted = FrameTxValidation.TryCalculateGasBudget(zeroProof, spec, out ulong zerosIntrinsic, out ulong zerosFloor, out _);
        bool onesBudgeted = FrameTxValidation.TryCalculateGasBudget(oneProof, spec, out ulong onesIntrinsic, out ulong onesFloor, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(zerosBudgeted, Is.True);
            Assert.That(onesBudgeted, Is.True);
            Assert.That(zerosIntrinsic == onesIntrinsic, Is.EqualTo(samePrice));
            Assert.That(zerosFloor, Is.EqualTo(onesFloor));
        }
    }

    /// <summary>A proof frame's claim is priced byte by byte: <c>tokens_in(claim) + floor_tokens_in(proof)</c>.</summary>
    [Test]
    public void TryCalculateGasBudget_ProofFrameData_MatchesTheSpecFormula()
    {
        IReleaseSpec spec = ReleaseSpecSubstitute.Create();
        Transaction tx = CreateValidFrameTx(t => t.Frames = [ProofFrame(), SelfVerifyFrame()]);

        Assert.That(FrameTxValidation.TryCalculateGasBudget(tx, spec, out ulong intrinsic, out _, out _), Is.True);
        // The claim holds three non-zero bytes and 63 zero bytes; the 65-byte proof, all zeros, is priced as non-zero bytes.
        ulong nonZero = spec.GasCosts.TxDataNonZeroMultiplier;
        ulong tokens = 63 + 3 * nonZero + 65 * nonZero;
        Assert.That(intrinsic, Is.EqualTo((ulong)Eip8141Constants.IntrinsicGasCost + 2 * (ulong)Eip8141Constants.PerFrameGasCost + GasCostOf.TxDataZero * tokens));
    }

    /// <summary>EIP-8141: <c>calldata_floor_gas = FRAME_TX_INTRINSIC_COST + FLOOR_GAS_PER_BYTE * sum(len(rlp(frame)))</c>;
    /// the per-frame cost and the value cost stay on the standard side.</summary>
    [Test]
    public void TryCalculateGasBudget_CalldataFloor_PricesEveryEncodedFrameByte()
    {
        IReleaseSpec spec = FloorPricedSpec();
        spec.IsEip2780Enabled.Returns(true);
        TxFrame valueFrame = Frame(mode: FrameMode.Sender, target: TestItem.AddressB, value: UInt256.MaxValue, data: [0x01, 0x00, 0x02]);
        Transaction tx = CreateValidFrameTx(t => t.Frames = [SelfVerifyFrame(), valueFrame]);

        bool priced = FrameTxValidation.TryCalculateGasBudget(tx, spec, out _, out ulong floorGas, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(priced, Is.True);
            Assert.That(floorGas, Is.EqualTo((ulong)Eip8141Constants.IntrinsicGasCost + Eip8141Constants.FloorGasPerByte * EncodedFrameBytes(tx)));
        }
    }

    private static IEnumerable<TestCaseData> ProofFrameFloorCases()
    {
        yield return new TestCaseData(Eip8141Constants.Secp256k1VerifierAddress, 65 * 48UL + 99 * 64UL)
            .SetName("CalldataFloor_ProtocolVerifierProofAtProofRate");
        yield return new TestCaseData(Eip8141Constants.LeanSphincsVerifierAddress, 65 * 48UL + 99 * 64UL)
            .SetName("CalldataFloor_LeanSphincsVerifierProofAtProofRate");
        yield return new TestCaseData(TestItem.AddressC, 164 * 64UL)
            .SetName("CalldataFloor_ContractVerifierProofAtFloorRate");
        yield return new TestCaseData(null, 144 * 64UL)
            .SetName("CalldataFloor_SenderVerifierProofAtFloorRate");
    }

    /// <summary>EIP-8141 sums <c>len(rlp(frame))</c> over every frame at the floor rate, except the proof of a
    /// protocol verifier it defines, which it prices at <c>PROOF_FLOOR_GAS_PER_BYTE</c>.</summary>
    [TestCaseSource(nameof(ProofFrameFloorCases))]
    public void TryCalculateGasBudget_CalldataFloor_PricesTheProofFrameEncoding(Address? verifier, ulong expectedFrameFloor)
    {
        IReleaseSpec spec = FloorPricedSpec();
        TxFrame proofFrame = new(FrameMode.Proof, FrameFlags.None, verifier, 3_100, UInt256.Zero, ProofData(0x01, 0x00));
        Transaction tx = CreateValidFrameTx(t => t.Frames = [proofFrame, SelfVerifyFrame()]);
        Transaction withoutProof = CreateValidFrameTx(t => t.Frames = [SelfVerifyFrame()]);

#pragma warning disable NUnit2045 // Later checks require these output variables in the enclosing scope.
        Assert.That(FrameTxValidation.TryCalculateGasBudget(tx, spec, out _, out ulong floorGas, out _), Is.True);
        Assert.That(FrameTxValidation.TryCalculateGasBudget(withoutProof, spec, out _, out ulong floorGasWithoutProof, out _), Is.True);
#pragma warning restore NUnit2045
        using (Assert.EnterMultipleScope())
        {
            Assert.That(proofFrame.Proof.Length, Is.EqualTo(65));
            Assert.That(floorGas - floorGasWithoutProof, Is.EqualTo(expectedFrameFloor));
        }
    }

    private static ulong EncodedFrameBytes(Transaction tx)
    {
        ulong contentBytes = 0;
        foreach (TxFrame frame in tx.Frames!)
        {
            contentBytes += (ulong)TxFrameDecoder.Instance.Encode(frame).Length;
        }

        return contentBytes;
    }

    private static IEnumerable<TestCaseData> EncodedLengthCases()
    {
        yield return new TestCaseData(new TxFrame(FrameMode.Sender, FrameFlags.None, TestItem.AddressA, 0, 0, UInt256.One << 255, default), 62)
            .SetName("EncodedLength_SenderFrameWithFullWordValue");
        yield return new TestCaseData(new TxFrame(FrameMode.Default, FrameFlags.None, null, 0, 0, UInt256.Zero, new byte[1000]), 1013)
            .SetName("EncodedLength_LongFormDataAndFrameHeaders");
        yield return new TestCaseData(new TxFrame(FrameMode.Default, FrameFlags.None, null, 127, 128, UInt256.Zero, new byte[] { 0x7f }), 10)
            .SetName("EncodedLength_SingleByteIntegersAndData");
        yield return new TestCaseData(new TxFrame(FrameMode.Default, FrameFlags.None, null, ulong.MaxValue, 0, UInt256.Zero, new byte[] { 0x80 }), 18)
            .SetName("EncodedLength_SingleHighByteData");
        yield return new TestCaseData(new TxFrame(FrameMode.Default, FrameFlags.None, null, 0, 0, UInt256.Zero, new byte[47]), 56)
            .SetName("EncodedLength_FrameContentOfFiftyFiveBytes");
        yield return new TestCaseData(new TxFrame(FrameMode.Default, FrameFlags.None, null, 0, 0, UInt256.Zero, new byte[48]), 58)
            .SetName("EncodedLength_FrameContentOfFiftySixBytes");
        yield return new TestCaseData(new TxFrame(FrameMode.Default, FrameFlags.None, null, 0, 0, UInt256.Zero, new byte[55]), 65)
            .SetName("EncodedLength_DataOfFiftyFiveBytes");
        yield return new TestCaseData(new TxFrame(FrameMode.Default, FrameFlags.None, null, 0, 0, UInt256.Zero, new byte[56]), 67)
            .SetName("EncodedLength_DataOfFiftySixBytes");
        yield return new TestCaseData(new TxFrame(FrameMode.Proof, FrameFlags.None, Eip8141Constants.LeanSphincsVerifierAddress, 0, 0, UInt256.Zero, new byte[TxFrame.MinClaimLength + 5682]), 5781)
            .SetName("EncodedLength_LeanSphincsProofFrame");
    }

    [TestCaseSource(nameof(EncodedLengthCases))]
    public void EncodedLength_MatchesTheFrameEncoding(TxFrame frame, int expected)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.EncodedLength, Is.EqualTo(expected));
            Assert.That(TxFrameDecoder.Instance.Encode(frame), Has.Length.EqualTo(expected));
        }
    }

    // The frame gas sum stays within 2^64 - 1 but the intrinsic gas added to it does not, so these budgets pass
    // ulong.MaxValue. They saturate there rather than fail.
    private static IEnumerable<TestCaseData> SaturatedBudgetCases()
    {
        // The shape of EELS test_frame_gas_sum_bound_transaction[sum_2_pow_64_minus_one].
        yield return new TestCaseData(new[] { BudgetFrame(10_000, 0), BudgetFrame(10_000, ulong.MaxValue - 20_000) }, false)
            .SetName("TryCalculateGasBudget_FrameGasSumAtItsMaximum_SaturatesTheBudget");
        // The intrinsic gas plus the frame gas saturates here too, so this case passes whether the floor reservation
        // wraps or saturates.
        yield return new TestCaseData(new[] { BudgetFrame(0, ulong.MaxValue) }, false)
            .SetName("TryCalculateGasBudget_StateGasAtTheMaximum_SaturatesTheBudget");
        // Calldata lifts the floor above the intrinsic gas, so the calldata floor plus the state gas passes
        // ulong.MaxValue while the intrinsic gas plus the frame gas stays 1000 below it.
        byte[] calldata = new byte[100];
        FrameTxValidation.TryCalculateGasBudget(
            CreateValidFrameTx(t => t.Frames = [BudgetFrame(0, 0, calldata)]), FloorPricedSpec(), out ulong intrinsicGas, out _, out _);
        yield return new TestCaseData(new[] { BudgetFrame(0, ulong.MaxValue - intrinsicGas - 1000, calldata) }, false)
            .SetName("TryCalculateGasBudget_CalldataFloorPlusStateGasPastTheMaximum_SaturatesTheFloorReservation");
        yield return new TestCaseData(new[] { BudgetFrame(ulong.MaxValue, 0) }, true)
            .SetName("TryCalculateGasBudget_ExecutionGasAtTheMaximum_SaturatesTheExecutionReservation");
    }

    [TestCaseSource(nameof(SaturatedBudgetCases))]
    public void TryCalculateGasBudget_PastUlongMaxValue_SaturatesRatherThanFailing(TxFrame[] frames, bool executionSaturates)
    {
        IReleaseSpec spec = FloorPricedSpec();
        Transaction tx = CreateValidFrameTx(t => t.Frames = frames);
        ulong executionSum = 0;
        ulong stateSum = 0;
        foreach (TxFrame frame in frames)
        {
            executionSum += frame.ExecutionGasLimit;
            stateSum += frame.StateGasLimit;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxValidation.TryCalculateGasBudget(tx, spec, out ulong intrinsicGas, out ulong floorGas, out ulong maxGas), Is.True);
            Assert.That(maxGas, Is.EqualTo(ulong.MaxValue));
            Assert.That(FrameTxValidation.TryCalculateBlockGasReservations(tx, spec, out ulong execution, out ulong state), Is.True);
            Assert.That(state, Is.EqualTo(stateSum));
            Assert.That(execution, Is.EqualTo(executionSaturates ? ulong.MaxValue : Math.Max(intrinsicGas + executionSum, floorGas)));
        }
    }

    private static IReleaseSpec FloorPricedSpec()
    {
        IReleaseSpec spec = ReleaseSpecSubstitute.Create();
        spec.IsEip7623Enabled.Returns(true);
        return spec;
    }

    private static TxFrame BudgetFrame(ulong executionGasLimit, ulong stateGasLimit, byte[]? data = null) =>
        new(FrameMode.Default, FrameFlags.None, target: null, executionGasLimit, stateGasLimit, UInt256.Zero, data);
}
