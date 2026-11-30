// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Precompiles;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.Forks;
using Nethermind.TxPool.Filters;
using NSubstitute;
using NUnit.Framework;
using static Nethermind.Core.Test.Builders.FrameTxTestFrames;

namespace Nethermind.TxPool.Test;

public class FrameTxProofClaimFilterTests
{
    private const ulong ProofGas = 50_000;

    private static readonly EthereumEcdsa Ecdsa = new(TestBlockchainIds.ChainId);

    private static TxFrame ProofFrame(byte[]? key = null, ulong gasLimit = ProofGas)
    {
        byte[] paddedKey = new byte[32];
        TestItem.AddressA.Bytes.CopyTo(paddedKey.AsSpan(12));
        return new TxFrame(FrameMode.Proof, FrameFlags.None, PrecompiledAddresses.Secp256k1Verifier, gasLimit, UInt256.Zero,
            Bytes.Concat(key ?? paddedKey, new byte[32], new byte[65]));
    }

    private static TxFrame ApprovingFrame() =>
        new(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 100_000, UInt256.Zero, new byte[] { 0 });

    private static Transaction Signed(params TxFrame[] frames)
    {
        Transaction tx = FrameTx(frames);
        tx.FrameSignatures = null;
        SignProof(tx, 0);
        return tx;
    }

    private static void SignProof(Transaction tx, int frameIndex)
    {
        ValueHash256 sigHash = FrameTxSigHash.ComputeValue(tx);
        Signature signature = Ecdsa.Sign(TestItem.PrivateKeyA, in sigHash);
        Span<byte> proof = MemoryMarshal.AsMemory(tx.Frames![frameIndex].Data).Span[64..];
        proof[0] = signature.RecoveryId;
        signature.Bytes.CopyTo(proof[1..]);
    }

    private static AcceptTxResult Accept(Transaction tx)
    {
        IChainHeadSpecProvider specProvider = Substitute.For<IChainHeadSpecProvider>();
        specProvider.GetCurrentHeadSpec().Returns(Eip8141ProofPrototype.Instance);
        FrameTxProofClaimFilter filter = new(specProvider, LimboLogs.Instance.GetClassLogger<FrameTxProofClaimFilterTests>());
        TxFilteringState state = new(tx, Substitute.For<IAccountStateProvider>(), Eip8141ProofPrototype.Instance);
        return filter.Accept(tx, ref state, TxHandlingOptions.None);
    }

    [Test]
    public void Accept_HoldingPrecompileClaim_Accepted()
        => Assert.That(Accept(Signed(ProofFrame(), ApprovingFrame())), Is.EqualTo(AcceptTxResult.Accepted));

    [Test]
    public void Accept_FailingPrecompileClaim_Rejected()
    {
        Transaction tx = Signed(ProofFrame(), ApprovingFrame());
        MemoryMarshal.AsMemory(tx.Frames![0].Data).Span[^1] ^= 1;

        Assert.That(Accept(tx), Is.EqualTo(AcceptTxResult.FrameTxProofClaimInvalid));
    }

    [Test]
    public void Accept_PrecompileClaimWithTooLittleGas_Rejected()
        => Assert.That(Accept(Signed(ProofFrame(gasLimit: 2_999), ApprovingFrame())), Is.EqualTo(AcceptTxResult.FrameTxProofClaimInvalid));

    [Test]
    public void Accept_FailingClaimAfterHoldingClaim_Rejected()
    {
        Transaction tx = Signed(ProofFrame(), ProofFrame(), ApprovingFrame());
        MemoryMarshal.AsMemory(tx.Frames![1].Data).Span[^1] ^= 1;
        SignProof(tx, 0);

        Assert.That(Accept(tx), Is.EqualTo(AcceptTxResult.FrameTxProofClaimInvalid));
    }

    [Test]
    public void Accept_ContractVerifierClaim_LeftToSimulation()
    {
        TxFrame contractProof = new(FrameMode.Proof, FrameFlags.None, TestItem.AddressC, ProofGas, UInt256.Zero, new byte[96]);

        Assert.That(Accept(FrameTx(contractProof, ApprovingFrame())), Is.EqualTo(AcceptTxResult.Accepted));
    }

    [Test]
    public void Accept_FrameTxWithoutProofFrames_Accepted()
        => Assert.That(Accept(FrameTx(ApprovingFrame())), Is.EqualTo(AcceptTxResult.Accepted));
}
