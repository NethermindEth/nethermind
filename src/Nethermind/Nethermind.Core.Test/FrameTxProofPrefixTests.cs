// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using NUnit.Framework;
using static Nethermind.Core.Test.Builders.FrameTxTestFrames;

namespace Nethermind.Core.Test;

public class FrameTxProofPrefixTests
{
    private static TxFrame Proof() =>
        new(FrameMode.Proof, FrameFlags.None, TestItem.AddressC, 50_000, UInt256.Zero, new byte[FrameTxValidation.ProofClaimLength + 65]);

    [Test]
    public void RecognizedPrefixLength_ProofThenSelfVerify_SkipsTheProofFrame() =>
        Assert.That(FrameTxValidation.RecognizedPrefixLength([Proof(), SelfVerify()], TestItem.AddressA), Is.EqualTo(2));

    [Test]
    public void RecognizedPrefixLength_ProofsThenExpiryThenSelfVerify_SkipsProofsAndExpiry() =>
        Assert.That(FrameTxValidation.RecognizedPrefixLength([Proof(), Proof(), Expiry(), SelfVerify()], TestItem.AddressA), Is.EqualTo(4));

    [Test]
    public void RecognizedPrefixLength_ProofThenOnlyVerifyThenPay_Recognized() =>
        Assert.That(FrameTxValidation.RecognizedPrefixLength([Proof(), OnlyVerify(), Pay()], TestItem.AddressA), Is.EqualTo(3));

    [Test]
    public void ApprovalSearchStart_ProofThenExpiryThenDeploy_StartsAfterTheDeployFrame() =>
        Assert.That(FrameTxValidation.ApprovalSearchStart([Proof(), Expiry(), Deploy(), SelfVerify()]), Is.EqualTo(3));

    [Test]
    public void RecognizedPrefixLength_ProofThenExecutionThenSelfVerify_Unrecognized() =>
        Assert.That(FrameTxValidation.RecognizedPrefixLength([Proof(), Execution(), SelfVerify()], TestItem.AddressA), Is.Null);

    [Test]
    public void RecognizedPrefixLength_ExpiryThenProofThenSelfVerify_Unrecognized() =>
        Assert.That(FrameTxValidation.RecognizedPrefixLength([Expiry(), Proof(), SelfVerify()], TestItem.AddressA), Is.Null);

    [Test]
    public void TryGetExpiryDeadline_ExpiryBehindProofFrames_ReadsItsDeadline()
    {
        Transaction tx = FrameTx(Proof(), Proof(), ExpiryAt(77), SelfVerify());

        bool found = FrameTxValidation.TryGetExpiryDeadline(tx, out ulong deadline);

        Assert.That((found, deadline), Is.EqualTo((true, 77UL)));
    }

    [Test]
    public void TryGetRecentRootTuples_RecentRootBehindProofAndExpiry_Found()
    {
        TxFrame recentRoot = RecentRootVerify(10_000, (Keccak.Zero.ValueHash256, 1, Keccak.OfAnEmptyString.ValueHash256));
        Transaction tx = FrameTx(Proof(), Expiry(), recentRoot, SelfVerify());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxValidation.TryGetRecentRootTuples(tx, out _), Is.True);
            Assert.That(FrameTxValidation.HasMisplacedRecentRootVerifyFrame(tx), Is.False);
            Assert.That(FrameTxValidation.HasRecognizedValidationPrefix(tx), Is.True);
        }
    }
}
