// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Nethermind.Consensus.Decoders;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.TxPool;

namespace Nethermind.Consensus.Transactions;

public class InclusionListTxSource(
    IEthereumEcdsa ecdsa,
    ISpecProvider specProvider,
    ITxValidator txValidator,
    ILogManager logManager,
    IProfile2EligibilityReplayer? profile2Replayer = null) : IInclusionListTxSource
{
    // Lazy<T> defaults to ExecutionAndPublication: constructed once even under racing FCUs.
    private readonly Lazy<InclusionListDecoder> _decoder = new(() => new InclusionListDecoder(ecdsa, specProvider, logManager));
    private readonly ILogger _logger = logManager.GetClassLogger<InclusionListTxSource>();

    // Keyed by the build's PayloadAttributes array so a concurrent FCU can't leak another build's IL;
    // weak keys collect with the build.
    private readonly ConditionalWeakTable<byte[][], Lazy<MempoolTransaction[]>> _decodedByAttributes = [];

    private readonly ConditionalWeakTable<byte[][][], Lazy<DecodedInclusionLists>> _decodedSeparateListsByAttributes = [];

    /// <summary>A build's lists decoded twice over: as one deduplicated sequence ordered for production, and
    /// position by position for the per-IL VERIFY budget fill.</summary>
    private sealed record DecodedInclusionLists(MempoolTransaction[] ForProduction, Transaction[][] ByPosition, IReleaseSpec Spec)
    {
        /// <summary>The fill, computed once; every improvement of one build asks again.</summary>
        public StrongBox<IReadOnlySet<Hash256AsKey>?>? Profile2Candidates;
    }

    /// <inheritdoc/>
    /// <remarks>Once Profile 2 is active, a frame transaction no committee position's VERIFY budget fill admits is
    /// not offered: its omission is excused (EIP-8369 § Profile 2 omission claims), so the build never runs its VERIFY.</remarks>
    // gasLimit is ignored: the downstream tx selection pipeline enforces it.
    public IEnumerable<MempoolTransaction> GetTransactions(BlockHeader parent, BlockHeader targetBlock, ulong gasLimit, PayloadAttributes? payloadAttributes = null, bool filterSource = false)
    {
        if (TryGetDecoded(payloadAttributes, out DecodedInclusionLists? separate))
        {
            return Eip8369Profile2.IsActive(separate.Spec)
                ? WithoutUnadmittedFrameTransactions(separate.ForProduction, GetProfile2Candidates(payloadAttributes))
                : separate.ForProduction;
        }

        if (payloadAttributes?.InclusionListTransactions is not { Length: > 0 } il) return [];
        if (!_decodedByAttributes.TryGetValue(il, out Lazy<MempoolTransaction[]>? decoded))
        {
            // A miss means Set was never called for these attributes, e.g. an oversized IL that
            // engine_forkchoiceUpdatedV5 already warned about; debug-level as this runs once per improvement.
            if (_logger.IsDebug) _logger.Debug($"No inclusion list for this build ({il.Length} entries) — building without it.");
            return [];
        }

        try
        {
            return decoded.Value;
        }
        catch (Exception ex) when (ex is RlpReaderException or ArgumentException)
        {
            // Lazy caches the failure, so a malformed list is reported once per build, not per improvement.
            if (_logger.IsWarn) _logger.Warn($"Discarding malformed inclusion list ({ex.GetType().Name}: {ex.Message}); building without it.");
            return [];
        }
    }

    /// <inheritdoc/>
    /// <remarks>Decoding and sender recovery are deferred to the first <see cref="GetTransactions"/> call, so
    /// a forkchoice update that never starts a build pays nothing.</remarks>
    public void Set(byte[][] inclusionListTransactions, IReleaseSpec spec)
        => _decodedByAttributes.AddOrUpdate(inclusionListTransactions,
            new Lazy<MempoolTransaction[]>(() => Array.ConvertAll(
                OrderForProduction(FilterUnusable(_decoder.Value.DecodeAndRecover(inclusionListTransactions, spec), spec)),
                static tx => (MempoolTransaction)tx)));

    private static IEnumerable<MempoolTransaction> WithoutUnadmittedFrameTransactions(MempoolTransaction[] transactions, IReadOnlySet<Hash256AsKey>? admitted)
    {
        foreach (MempoolTransaction tx in transactions)
        {
            if (!tx.SupportsFrames || (admitted is not null && tx.Hash is not null && admitted.Contains(tx.Hash))) yield return tx;
        }
    }

    public IReadOnlySet<Hash256AsKey>? GetProfile2Candidates(PayloadAttributes? payloadAttributes)
    {
        if (!TryGetDecoded(payloadAttributes, out DecodedInclusionLists? decoded)) return null;
        if (decoded.Profile2Candidates is { } cached) return cached.Value;

        IReleaseSpec spec = decoded.Spec;
        // EIP-7805: before Profile 2 is active no entry is a candidate, so the build claims nothing.
        if (!Eip8369Profile2.IsActive(spec)) return null;
        Func<Transaction, bool> signaturesValid = profile2Replayer is not null
            ? tx => profile2Replayer.AreSignaturesValid(tx, spec)
            : tx => Profile2EligibilityReplayer.AreSignaturesValid(tx, ecdsa, spec);
        HashSet<Hash256AsKey> admitted = Eip8369Profile2.AdmitByVerifyBudget(InclusionLists.InFillOrder(decoded.ByPosition), Eip8369Constants.MaxVerifyGasPerTx, signaturesValid,
            tx => Eip8369InclusionListValidator.Profile2StaticChecks.IsWellFormed(tx, spec));
        IReadOnlySet<Hash256AsKey>? candidates = admitted.Count > 0 ? admitted : null;
        decoded.Profile2Candidates = new(candidates);
        return candidates;
    }

    private bool TryGetDecoded(PayloadAttributes? payloadAttributes, [NotNullWhen(true)] out DecodedInclusionLists? decoded)
    {
        decoded = null;
        if (payloadAttributes?.InclusionLists is not { } inclusionLists || InclusionLists.IsEmpty(inclusionLists)) return false;
        if (!_decodedSeparateListsByAttributes.TryGetValue(inclusionLists, out Lazy<DecodedInclusionLists>? lazy))
        {
            // A miss means Set was never called for these attributes; debug-level as this runs once per improvement.
            if (_logger.IsDebug) _logger.Debug("No inclusion lists for this build — building without them.");
            return false;
        }

        try
        {
            decoded = lazy.Value;
            return true;
        }
        catch (Exception ex) when (ex is RlpReaderException or ArgumentException)
        {
            // Lazy caches the failure, so malformed lists are reported once per build, not per improvement.
            if (_logger.IsWarn) _logger.Warn($"Discarding malformed inclusion lists ({ex.GetType().Name}: {ex.Message}); building without them.");
            return false;
        }
    }

    /// <inheritdoc/>
    /// <remarks>Decoding and sender recovery are deferred to the first <see cref="GetTransactions"/> call, so
    /// a forkchoice update that never starts a build pays nothing.</remarks>
    public void Set(byte[][][] inclusionLists, IReleaseSpec spec)
        => _decodedSeparateListsByAttributes.AddOrUpdate(inclusionLists,
            new Lazy<DecodedInclusionLists>(() =>
            {
                Transaction[][] byPosition = _decoder.Value.DecodeAndRecover(inclusionLists, spec);
                return new DecodedInclusionLists(Array.ConvertAll(OrderForProduction(FilterUnusable(InclusionLists.Distinct(byPosition), spec)),
                    static tx => (MempoolTransaction)tx), byPosition, spec);
            }));

    // Nonce order within a sender lets a shuffled IL go in on the first pass.
    // Ordering by first-appearance rather than address avoids favouring low-address senders.
    private static Transaction[] OrderForProduction(Transaction[] txs)
    {
        if (txs.Length < 2) return txs;

        // Unrecoverable senders can never be included; group them together under Zero.
        Dictionary<AddressAsKey, int> firstSeen = [with(txs.Length)];
        int next = 0;
        foreach (Transaction tx in txs)
            if (firstSeen.TryAdd(tx.SenderAddress ?? Address.Zero, next)) next++;

        Array.Sort(txs, (a, b) =>
        {
            int bySender = firstSeen[a.SenderAddress ?? Address.Zero].CompareTo(firstSeen[b.SenderAddress ?? Address.Zero]);
            return bySender != 0 ? bySender : a.Nonce.CompareTo(b.Nonce);
        });
        return txs;
    }

    // Blob IL entries carry no ShardBlobNetworkWrapper, so including one would make getPayloadV6
    // unusable for the consensus client. Ill-formed entries are dropped with the same check as the pool.
    private Transaction[] FilterUnusable(Transaction[] txs, IReleaseSpec spec)
    {
        int kept = 0;
        for (int i = 0; i < txs.Length; i++)
            if (!IsBlobCarrying(txs[i]) && txValidator.IsWellFormed(txs[i], spec)) txs[kept++] = txs[i];
        return kept == txs.Length ? txs : txs[..kept];
    }

    /// <summary>Whether <paramref name="tx"/> would need a blob sidecar the inclusion list cannot carry.</summary>
    /// <remarks>
    /// An inclusion list is decoded from the canonical form, where the blob hashes are all that marks an
    /// EIP-8141 blob-carrying frame transaction, so the type-3-only <see cref="Transaction.SupportsBlobs"/>
    /// does not cover it on its own.
    /// </remarks>
    private static bool IsBlobCarrying(Transaction tx) => tx.SupportsBlobs || tx.CarriesBlobs;

    public bool SupportsBlobs => false;
}
