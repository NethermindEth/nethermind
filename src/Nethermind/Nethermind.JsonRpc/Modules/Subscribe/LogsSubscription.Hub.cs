// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Facade.Eth;
using Nethermind.JsonRpc.Modules.Eth;

namespace Nethermind.JsonRpc.Modules.Subscribe;

public partial class LogsSubscription
{
    private readonly record struct Location(int Receipt, int Log, int Position);

    private sealed class MatchedLogs(ReceiptsEventArgs e, Location first, IDictionary<string, JsonElement>? extraFields)
    {
        public readonly ReceiptsEventArgs Event = e;
        public readonly Location First = first;
        public readonly IDictionary<string, JsonElement>? ExtraFields = extraFields;
        public List<Location>? Locations;
    }

    /// <summary>Dispatches a block's matching logs to each subscriber.</summary>
    /// <remarks>Each subscriber queues one entry per matching block, regardless of log count. Blocks without matches use no queue capacity.</remarks>
    internal sealed class Hub(IReceiptMonitor monitor, IRpcBlockFieldsProvider rpcBlockFieldsProvider) : SubscriptionHub<LogsSubscription, Hub.Index>
    {
        private const int MaxIndexKeysPerGroup = 64;
        // Bound queued match metadata when many overlapping filters accept every log in a block.
        private const int MaxCachedLocationsPerBlock = 4096;

        private readonly SubscriptionGroups<Filter, LogsSubscription> _groups = new(FilterComparer.Instance);
        private readonly ImmutableDictionary<AddressAsKey, SubscriptionBucket<Filter>>.Builder _byAddress = ImmutableDictionary.CreateBuilder<AddressAsKey, SubscriptionBucket<Filter>>();
        private readonly ImmutableDictionary<(int Slot, ValueHash256 Topic), SubscriptionBucket<Filter>>.Builder _byTopic = ImmutableDictionary.CreateBuilder<(int, ValueHash256), SubscriptionBucket<Filter>>();
        private readonly ImmutableHashSet<Filter>.Builder _scan = ImmutableHashSet.CreateBuilder<Filter>();
        private Filter? _all;
        private readonly int[] _topicGroupCounts = new int[Filter.MaxTopicSlots];
        private int _topicSlotMask;

        internal sealed record Index(
            ImmutableDictionary<Filter, SubscriptionBucket<LogsSubscription>> Members,
            ImmutableDictionary<AddressAsKey, SubscriptionBucket<Filter>> ByAddress,
            ImmutableDictionary<(int Slot, ValueHash256 Topic), SubscriptionBucket<Filter>> ByTopic,
            ImmutableHashSet<Filter> Scan, Filter? All, int TopicSlotMask)
        {
            public readonly SubscriptionBucket<LogsSubscription>? Single = Members.Count == 1 ? Members.Values.First() : null;
        }

        protected override void Attach() => monitor.ReceiptsInserted += OnReceipts;
        protected override void Detach() => monitor.ReceiptsInserted -= OnReceipts;

        protected override Index BuildSnapshot(HashSet<LogsSubscription> members) =>
            new(_groups.Snapshot(), _byAddress.ToImmutable(), _byTopic.ToImmutable(), _scan.ToImmutable(), _all, _topicSlotMask);

        protected override void MembershipChanged(LogsSubscription member, bool added)
        {
            if (_groups.Update(member._predicate, member, added) is not { } predicate) return;
            int keys = predicate.Address?.Count ?? int.MaxValue;
            int selected = -1;
            Hash256[]? selectedTopics = null;
            int slot = 0;
            foreach (Hash256[]? values in predicate.Topics!)
            {
                // Prefer an address or indexed argument over an equally broad event signature.
                if (slot < _topicGroupCounts.Length && values is { Length: > 0 } && (values.Length < keys || (slot > 0 && values.Length == keys)))
                {
                    keys = values.Length;
                    selected = slot;
                    selectedTopics = values;
                }
                slot++;
            }

            if (keys <= MaxIndexKeysPerGroup)
            {
                if (selected == -1)
                    foreach (AddressAsKey key in predicate.Address!) SubscriptionBucket<Filter>.Update(_byAddress, key, predicate, added);
                else
                {
                    foreach (Hash256 topic in selectedTopics!) SubscriptionBucket<Filter>.Update(_byTopic, (selected, topic.ValueHash256), predicate, added);
                    _topicGroupCounts[selected] += added ? 1 : -1;
                    if (added) _topicSlotMask |= 1 << selected;
                    else if (_topicGroupCounts[selected] == 0) _topicSlotMask &= ~(1 << selected);
                }
            }
            else if (slot == 0 && predicate.Address is null) _all = added ? predicate : null;
            else if (added) _scan.Add(predicate);
            else _scan.Remove(predicate);
        }

