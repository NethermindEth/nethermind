// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Stats.SyncLimits;
using Nethermind.TxPool;
using TransactionDecoder = Nethermind.Serialization.Rlp.TxDecoder;

namespace Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages
{
    public class TransactionsMessageSerializer(ITxPoolConfig? txPoolConfig = null) : IMessageSerializer<TransactionsMessage>
    {
        private static readonly RlpLimit RlpLimit = RlpLimit.For<TransactionsMessage>(NethermindSyncLimits.MaxHashesFetch, nameof(TransactionsMessage.Transactions));
        private static readonly MempoolTxDecoder TxDecoder = MempoolTxDecoder.Instance;

        /// <summary>The largest measure <see cref="IsOverSizeLimit"/> can read off an RLP short-form item.</summary>
        /// <remarks>
        /// The configured cap is clamped to this floor so a small limit still can't push the type-byte peek or
        /// the unchecked <c>SkipItem</c> past a bounds-checked long-form read (Yellow Paper, Appendix B: 55
        /// content bytes).
        /// </remarks>
        private const long ShortFormMaxItemMeasure = 56;

        private readonly long _maxTxSize = Math.Max(txPoolConfig?.MaxTxSize ?? long.MaxValue, ShortFormMaxItemMeasure);

        [ThreadStatic]
        private static IKnownTransactionFilter? t_knownTransactionFilter;

        [ThreadStatic]
        private static IFrameTransactionGate? t_frameTransactionGate;

        /// <summary>
        /// Lets <paramref name="filter"/> settle already-known transactions by hash, so they are skipped undecoded,
        /// for the <see cref="TransactionsMessage"/> deserialized on this thread until the scope is disposed.
        /// </summary>
        /// <remarks>
        /// A thread-local scope rather than a parameter because the message is deserialized through
        /// <see cref="IMessageSerializationService"/>, which carries no per-call state. Only the legacy, access-list,
        /// EIP-1559 and set-code types are checked: their hash is the Keccak of the wire item, unlike a blob
        /// transaction's network form.
        /// </remarks>
        internal static KnownTransactionScope SkipKnown(IKnownTransactionFilter? filter)
        {
            t_knownTransactionFilter = filter;
            return default;
        }

        internal readonly ref struct KnownTransactionScope
        {
            public void Dispose() => t_knownTransactionFilter = null;
        }

        /// <summary>
        /// Lets <paramref name="gate"/> refuse frame transactions by their type byte, so they are skipped undecoded and
        /// unhashed, for any transaction list deserialized on this thread until the scope is disposed.
        /// The background handler must compute both hashes of each supported frame transaction before submission.
        /// </summary>
        internal static FrameTransactionGateScope SkipUnsupportedFrameTransactions(IFrameTransactionGate gate)
        {
            t_frameTransactionGate = gate;
            return default;
        }

        internal readonly ref struct FrameTransactionGateScope
        {
            public void Dispose() => t_frameTransactionGate = null;
        }

        public int Serialize(Span<byte> destination, TransactionsMessage message)
        {
            RlpWriter writer = RlpWriter.ContentWriter(destination);

            RlpSequence sequence = writer.StartSequence(MessageSequence.GetContentLength(destination.Length));
            foreach (MempoolTransaction tx in message.Transactions.AsSpan())
            {
                TxDecoder.Encode(ref writer, tx);
            }

            writer.EndSequence(sequence);
            return writer.Length;
        }

        public TransactionsMessage Deserialize(ReadOnlySpan<byte> data)
        {
            RlpReader ctx = new(data);
            IOwnedReadOnlyList<MempoolTransaction> transactions = DeserializeTxs(ref ctx, _maxTxSize, t_knownTransactionFilter, out int skippedCount, out bool hasDeferredFrameHashes);
            return new TransactionsMessage(transactions) { SkippedCount = skippedCount, HasDeferredFrameHashes = hasDeferredFrameHashes };
        }

        public int GetLength(TransactionsMessage message) => Rlp.LengthOfSequence(GetContentLength(message));

        internal static int GetContentLength(TransactionsMessage message)
        {
            int contentLength = 0;
            for (int i = 0; i < message.Transactions.Count; i++)
            {
                MempoolTransaction tx = message.Transactions[i];
                int txLength = tx.NetworkWrapper is null
                    ? TransactionDecoder.GetWrappedTxLength(tx.Transaction.Type, tx.Transaction.GetLength())
                    : TxDecoder.GetLength(tx);
                Debug.Assert(txLength == TxDecoder.GetLength(tx), "cached transaction length is stale");
                contentLength += txLength;
            }

            return contentLength;
        }

        /// <summary>Decodes a transaction list that takes all of <paramref name="ctx"/>.</summary>
        internal static IOwnedReadOnlyList<MempoolTransaction> DeserializeTxs(ref RlpReader ctx, out bool hasDeferredFrameHashes) =>
            DeserializeTxs(ref ctx, long.MaxValue, knownFilter: null, out _, out hasDeferredFrameHashes);

        internal static int ReadTransactionCount(ref RlpReader ctx) => ctx.EnterSequence(out _).CountItems(RlpLimit);

