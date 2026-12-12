// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Facade.Filters.Topics;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Int256;

namespace Nethermind.Facade.Filters
{
    public class LogFilter(
        UInt256 id,
        BlockParameter fromBlock,
        BlockParameter toBlock,
        AddressFilter addressFilter,
        TopicsFilter topicsFilter)
        : FilterBase(id)
    {
        public AddressFilter AddressFilter { get; } = addressFilter;
        public TopicsFilter TopicsFilter { get; } = topicsFilter;
        public BlockParameter FromBlock { get; } = fromBlock;
        public BlockParameter ToBlock { get; } = toBlock;
        public bool UseIndex { get; set; } = true;

        /// <summary>Whether the filter selects the single block of a <c>blockHash</c>, rather than a range.</summary>
        public bool IsBlockHashFilter => FromBlock.Type == BlockParameterType.BlockHash && FromBlock.Equals(ToBlock);

        public bool AcceptsAnyBlock =>
            AddressFilter.Addresses.Count == 0 &&
            TopicsFilter.AcceptsAnyBlock;

        public bool Accepts(LogEntry logEntry) => AddressFilter.Accepts(logEntry.Address) && TopicsFilter.Accepts(logEntry);

        public bool Matches(Core.Bloom bloom) => AddressFilter.Matches(bloom) && TopicsFilter.Matches(bloom);

        public bool Matches(ref BloomStructRef bloom) => AddressFilter.Matches(ref bloom) && TopicsFilter.Matches(ref bloom);

        public bool Accepts(ref LogEntryStructRef logEntry) => AddressFilter.Accepts(ref logEntry.Address) && TopicsFilter.Accepts(ref logEntry);
    }
}
