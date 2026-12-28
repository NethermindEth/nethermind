// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Text.Json.Serialization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Int256;
using Nethermind.Evm;
using Nethermind.Serialization.Json;

namespace Nethermind.JsonRpc.Modules.Parity
{
    public class ParityTransaction
    {
        public Hash256? Hash { get; set; }
        public UInt256? Nonce { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public Hash256? BlockHash { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public UInt256? BlockNumber { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public UInt256? TransactionIndex { get; set; }
        public Address? From { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public Address? To { get; set; }
        public UInt256? Value { get; set; }
        public UInt256? GasPrice { get; set; }
        public ulong? Gas { get; set; }
        public byte[] Input { get; set; } = [];
        public byte[] Raw { get; set; } = [];
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public Address? Creates { get; set; }
        [JsonConverter(typeof(PublicKeyConverter))]
        public PublicKey? PublicKey { get; set; }
        public ulong? ChainId { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public object? Condition { get; set; }
        public Memory<byte> R { get; set; }
        public Memory<byte> S { get; set; }
        public UInt256 V { get; set; }
        public UInt256 StandardV { get; set; }

        public ParityTransaction()
        {
        }

        /// <summary>Maps a transaction to the Parity representation.</summary>
        /// <remarks>
        /// An EIP-8141 frame transaction has no envelope signature, so <see cref="R"/>/<see cref="S"/> are
        /// reported absent and <see cref="V"/>/<see cref="StandardV"/> zero rather than fabricated; its
        /// <see cref="ChainId"/> comes from the explicit field the signed payload carries.
        /// </remarks>
        public ParityTransaction(Transaction transaction, byte[] raw, PublicKey? publicKey,
            Hash256? blockHash = null, UInt256? blockNumber = null, UInt256? txIndex = null, IReleaseSpec? pendingSpec = null)
        {
            Hash = transaction.Hash;
            Nonce = transaction.Nonce;
            BlockHash = blockHash;
            BlockNumber = blockNumber;
            TransactionIndex = txIndex;
            From = transaction.SenderAddress;
            To = transaction.IsContractCreation ? null : transaction.To;
            Value = transaction.Value;
            GasPrice = transaction.GasPrice;
            Gas = pendingSpec is not null && transaction.Frames is not null && FrameTxValidation.TryCalculateGasBudget(transaction, pendingSpec, out _, out _, out ulong frameGas)
                ? frameGas
                : transaction.GasLimit;
            Raw = raw;
            Input = transaction.Data.AsArray();
            PublicKey = publicKey;
            if (transaction.Signature is { } signature)
            {
                // A typed transaction's v is 27 + yParity, so only a legacy one carries its chain id in v (EIP-155).
                ChainId = transaction.Type == TxType.Legacy ? signature.ChainId : transaction.ChainId;
                R = signature.R;
                S = signature.S;
                V = (UInt256)signature.V;
                StandardV = signature.RecoveryId;
            }
            else
            {
                ChainId = transaction.ChainId;
            }

            // TKS: it does not seem to work with CREATE2
            Creates = transaction.CreatesTopLevelContract ? ContractAddress.From(transaction.SenderAddress, transaction.Nonce) : null;
        }
    }
}