        /// <summary>Decodes the wire-form transaction list that takes all of <paramref name="reader"/>, skipping any item whose pre-decode size exceeds <paramref name="maxTxSize"/>.</summary>
        /// <remarks>Avoids the RLP-decode cost of an attacker-sized item - see <see cref="IsOverSizeLimit"/> for the measure.</remarks>
        /// <param name="maxTxSize">The size cap, or <see cref="long.MaxValue"/> to decode every item without measuring it.</param>
        /// <param name="knownFilter">Settles already-known items, which are then skipped; <see langword="null"/> decodes every item.</param>
        /// <param name="skippedCount">The number of items skipped for exceeding the cap.</param>
        /// <param name="hasDeferredFrameHashes">Whether the list includes a frame transaction decoded without hashes.</param>
        private static IOwnedReadOnlyList<MempoolTransaction> DeserializeTxs(ref RlpReader reader, long maxTxSize,
            IKnownTransactionFilter? knownFilter, out int skippedCount, out bool hasDeferredFrameHashes)
        {
            RlpReader ctx = reader.EnterSequence(out int itemLength);
            int length = ctx.CountItems(RlpLimit);

            bool isSizeGuarded = maxTxSize != long.MaxValue;
            IFrameTransactionGate? frameGate = t_frameTransactionGate;
            bool? areFramesSupported = null;
            int skipped = 0;
            ArrayPoolList<MempoolTransaction> result = [with(length)];
            try
            {
                for (int i = 0; i < length; i++)
                {
                    if (isSizeGuarded && IsOverSizeLimit(ref ctx, maxTxSize))
                    {
                        ctx.SkipItem();
                        skipped++;
                        Interlocked.Increment(ref Metrics.OversizedTransactionsSkipped);
                        continue;
                    }

                    if (frameGate is not null && IsFrameTransaction(ref ctx))
                    {
                        if (areFramesSupported ??= frameGate.AreFrameTransactionsSupported())
                            result.Add(TxDecoder.DecodeGuardNotNull(ref ctx, RlpBehaviors.PoolBlobBuffers | RlpBehaviors.ExcludeHashes));
                        else
                        {
                            ctx.SkipItem();
                            frameGate.ReportUnsupportedFrameTransaction();
                        }
                        continue;
                    }

                    if (knownFilter is not null && TryHashWireItem(ref ctx, out ValueHash256 hash, out TxType type, out int size))
                    {
                        if (knownFilter.TrySettleKnown(in hash, type, size))
                        {
                            ctx.SkipItem();
                            continue;
                        }

                        MempoolTransaction tx = TxDecoder.DecodeGuardNotNull(ref ctx, RlpBehaviors.PoolBlobBuffers | RlpBehaviors.ExcludeHashes);
                        tx.Hash = new Hash256(in hash);
                        result.Add(tx);
                        continue;
                    }

                    result.Add(TxDecoder.DecodeGuardNotNull(ref ctx, RlpBehaviors.PoolBlobBuffers));
                }
                reader.ExitSequence(ctx, itemLength);
                reader.CheckEnd();
                skippedCount = skipped;
                hasDeferredFrameHashes = areFramesSupported is true;
                return result;
            }
            catch
            {
                foreach (MempoolTransaction tx in result)
                {
                    tx.NetworkWrapper?.ReturnPooledBuffers();
                    tx.ClearPreHash();
                    TransactionDecoder.TxObjectPool.Return(tx.Transaction);
                }
                result.Dispose();
                throw;
            }
        }

        private static bool IsFrameTransaction(ref RlpReader ctx)
        {
            if (ctx.IsNextSequence) return false;

            RlpReader next = ctx;
            return next.ReadBytes() is [(byte)TxType.FrameTx, ..];
        }

        /// <summary>Hashes the transaction at the reader's current position without decoding it, for the types whose hash is the Keccak of the wire item.</summary>
        /// <param name="size">The length of the hashed bytes, which is the transaction's network encoding size.</param>
        private static bool TryHashWireItem(ref RlpReader ctx, out ValueHash256 hash, out TxType type, out int size)
        {
            if (ctx.IsNextSequence)
            {
                ReadOnlySpan<byte> item = ctx.PeekNextItem();
                hash = ValueKeccak.Compute(item);
                type = TxType.Legacy;
                size = item.Length;
                return true;
            }

            RlpReader next = ctx;
            ReadOnlySpan<byte> content = next.ReadBytes();
            if (content.Length > 0 && content[0] is (byte)TxType.AccessList or (byte)TxType.EIP1559 or (byte)TxType.SetCode)
            {
                hash = ValueKeccak.Compute(content);
                type = (TxType)content[0];
                size = content.Length;
                return true;
            }

            hash = default;
            type = default;
            size = 0;
            return false;
        }

        /// <summary>Whether the item at the reader's current position exceeds the configured size cap.</summary>
        /// <remarks>
        /// The type-byte peek only runs once size has already exceeded <see cref="ShortFormMaxItemMeasure"/>, so
        /// it always follows a bounds-checked long-form length read that guarantees the byte is present.
        /// </remarks>
        private static bool IsOverSizeLimit(ref RlpReader ctx, long maxTxSize)
        {
            bool isTyped = !ctx.IsNextSequence;
            RlpReader next = ctx;
            ReadOnlySpan<byte> item = isTyped ? next.ReadBytes() : next.ReadEncodedItem();
            long size = item.Length;

            if (size <= maxTxSize) return false;
            if (!isTyped) return true;

            return item[0] != (byte)TxType.Blob;
        }
    }
}
