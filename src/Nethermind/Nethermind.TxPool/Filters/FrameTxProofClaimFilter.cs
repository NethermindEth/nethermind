// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Precompiles;
using Nethermind.Core.Specs;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;

namespace Nethermind.TxPool.Filters;

/// <summary>Rejects an EIP-8141 frame transaction with a PROOF frame whose verifier-precompile claim does not hold.</summary>
/// <remarks>Such a claim depends on no state, so it is checked in frame order, stopping at the first failure, before any state is read.</remarks>
internal sealed class FrameTxProofClaimFilter(IChainHeadSpecProvider specProvider, ILogger logger) : IIncomingTxFilter
{
    private const int KeyLength = 32;

    public AcceptTxResult Accept(Transaction tx, ref TxFilteringState state, TxHandlingOptions txHandlingOptions)
    {
        if (!tx.SupportsFrames || tx.Frames is null) return AcceptTxResult.Accepted;

        IReleaseSpec spec = specProvider.GetCurrentHeadSpec();
        if (!spec.IsEip8141ProofModeEnabled) return AcceptTxResult.Accepted;

        ValueHash256? sigHash = null;
        foreach (TxFrame frame in tx.Frames)
        {
            if (frame.Mode != FrameMode.Proof) break;

            IPrecompile? precompile = VerifierPrecompile(frame.Target ?? tx.SenderAddress);
            if (precompile is null) continue;

            byte[] input = frame.Data.ToArray();
            if (input.AsSpan(KeyLength, KeyLength).IsZero())
            {
                sigHash ??= FrameTxSigHash.ComputeValue(tx);
                sigHash.Value.Bytes.CopyTo(input.AsSpan(KeyLength));
            }

            if (!ProofClaimVerifier.TryVerifyPrecompile(precompile, input, frame.ExecutionGasLimit, spec, out string? error))
            {
                Metrics.PendingTransactionsFrameTxProofClaimInvalid++;
                if (logger.IsTrace) logger.Trace($"Skipped adding transaction {tx.ToString("  ")}, {error}.");
                return AcceptTxResult.FrameTxProofClaimInvalid;
            }
        }

        return AcceptTxResult.Accepted;
    }

    private static IPrecompile? VerifierPrecompile(Address? address) =>
        address == PrecompiledAddresses.Secp256k1Verifier ? Secp256k1VerifierPrecompile.Instance
        : address == PrecompiledAddresses.P256Verifier ? P256VerifierPrecompile.Instance
        : address == PrecompiledAddresses.LeanSphincsVerifier ? LeanSphincsVerifierPrecompile.Instance
        : null;
}