        private void OnReceipts(object? sender, ReceiptsEventArgs e)
        {
            if (e.TxReceipts.Length == 0) return;
            Index index = Snapshot();
            bool extraFieldsResolved = false;
            IDictionary<string, JsonElement>? extraFields = null;
            if (index.Single is { } single)
            {
                LogsSubscription sub = single.First;
                if (!sub._filter.Matches(e.BlockHeader.Bloom!)) return;
                if (single.IsSingle)
                {
                    // The send loop can finish a lone subscriber's scan without holding up canonical receipt dispatch.
                    foreach (Location first in sub.StreamMatches(e, default))
                    {
                        Dispatch(single, new(e, first, ExtraFields()));
                        break;
                    }
                    return;
                }
            }

            Dictionary<Filter, MatchedLogs>? matched = null;
            int remaining = MaxCachedLocationsPerBlock;
            if (index.All is { } all)
            {
                for (int r = 0; r < e.TxReceipts.Length; r++)
                {
                    if (e.TxReceipts[r].Logs is not { Length: > 0 }) continue;
                    Dispatch(index.Members[all], new(e, new(r, 0, 0), ExtraFields()));
                    break;
                }
            }

            if (index.ByAddress.Count != 0 || index.ByTopic.Count != 0)
            {
                int position = 0;
                for (int r = 0; r < e.TxReceipts.Length; r++)
                {
                    TxReceipt receipt = e.TxReceipts[r];
                    if (receipt.Logs is not { Length: > 0 } logs) continue;
                    if (index.Single is not { } only || only.First._filter.Matches(receipt.Bloom!))
                    {
                        for (int l = 0; l < logs.Length; l++)
                        {
                            LogEntry log = logs[l];
                            Location location = new(r, l, position + l);
                            if (index.ByAddress.Count != 0 && index.ByAddress.TryGetValue(log.Address, out SubscriptionBucket<Filter> addresses))
                                Match(addresses, log, location);
                            for (int slots = index.TopicSlotMask; slots != 0; slots &= slots - 1)
                            {
                                int slot = BitOperations.TrailingZeroCount((uint)slots);
                                if (slot >= log.Topics.Length) break;
                                if (index.ByTopic.TryGetValue((slot, log.Topics[slot].ValueHash256), out SubscriptionBucket<Filter> groups))
                                    Match(groups, log, location);
                            }
                        }
                    }
                    position += logs.Length;
                }
            }

            foreach (Filter group in index.Scan) Scan(group);

            if (matched is null) return;
            foreach ((Filter group, MatchedLogs matches) in matched) Dispatch(index.Members[group], matches);

            void Scan(Filter group)
            {
                LogsSubscription sub = index.Members[group].First;
                if (!sub._filter.Matches(e.BlockHeader.Bloom!)) return;
                int position = 0;
                for (int r = 0; r < e.TxReceipts.Length; r++)
                {
                    TxReceipt receipt = e.TxReceipts[r];
                    if (receipt.Logs is not { Length: > 0 } logs) continue;
                    if (sub._filter.Matches(receipt.Bloom!))
                        for (int l = 0; l < logs.Length; l++)
                            if (sub._filter.Accepts(logs[l]) && !Record(group, new(r, l, position + l))) return;
                    position += logs.Length;
                }
            }

            void Match(SubscriptionBucket<Filter> groups, LogEntry log, Location location)
            {
                foreach (Filter group in groups)
                    if (index.Members[group].First._filter.Accepts(log)) Record(group, location);
            }

            bool Record(Filter group, Location location)
            {
                matched ??= [];
                if (!matched.TryGetValue(group, out MatchedLogs? matches))
                    matched.Add(group, matches = new(e, location, ExtraFields()));
                if (remaining == 0)
                {
                    matches.Locations = null;
                    return false;
                }
                remaining--;
                (matches.Locations ??= []).Add(location);
                return true;
            }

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

        private static void Dispatch(SubscriptionBucket<LogsSubscription> members, MatchedLogs matches)
        {
            BlockHeader header = matches.Event.BlockHeader;
            foreach (LogsSubscription sub in members)
            {
                try
                {
                    if (!sub.IsWithinBound(sub._filter.FromBlock, header, true) || !sub.IsWithinBound(sub._filter.ToBlock, header, false)) continue;
                    sub.ScheduleAction(sub._send, matches);
                }
                catch (Exception ex)
                {
                    if (sub._logger.IsError) sub._logger.Error(sub.GetErrorMsg(), ex);
                }
            }
        }
    }
}
