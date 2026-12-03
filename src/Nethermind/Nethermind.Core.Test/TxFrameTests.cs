// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using NUnit.Framework;

namespace Nethermind.Core.Test;

public class TxFrameTests
{
    [Test]
    public void WithGasLimits_KeepsTheStrippedProof([Values] bool stripped)
    {
        byte[] claim = new byte[TxFrame.ClaimLength];
        TxFrame frame = stripped
            ? TxFrame.CreateStripped(FrameMode.Proof, FrameFlags.ProofCommit, TestItem.AddressB, 100, 0, 0, claim, 40, TestItem.KeccakC)
            : new TxFrame(FrameMode.Proof, FrameFlags.None, TestItem.AddressB, 100, 0, 0, new byte[TxFrame.ClaimLength + 40]);

        TxFrame copy = frame.WithGasLimits(7, 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(copy.ExecutionGasLimit, Is.EqualTo(7));
            Assert.That(copy.IsProofStripped, Is.EqualTo(stripped));
            Assert.That(copy.DataLength, Is.EqualTo(TxFrame.ClaimLength + 40));
            Assert.That(copy.StrippedProofDigest, Is.EqualTo(stripped ? (ValueHash256?)TestItem.KeccakC.ValueHash256 : null));
        }
    }
}
