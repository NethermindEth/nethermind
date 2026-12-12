// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Stats.SyncLimits;

namespace Nethermind.Network.P2P.Subprotocols.Eth.V68.Messages
{
    public class NewPooledTransactionHashesMessageSerializer
        : IMessageSerializer<NewPooledTransactionHashesMessage68>
    {
        private static readonly RlpLimit TypesRlpLimit = RlpLimit.For<NewPooledTransactionHashesMessage68>(NethermindSyncLimits.MaxHashesFetch, nameof(NewPooledTransactionHashesMessage68.Types));
        private static readonly RlpLimit SizesRlpLimit = RlpLimit.For<NewPooledTransactionHashesMessage68>(NethermindSyncLimits.MaxHashesFetch, nameof(NewPooledTransactionHashesMessage68.Sizes));
        private static readonly RlpLimit HashesRlpLimit = RlpLimit.For<NewPooledTransactionHashesMessage68>(NethermindSyncLimits.MaxHashesFetch, nameof(NewPooledTransactionHashesMessage68.Hashes));

        public NewPooledTransactionHashesMessage68 Deserialize(ReadOnlySpan<byte> data)
        {
            RlpReader ctx = new(data);
            return ctx.CheckEnd(Deserialize(ref ctx));
        }

        private static NewPooledTransactionHashesMessage68 Deserialize(ref RlpReader reader)
        {
            RlpReader ctx = reader.EnterSequence(out int itemLength);
            PooledMessage message = PooledMessage.Rent();
            try
            {
                message.TypeList.AddRange(ctx.DecodeByteArraySpan(TypesRlpLimit));
                DecodeList(ref ctx, message.SizeList, static (ref RlpReader c) => c.DecodePositiveInt(), SizesRlpLimit);
                DecodeList(ref ctx, message.HashList, static (ref RlpReader c) => c.DecodeValueKeccakNonNull(), HashesRlpLimit);
                reader.ExitSequenceIgnoringRest(ctx, itemLength);
                if (message.TypeList.Count != message.SizeList.Count || message.TypeList.Count != message.HashList.Count)
                {
                    throw new RlpReaderException(
                        $"Mismatched field counts in {nameof(NewPooledTransactionHashesMessage68)}: "
                        + $"{message.TypeList.Count} types, {message.SizeList.Count} sizes, {message.HashList.Count} hashes.");
                }

                return message;
            }
            catch
            {
                message.Dispose();
                throw;
            }
        }

        private static void DecodeList<T>(ref RlpReader reader, ArrayPoolList<T> destination, RefRlpReaderFunc<T> decode, RlpLimit limit) where T : struct
        {
            RlpReader items = reader.EnterSequence(out int itemLength);
            int count = items.CountItems(limit);
            try
            {
                for (int i = 0; i < count; i++)
                {
                    destination.Add(decode(ref items));
                }
                reader.ExitSequence(items, itemLength);
            }
            catch (Exception exception) when (exception is not RlpReaderException)
            {
                throw new RlpReaderException($"Error decoding array of {typeof(T).Name}.", exception);
            }
        }

        internal sealed class PooledMessage : NewPooledTransactionHashesMessage68
        {
            private MessageLists? _lists;
            internal ArrayPoolList<byte> TypeList => _lists!.TypeList;
            internal ArrayPoolList<int> SizeList => _lists!.SizeList;
            internal ArrayPoolList<ValueHash256> HashList => _lists!.HashList;

            private PooledMessage(MessageLists lists) : base(lists.TypeList, lists.SizeList, lists.HashList)
                => _lists = lists;

            internal static PooledMessage Rent() => new(MessageLists.Rent());

            /// <inheritdoc/>
            /// <remarks>MessageLists owns the three base-class lists; base.Dispose would dispose arrays retained for reuse.</remarks>
            public override void Dispose() => Interlocked.Exchange(ref _lists, null)?.Return();
        }

        // Only backing storage is reused: a stale message reference must not dispose a subsequent rental.
        private sealed class MessageLists
        {
            private const int MaxRetainedMessages = 32;
            private const int MaxRetainedCapacity = 128;
            // Like StripedLong, separate active slots by 128 bytes to avoid cross-core false sharing.
            private static readonly int SlotStride = 128 / IntPtr.Size;
            private static readonly MessageLists?[] Pool = new MessageLists[(MaxRetainedMessages + 1) * SlotStride];
            private static ref MessageLists? CurrentSlot => ref Pool[(Environment.CurrentManagedThreadId % MaxRetainedMessages + 1) * SlotStride];
            internal readonly ArrayPoolList<byte> TypeList = new(0);
            internal readonly ArrayPoolList<int> SizeList = new(0);
            internal readonly ArrayPoolList<ValueHash256> HashList = new(0);

            internal static MessageLists Rent() => Interlocked.Exchange(ref CurrentSlot, null) ?? new();

            internal void Return()
            {
                // Keep small announcements warm without retaining burst-sized arrays.
                if (TypeList.Capacity <= MaxRetainedCapacity && SizeList.Capacity <= MaxRetainedCapacity && HashList.Capacity <= MaxRetainedCapacity)
                {
                    TypeList.Clear();
                    SizeList.Clear();
                    HashList.Clear();
                    if (Interlocked.CompareExchange(ref CurrentSlot, this, null) is null)
                        return;
                }
                TypeList.Dispose();
                SizeList.Dispose();
                HashList.Dispose();
            }

        }

        public int Serialize(Span<byte> destination, NewPooledTransactionHashesMessage68 message)
        {
            int sizesLength = GetSizesLength(message);
            int hashesLength = GetHashesLength(message);

            RlpWriter writer = RlpWriter.ContentWriter(destination);

            RlpSequence sequence = writer.StartSequence(GetContentLength(message, sizesLength, hashesLength));
            writer.Encode(message.Types.AsSpan());

            RlpSequence sizes = writer.StartSequence(sizesLength);
            foreach (int size in message.Sizes.AsSpan())
            {
                writer.Encode(size);
            }

            writer.EndSequence(sizes);
            RlpSequence hashes = writer.StartSequence(hashesLength);
            foreach (ref readonly ValueHash256 hash in message.Hashes.AsSpan())
            {
                writer.Encode(in hash);
            }

            writer.EndSequence(hashes);
            writer.EndSequence(sequence);
            return writer.Length;
        }

        public int GetLength(NewPooledTransactionHashesMessage68 message) =>
            Rlp.LengthOfSequence(GetContentLength(message, GetSizesLength(message), GetHashesLength(message)));

        private static int GetContentLength(NewPooledTransactionHashesMessage68 message, int sizesLength, int hashesLength) =>
            Rlp.LengthOf(message.Types) + Rlp.LengthOfSequence(sizesLength) + Rlp.LengthOfSequence(hashesLength);

        private static int GetSizesLength(NewPooledTransactionHashesMessage68 message)
        {
            int sizesLength = 0;
            foreach (int size in message.Sizes.AsSpan())
            {
                sizesLength += Rlp.LengthOf(size);
            }

            return sizesLength;
        }

        private static int GetHashesLength(NewPooledTransactionHashesMessage68 message) => checked(message.Hashes.Count * Rlp.LengthOfKeccakRlp);
    }
}
