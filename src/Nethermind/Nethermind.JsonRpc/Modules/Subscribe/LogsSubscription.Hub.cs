// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.JsonRpc.Modules.Eth;

namespace Nethermind.JsonRpc.Modules.Subscribe;

public partial class LogsSubscription
{
    private readonly record struct Location(int Receipt, int Log, int Position);

    private sealed class MatchedLogs(ReceiptsEventArgs e, Location first)
    {
        public readonly ReceiptsEventArgs Event = e;
        public readonly Location First = first;
        public List<Location>? Locations;
    }

    /// <summary>Dispatches a block's matching logs to each subscriber.</summary>
    /// <remarks>Each subscriber queues one entry per matching block, regardless of log count. Blocks without matches use no queue capacity.</remarks>
    internal sealed class Hub(IReceiptMonitor monitor) : SubscriptionHub<LogsSubscription, Hub.Index>
    {
        private const int MaxIndexKeysPerGroup = 64;
        // Bound queued match metadata when many overlapping filters accept every log in a block.
        private const int MaxCachedLocationsPerBlock = 4096;

        internal sealed class Group(LogsSubscription first)
        {
            public SubscriptionBucket<LogsSubscription> Members = new(first);
        }

        internal sealed class Index
        {
            public readonly Dictionary<AddressAsKey, SubscriptionBucket<Group>> ByAddress = [];
            public readonly Dictionary<(int Slot, ValueHash256 Topic), SubscriptionBucket<Group>> ByTopic = [];
            public readonly List<Group> Scan = [];
            public Group? All;
            public Group? Single;
            public int TopicSlots;
        }

        protected override void Attach() => monitor.ReceiptsInserted += OnReceipts;
        protected override void Detach() => monitor.ReceiptsInserted -= OnReceipts;

        protected override Index BuildSnapshot(HashSet<LogsSubscription> members)
        {
            Dictionary<Filter, Group> groups = [with(FilterComparer.Instance)];
            Index index = new();
            foreach (LogsSubscription sub in members)
            {
                if (!groups.TryGetValue(sub._predicate, out Group? group))
                {
                    groups.Add(sub._predicate, group = new(sub));
                    IndexGroup(index, group);
                }
                else group.Members.Add(sub);
                index.Single = groups.Count == 1 ? group : null;
            }
            return index;
        }

        private static void IndexGroup(Index index, Group group)
        {
            Filter predicate = group.Members.First._predicate;
            int keys = predicate.Address?.Count ?? int.MaxValue;
            int selected = -1;
            Hash256[]? selectedTopics = null;
            int slot = 0;
            foreach (Hash256[]? values in predicate.Topics!)
            {
                // Prefer an address or indexed argument over an equally broad event signature.
                if (values is { Length: > 0 } && (values.Length < keys || (slot > 0 && values.Length == keys)))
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
                    foreach (AddressAsKey key in predicate.Address!) SubscriptionBucket<Group>.AddTo(index.ByAddress, key, group);
                else
                {
                    foreach (Hash256 topic in selectedTopics!) SubscriptionBucket<Group>.AddTo(index.ByTopic, (selected, topic.ValueHash256), group);
                    index.TopicSlots = Math.Max(index.TopicSlots, selected + 1);
                }
            }
            else if (slot == 0 && predicate.Address is null) index.All = group;
            else index.Scan.Add(group);
        }

        private void OnReceipts(object? sender, ReceiptsEventArgs e)
        {
            if (e.TxReceipts.Length == 0) return;
            Index index = Snapshot();
            if (index.Single is { } single)
            {
                LogsSubscription sub = single.Members.First;
                if (!sub._filter.Matches(e.BlockHeader.Bloom!)) return;
                if (single.Members.Count == 1)
                {
                    // The send loop can finish a lone subscriber's scan without holding up canonical receipt dispatch.
                    foreach (Location first in sub.StreamMatches(e, default))
                    {
                        Dispatch(single, new(e, first));
                        break;
                    }
                    return;
                }
            }

            Dictionary<Group, MatchedLogs>? matched = null;
            int remaining = MaxCachedLocationsPerBlock;
            if (index.All is { } all)
            {
                for (int r = 0; r < e.TxReceipts.Length; r++)
                {
                    if (e.TxReceipts[r].Logs is not { Length: > 0 }) continue;
                    Dispatch(all, new(e, new(r, 0, 0)));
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
                    if (index.Single is null || index.Single.Members.First._filter.Matches(receipt.Bloom!))
                    {
                        for (int l = 0; l < logs.Length; l++)
                        {
                            LogEntry log = logs[l];
                            Location location = new(r, l, position + l);
                            if (index.ByAddress.Count != 0 && index.ByAddress.TryGetValue(log.Address, out SubscriptionBucket<Group> addresses))
                                Match(addresses, log, location);
                            for (int slot = 0; slot < Math.Min(index.TopicSlots, log.Topics.Length); slot++)
                                if (index.ByTopic.TryGetValue((slot, log.Topics[slot].ValueHash256), out SubscriptionBucket<Group> groups))
                                    Match(groups, log, location);
                        }
                    }
                    position += logs.Length;
                }
            }

            foreach (Group group in index.Scan) Scan(group);

            if (matched is null) return;
            foreach ((Group group, MatchedLogs matches) in matched) Dispatch(group, matches);

            void Scan(Group group)
            {
                LogsSubscription sub = group.Members.First;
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

            void Match(SubscriptionBucket<Group> groups, LogEntry log, Location location)
            {
                for (int i = 0; i < groups.Count; i++)
                {
                    Group group = groups[i];
                    if (group.Members.First._filter.Accepts(log)) Record(group, location);
                }
            }

            bool Record(Group group, Location location)
            {
                matched ??= [];
                if (!matched.TryGetValue(group, out MatchedLogs? matches))
                    matched.Add(group, matches = new(e, location));
                if (remaining == 0)
                {
                    matches.Locations = null;
                    return false;
                }
                remaining--;
                (matches.Locations ??= []).Add(location);
                return true;
            }
        }

        private static void Dispatch(Group group, MatchedLogs matches)
        {
            BlockHeader header = matches.Event.BlockHeader;
            for (int i = 0; i < group.Members.Count; i++)
            {
                LogsSubscription sub = group.Members[i];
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
