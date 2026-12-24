// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json;

namespace Ethereum.Test.Base
{
    public class TestEngineNewPayloadsJson
    {
        public JsonElement[] Params { get; set; } = null!;
        public string? NewPayloadVersion { get; set; }
        public string? ForkChoiceUpdatedVersion { get; set; }
        public string? ValidationError { get; set; }
        // EIP-7805: expected PayloadStatusV2.inclusionListSatisfied; only meaningful for a VALID payload.
        public bool? InclusionListSatisfied { get; set; }

        public ExecutionWitnessJson? ExecutionWitness { get; set; }
        public bool? ExecutionWitnessMutated { get; set; }

        /// <summary>
        /// The JSON-RPC error code the fixture expects <c>engine_newPayloadV*</c> to answer with
        /// instead of a payload status, or null when the payload is expected to be validated.
        /// </summary>
        public string? ErrorCode { get; set; }

        public class ParamsExecutionPayload
        {
            public string ParentHash { get; set; } = null!;
            public string FeeRecipient { get; set; } = null!;
            public string StateRoot { get; set; } = null!;
            public string ReceiptsRoot { get; set; } = null!;
            public string LogsBloom { get; set; } = null!;
            public string BlockNumber { get; set; } = null!;
            public string GasLimit { get; set; } = null!;
            public string GasUsed { get; set; } = null!;
            public string Timestamp { get; set; } = null!;
            public string ExtraData { get; set; } = null!;
            public string PrevRandao { get; set; } = null!;
            public string BaseFeePerGas { get; set; } = null!;
            public string? BlobGasUsed { get; set; }
            public string? ExcessBlobGas { get; set; }
            public string BlockHash { get; set; } = null!;
            public string[] Transactions { get; set; } = null!;
            public JsonElement[]? Withdrawals { get; set; }
            public string? BlockAccessList { get; set; }
            public string? SlotNumber { get; set; }
        }
    }
}
