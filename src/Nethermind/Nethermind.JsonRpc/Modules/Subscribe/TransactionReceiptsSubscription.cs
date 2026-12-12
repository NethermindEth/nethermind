// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text.Json;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Facade.Eth;
using Nethermind.JsonRpc.Data;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.Logging;

namespace Nethermind.JsonRpc.Modules.Subscribe;

public class TransactionReceiptsSubscription : Subscription
{
    private readonly Hub _hub;
    private readonly HashSet<ValueHash256>? _filterHashes;
    private readonly ReceiptsEventPayloadCache<HashSet<ValueHash256>>.Membership _payloads;
    private readonly Func<Batch, Task> _send;

    public TransactionReceiptsSubscription(
        IJsonRpcDuplexClient jsonRpcDuplexClient,
        IReceiptMonitor receiptCanonicalityMonitor,
        IBlockTree blockTree,
        ISpecProvider specProvider,
        ILogManager logManager,
        TransactionHashesFilter? filter)
        : this(jsonRpcDuplexClient, receiptCanonicalityMonitor, blockTree, specProvider, logManager, CreatePayloadCache(), filter)
    {
    }

    internal TransactionReceiptsSubscription(
        IJsonRpcDuplexClient jsonRpcDuplexClient,
        IReceiptMonitor receiptCanonicalityMonitor,
        IBlockTree blockTree,
        ISpecProvider specProvider,
        ILogManager logManager,
        ReceiptsEventPayloadCache<HashSet<ValueHash256>> payloads,
        TransactionHashesFilter? filter,
        Hub? hub = null)
        : base(jsonRpcDuplexClient, MaxQueuedBlocks)
    {
        ArgumentNullException.ThrowIfNull(receiptCanonicalityMonitor);
        ArgumentNullException.ThrowIfNull(blockTree);
        ArgumentNullException.ThrowIfNull(specProvider);
        ArgumentNullException.ThrowIfNull(logManager);

        _hub = hub ?? new(receiptCanonicalityMonitor, specProvider, NullRpcBlockFieldsProvider.Instance);
        _logger = logManager.GetClassLogger<TransactionReceiptsSubscription>();

        // Validate max 200 hashes
        if (filter?.TransactionHashes is not null && filter.TransactionHashes.Count > 200)
        {
            throw new ArgumentException("Cannot subscribe to more than 200 transaction hashes at once.");
        }

        _filterHashes = filter?.TransactionHashes is { } hashes ? [.. hashes] : null;

        _payloads = payloads.Join(_filterHashes);
        _send = PublishReceipts;
        if (_filterHashes?.Count != 0) _hub.Add(this);
        if (_logger.IsTrace) _logger.Trace($"TransactionReceipts subscription {Id} will track ReceiptsInserted.");
    }

    /// <summary>Creates the cache the receipts subscriptions of one factory share their serialized receipts through.</summary>
    internal static ReceiptsEventPayloadCache<HashSet<ValueHash256>> CreatePayloadCache() =>
        new(static e => e.TxReceipts.Length, HashSet<ValueHash256>.CreateSetComparer());

    private sealed record Batch(ReceiptsEventArgs Event, IReleaseSpec Spec, IDictionary<string, JsonElement>? ExtraFields, List<(int Receipt, int FirstLog)>? Matches = null);

