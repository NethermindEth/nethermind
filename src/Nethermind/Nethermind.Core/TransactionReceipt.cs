// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Core.Attributes;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

namespace Nethermind.Core
{
    public class TxReceipt
    {
        private Bloom? _bloom;

        public TxReceipt()
        {
        }

        public TxReceipt(TxReceipt other)
        {
            TxType = other.TxType;
            StatusCode = other.StatusCode;
            BlockNumber = other.BlockNumber;
            BlockHash = other.BlockHash;
            TxHash = other.TxHash;
            Index = other.Index;
            GasUsed = other.GasUsed;
            GasUsedTotal = other.GasUsedTotal;
            ExecutionGasUsed = other.ExecutionGasUsed;
            BlockGasUsed = other.BlockGasUsed;
            StorageGasUsed = other.StorageGasUsed;
            EffectiveGasPrice = other.EffectiveGasPrice;
            Sender = other.Sender;
            ContractAddress = other.ContractAddress;
            Recipient = other.Recipient;
            ReturnValue = other.ReturnValue;
            PostTransactionState = other.PostTransactionState;
            Bloom = other.Bloom;
            Logs = other.Logs;
            Error = other.Error;
            Payer = other.Payer;
            FrameReceipts = other.FrameReceipts;
        }

        /// <summary>
        /// EIP-2718 transaction type
        /// </summary>
        public TxType TxType { get; set; }

        /// <summary>
        ///     EIP-658
        /// </summary>
        public byte StatusCode { get; set; }
        public ulong BlockNumber { get; set; }
        public Hash256? BlockHash { get; set; }
        public Hash256? TxHash { get; set; }
        public int Index { get; set; }
        public ulong GasUsed { get; set; }
        public ulong GasUsedTotal { get; set; }

        // Diagnostic-only fields. NOT part of the consensus receipt RLP - the receipt
        // encoders in Nethermind.Serialization.Rlp write only StatusCode, GasUsed,
        // GasUsedTotal, Bloom, Logs explicitly, so these new properties do not affect
        // receipts root or block hashes. They are surfaced solely in the diagnostic
        // JSON dump (BlockTraceDumper) to aid investigation of EIP-7778/EIP-8037
        // gas-accounting issues.
        /// <summary>EIP-7778 pre-refund gas used by block-level gas accounting (execution dim).</summary>
        public ulong BlockGasUsed { get; set; }
        /// <summary>EIP-8037 state-dim gas (storage / state-mutating ops) used by block accounting.</summary>
        public ulong StorageGasUsed { get; set; }
        /// <summary>Post-refund execution gas without EIP-7976 floor adjustment (OperationGas). Not the EIP-8037 execution-dimension block-accounting figure — see <see cref="BlockGasUsed"/>.</summary>
        public ulong ExecutionGasUsed { get; set; }
        /// <summary>Effective gas price after EIP-1559 baseFee adjustment - computed at receipt-build time.</summary>
        public UInt256 EffectiveGasPrice { get; set; }

        public Address? Sender { get; set; }
        public Address? ContractAddress { get; set; }
        public Address? Recipient { get; set; }

        [Todo(Improve.Refactor, "Receipt tracer?")]
        public byte[]? ReturnValue { get; set; }

        /// <summary>
        ///     Removed in EIP-658
        /// </summary>
        public Hash256? PostTransactionState { get; set; }
        [AllowNull]
        public Bloom Bloom { get => _bloom ?? CalculateBloom(); set => _bloom = value; }
        public LogEntry[]? Logs { get; set; }
        public string? Error { get; set; }

        /// <summary>
        /// EIP-8141: the account that paid the transaction fees; determined at execution time.
        /// </summary>
        public Address? Payer { get; set; }

        /// <summary>
        /// EIP-8141: per-frame receipt entries. For frame transactions <see cref="Logs"/> holds the
        /// union of all frame logs so bloom calculation and log indexing keep working internally.
        /// </summary>
        public TxFrameReceipt[]? FrameReceipts { get; set; }


        internal static int BloomBatchSize => KeccakHash.MaxBatchWidth >= 4 ? 8 : 1;

