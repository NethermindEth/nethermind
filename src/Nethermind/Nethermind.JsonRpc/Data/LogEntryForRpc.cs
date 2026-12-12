// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Text.Json;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.Json;

namespace Nethermind.JsonRpc.Data
{
    [GenerateJsonWriter]
    public class LogEntryForRpc
    {
        public bool? Removed { get; set; }
        public long? LogIndex { get; set; }
        public long? TransactionIndex { get; set; }
        public Hash256 TransactionHash { get; set; }
        public Hash256 BlockHash { get; set; }
        public ulong? BlockNumber { get; set; }
        public ulong? BlockTimestamp { get; set; }
        /// <inheritdoc cref="Nethermind.Facade.Eth.BlockForRpc.ExtraFields"/>
        [JsonExtensionData]
        public IDictionary<string, JsonElement>? ExtraFields { get; set; }
        public Address Address { get; set; }
        public byte[] Data { get; set; }
        public Hash256[] Topics { get; set; }

        public LogEntry ToLogEntry() => new(Address, Data, Topics);
    }
}