    internal sealed class Hub(IReceiptMonitor monitor, ISpecProvider specProvider, IRpcBlockFieldsProvider rpcBlockFieldsProvider)
        : SubscriptionHub<TransactionReceiptsSubscription, Hub.Index>
    {
        private readonly SubscriptionGroups<HashSet<ValueHash256>, TransactionReceiptsSubscription> _groups = new(HashSet<ValueHash256>.CreateSetComparer());
        private readonly ImmutableHashSet<TransactionReceiptsSubscription>.Builder _all = ImmutableHashSet.CreateBuilder<TransactionReceiptsSubscription>();
        private readonly ImmutableDictionary<ValueHash256, SubscriptionBucket<HashSet<ValueHash256>>>.Builder _byHash =
            ImmutableDictionary.CreateBuilder<ValueHash256, SubscriptionBucket<HashSet<ValueHash256>>>();

        internal sealed record Index(
            ImmutableHashSet<TransactionReceiptsSubscription> AllReceipts,
            ImmutableDictionary<ValueHash256, SubscriptionBucket<HashSet<ValueHash256>>> ByHash,
            ImmutableDictionary<HashSet<ValueHash256>, SubscriptionBucket<TransactionReceiptsSubscription>> Members);

        protected override void Attach() => monitor.ReceiptsInserted += OnReceipts;
        protected override void Detach() => monitor.ReceiptsInserted -= OnReceipts;

        protected override Index BuildSnapshot(HashSet<TransactionReceiptsSubscription> members) =>
            new(_all.ToImmutable(), _byHash.ToImmutable(), _groups.Snapshot());

        protected override void MembershipChanged(TransactionReceiptsSubscription member, bool added)
        {
            if (member._filterHashes is not { } hashes)
            {
                if (added) _all.Add(member);
                else _all.Remove(member);
            }
            else if (_groups.Update(hashes, member, added) is { } group)
            {
                foreach (ValueHash256 hash in group)
                    SubscriptionBucket<HashSet<ValueHash256>>.Update(_byHash, hash, group, added);
            }
        }

        private void OnReceipts(object? sender, ReceiptsEventArgs e)
        {
            if (e.WasRemoved || e.TxReceipts is not { Length: > 0 }) return;
            Index index = Snapshot();
            bool extraFieldsResolved = false;
            IDictionary<string, JsonElement>? extraFields = null;
            IReleaseSpec? spec = null;
            if (index.AllReceipts.Count > 0)
            {
                Batch all = new(e, spec = specProvider.GetSpec(e.BlockHeader), ExtraFields());
                foreach (TransactionReceiptsSubscription sub in index.AllReceipts) sub.ScheduleAction(sub._send, all);
            }

            if (index.ByHash.Count == 0) return;
            Dictionary<HashSet<ValueHash256>, Batch>? matched = null;
            int firstLog = 0;
            for (int i = 0; i < e.TxReceipts.Length; i++)
            {
                TxReceipt receipt = e.TxReceipts[i];
                if (receipt.TxHash is { } hash && index.ByHash.TryGetValue(hash.ValueHash256, out SubscriptionBucket<HashSet<ValueHash256>> groups))
                {
                    foreach (HashSet<ValueHash256> group in groups)
                    {
                        matched ??= [];
                        if (!matched.TryGetValue(group, out Batch? batch))
                            matched.Add(group, batch = new(e, spec ??= specProvider.GetSpec(e.BlockHeader), ExtraFields(), []));
                        batch.Matches!.Add((i, e.LogIndexPerReceipt ? 0 : firstLog));
                    }
                }
                firstLog += receipt.Logs?.Length ?? 0;
            }
            if (matched is null) return;
            foreach ((HashSet<ValueHash256> group, Batch batch) in matched)
                foreach (TransactionReceiptsSubscription sub in index.Members[group])
                    sub.ScheduleAction(sub._send, batch);

            IDictionary<string, JsonElement>? ExtraFields()
            {
                if (!extraFieldsResolved)
                {
                    extraFields = rpcBlockFieldsProvider.GetFields(e.BlockHeader)?.Contents;
                    extraFieldsResolved = true;
                }

                return extraFields;
            }
        }
    }

    private async Task PublishReceipts(Batch batch)
    {
        ReceiptsEventArgs e = batch.Event;
        EventPayloads payloads = _payloads.ForEvent(e);
        using ArrayPoolList<object> receipts = new(batch.Matches?.Count ?? e.TxReceipts.Length);
        if (batch.Matches is { } matches)
        {
            foreach ((int receipt, int firstLog) in matches)
                receipts.Add(CreateReceiptPayload(payloads, receipt, e, batch.Spec, batch.ExtraFields, firstLog));
        }
        else
        {
            int firstLog = 0;
            for (int i = 0; i < e.TxReceipts.Length; i++)
            {
                receipts.Add(CreateReceiptPayload(payloads, i, e, batch.Spec, batch.ExtraFields, e.LogIndexPerReceipt ? 0 : firstLog));
                firstLog += e.TxReceipts[i].Logs?.Length ?? 0;
            }
        }

        using JsonRpcResult result = CreateSubscriptionMessage(receipts);
        await JsonRpcDuplexClient.SendJsonRpcResult(result);

        if (_logger.IsTrace) _logger.Trace($"TransactionReceipts subscription {Id} sent {receipts.Count} receipts of block {e.BlockHeader.Number}.");
    }

    private static object CreateReceiptPayload(EventPayloads payloads, int position, ReceiptsEventArgs e, IReleaseSpec spec, IDictionary<string, JsonElement>? extraFields, int cumulativeLogIndex)
    {
        if (payloads.TryGet(position, out SerializedJson payload)) return payload;

        TxReceipt receipt = e.TxReceipts[position];
        ReceiptForRpc receiptForRpc = new(
            receipt.TxHash!,
            receipt,
            e.BlockHeader.Timestamp,
            e.Transactions?[position].GetGasInfo(spec, e.BlockHeader) ?? default,
            cumulativeLogIndex,
            extraFields
        );

        return payloads.Stores ? payloads.Store(position, receiptForRpc) : receiptForRpc;
    }

    public override string Type => SubscriptionType.EthSubscription.TransactionReceipts;

    public override void Dispose()
    {
        _hub.Remove(this);
        _payloads.Dispose();
        base.Dispose();
        if (_logger.IsTrace) _logger.Trace($"TransactionReceipts subscription {Id} will no longer track ReceiptsInserted.");
    }
}