        internal static void CalculateBlooms(ReadOnlySpan<TxReceipt> receipts)
        {
            if (BloomBatchSize == 1)
            {
                foreach (TxReceipt receipt in receipts)
                    receipt.CalculateBloom();
                return;
            }

            while (!receipts.IsEmpty)
            {
                TxReceipt first = receipts[0];
                if (first.Logs is { Length: 0 })
                {
                    first._bloom = Bloom.Empty;
                    receipts = receipts[1..];
                    continue;
                }

                if (receipts.Length == 1 || first.Logs is { Length: >= 8 })
                {
                    first.CalculateBloom();
                    receipts = receipts[1..];
                    continue;
                }

                int count = Math.Min(BloomBatchSize, receipts.Length);
                CalculateBatch(receipts[..count]);
                receipts = receipts[count..];
            }
        }

        [System.Runtime.CompilerServices.SkipLocalsInit]
        private static void CalculateBatch(ReadOnlySpan<TxReceipt> receipts)
        {
            Span<byte> bits = stackalloc byte[8 * Bloom.ByteLength];
            Bloom.Batcher.Init(out Bloom.Batcher batcher);
            for (int i = 0; i < receipts.Length; i++)
            {
                if (receipts[i].Logs is not { Length: > 0 } logs)
                    continue;

                int offset = i * Bloom.ByteLength;
                bits.Slice(offset, Bloom.ByteLength).Clear();
                foreach (LogEntry log in logs)
                {
                    batcher.AddAddressAtOffset(log.Address.Bytes, offset, bits);
                    foreach (Hash256 topic in log.Topics)
                        batcher.AddTopicAtOffset(topic.Bytes, offset, bits);
                }
            }

            batcher.FlushAtOffsets(bits);
            for (int i = 0; i < receipts.Length; i++)
            {
                TxReceipt receipt = receipts[i];
                receipt._bloom = receipt.Logs switch
                {
                    null => new Bloom(),
                    { Length: 0 } => Bloom.Empty,
                    _ => new Bloom(bits.Slice(i * Bloom.ByteLength, Bloom.ByteLength))
                };
            }
        }

        public Bloom CalculateBloom()
            => _bloom = Logs?.Length == 0 ? Bloom.Empty : new Bloom(Logs);
    }

    public ref struct TxReceiptStructRef(TxReceipt receipt)
    {
        /// <summary>
        /// EIP-2718 transaction type
        /// </summary>
        public TxType TxType { get; set; } = receipt.TxType;

        /// <summary>
        ///     EIP-658
        /// </summary>
        public byte StatusCode { get; set; } = receipt.StatusCode;
        public ulong BlockNumber { get; set; } = receipt.BlockNumber;
        public Hash256StructRef BlockHash = (receipt.BlockHash ?? Keccak.Zero).ToStructRef();
        public Hash256StructRef TxHash = (receipt.TxHash ?? Keccak.Zero).ToStructRef();
        public int Index { get; set; } = receipt.Index;
        public ulong GasUsed { get; set; } = receipt.GasUsed;
        public ulong GasUsedTotal { get; set; } = receipt.GasUsedTotal;
        public AddressStructRef Sender = (receipt.Sender ?? Address.Zero).ToStructRef();
        public AddressStructRef ContractAddress = (receipt.ContractAddress ?? Address.Zero).ToStructRef();
        public AddressStructRef Recipient = (receipt.Recipient ?? Address.Zero).ToStructRef();

        [Todo(Improve.Refactor, "Receipt tracer?")]
        public Span<byte> ReturnValue = receipt.ReturnValue;

        /// <summary>
        ///     Removed in EIP-658
        /// </summary>
        public Hash256StructRef PostTransactionState = (receipt.PostTransactionState ?? Keccak.Zero).ToStructRef();

        public BloomStructRef Bloom = receipt.Bloom.ToStructRef();

        /// <summary>
        /// Rlp encoded logs
        /// </summary>
        public ReadOnlySpan<byte> LogsRlp { get; set; } = default;

        public LogEntry[]? Logs { get; set; } = receipt.Logs;

        public string? Error { get; set; } = receipt.Error;
    }
}
