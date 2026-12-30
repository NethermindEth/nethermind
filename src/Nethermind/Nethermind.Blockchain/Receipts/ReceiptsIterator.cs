// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
#pragma warning disable 618

namespace Nethermind.Blockchain.Receipts
{
    public ref struct ReceiptsIterator
    {
        // A native slice is owned by its handle, even for an empty value. A zero handle
        // needs no release. Only a span obtained through GetSpan goes back by address.
        internal readonly ref struct ReceiptData
        {
            private readonly IDb? _db;
            private readonly nint _handle;
            public ReadOnlySpan<byte> Bytes { get; }

            public ReceiptData(Span<byte> bytes, IDb db)
            {
                Bytes = bytes;
                _db = db;
            }

            public ReceiptData(ReadOnlySpan<byte> bytes, IDb db, nint handle)
            {
                Bytes = bytes;
                _db = handle == 0 ? null : db;
                _handle = handle;
            }

            public void Dispose()
            {
                if (_handle != 0) ((IReadOnlyNativeKeyValueStore)_db!).DangerousReleaseHandle(_handle);
                else if (!Bytes.IsEmpty) _db?.DangerousReleaseMemory(Bytes);
            }
        }

        private readonly int _length;
        private RlpReader _reader;
        private readonly RlpReader _start;
        private readonly ReceiptData _data;

        private readonly TxReceipt[]? _receipts;
        private int _receiptIndex;

        private readonly Func<IReceiptsRecovery.IRecoveryContext?>? _recoveryContextFactory;
        private readonly Func<IReceiptsRecovery.IRecoveryContext?>? _logRecoveryContextFactory;
        private IReceiptsRecovery.IRecoveryContext? _recoveryContext;
        private IReceiptsRecovery.ISelectiveLogRecoveryContext? _selectiveLogRecoveryContext;
        private readonly IReceiptsRecovery.IDeferredLogRecoveryContext? _deferredRecoveryContext;
        // 0 until the first log recovery, as _receiptIndex is at least 1 after TryGetNext.
        private int _logRecoveryReceiptIndex;
        private ValueHash256 _logRecoveryTransactionHash;
        private readonly IReceiptRefDecoder? _receiptRefDecoder;
        private readonly IReceiptRefTopicDecoder? _receiptRefTopicDecoder;
        private bool _recoveryContextConfigured;
        private readonly ReadOnlySpan<byte> _txHashes;
        private readonly Hash256? _blockHash;
        private readonly ulong _blockNumber;

        public ReceiptsIterator(scoped in Span<byte> receiptsData, IDb blocksDb, Func<IReceiptsRecovery.IRecoveryContext?>? recoveryContextFactory, IReceiptRefDecoder receiptRefDecoder,
            Func<IReceiptsRecovery.IRecoveryContext?>? logRecoveryContextFactory = null)
            : this(new ReceiptData(receiptsData, blocksDb), recoveryContextFactory, receiptRefDecoder, logRecoveryContextFactory)
        {
        }

        internal ReceiptsIterator(ReceiptData data, Func<IReceiptsRecovery.IRecoveryContext?>? recoveryContextFactory,
            IReceiptRefDecoder receiptRefDecoder, Func<IReceiptsRecovery.IRecoveryContext?>? logRecoveryContextFactory = null)
        {
            RlpReader reader = new(data.Bytes);
            ReceiptArrayStorageDecoder.TrySkipCompactPrefix(ref reader, out ReadOnlySpan<byte> txHashes);
            _data = data;
            _txHashes = txHashes;
            _receipts = null;
            _receiptIndex = 0;
            _recoveryContextFactory = recoveryContextFactory;
            _logRecoveryContextFactory = logRecoveryContextFactory ?? recoveryContextFactory;
            _recoveryContextConfigured = false;
            _recoveryContext = null;
            _receiptRefDecoder = receiptRefDecoder;
            _receiptRefTopicDecoder = receiptRefDecoder as IReceiptRefTopicDecoder;

            if (!data.Bytes.IsEmpty)
            {
                // The compact list declares one byte less than its receipts take, so a receipt counts while it
                // starts before the declared end, as the receipts of the list do.
                _length = reader.EnterSequence<OffFlag>(out _).Remaining;
                _reader = ReceiptArrayStorageDecoder.EnterCompactReceiptList<OffFlag>(ref reader);
            }

            _start = _reader;
        }

        internal ReceiptsIterator(ReceiptData data, IReceiptRefDecoder receiptRefDecoder,
            IReceiptsRecovery.IDeferredLogRecoveryContext recoveryContext, Hash256? blockHash = null, ulong blockNumber = 0)
            : this(data, null, receiptRefDecoder)
        {
            _deferredRecoveryContext = recoveryContext;
            _selectiveLogRecoveryContext = recoveryContext;
            _blockHash = blockHash;
            _blockNumber = blockNumber;
        }

        /// <summary>
        /// Note: This code path assume the receipts already have other info recovered. Its used only by cache.
        /// </summary>
        /// <param name="receipts"></param>
        public ReceiptsIterator(TxReceipt[] receipts)
        {
            _reader = new RlpReader();
            _length = receipts.Length;
            _receipts = receipts;
            _receiptIndex = 0;
            _recoveryContextConfigured = true;
        }

        public bool TryGetNext(out TxReceiptStructRef current)
        {
            if (_receipts is null)
            {
                if (_reader.BytesRead < _length)
                {
                    if (_reader.IsNextItemEmptyList())
                    {
                        _reader.ReadRaw(_reader.Remaining);
                        current = default;
                        return false;
                    }

                    Debug.Assert(_receiptRefDecoder is not null);
                    _receiptRefDecoder.DecodeStructRef(ref _reader, RlpBehaviors.Storage | RlpBehaviors.TrustedInput, out current);
                    _recoveryContext?.RecoverReceiptData(ref current);
                    _receiptIndex++;
                    return true;
                }
            }
            else
            {
                if (_receiptIndex < _length)
                {
                    current = new TxReceiptStructRef(_receipts[_receiptIndex++]);
                    return true;
                }
            }

            current = new TxReceiptStructRef();
            return false;
        }

        /// <summary>Whether no receipt is left to iterate, as for a block without receipts or one whose receipts are not stored.</summary>
        public readonly bool IsEmpty => _receipts is null
            ? _reader.BytesRead >= _length || _reader.IsNextItemEmptyList()
            : _receiptIndex >= _length;

        /// <summary>Returns how many receipts are left to iterate, reading only their RLP length prefixes.</summary>
        public readonly int CountRemaining() =>
            _receipts is null ? CountItemsBeforeEnd() : _length - _receiptIndex;

        private readonly int CountItemsBeforeEnd()
        {
            RlpReader reader = _reader;
            int count = 0;
            while (reader.BytesRead < _length)
            {
                reader.SkipItem<OffFlag>();
                count++;
            }

            return count;
        }

        /// <summary>Advances past the next <paramref name="count"/> receipts without decoding them.</summary>
        /// <remarks>Must not be called once recovery is configured: skipped receipts would not reach the recovery context.</remarks>
        public void Skip(int count)
        {
            if (_recoveryContext is not null) throw new InvalidOperationException("Cannot skip receipts while recovering them.");
            if (_receipts is null)
            {
                for (int i = 0; i < count; i++)
                {
                    _reader.SkipItem<OffFlag>();
                }
            }

            _receiptIndex += count;
        }

        public void RecoverIfNeeded(ref TxReceiptStructRef current) => RecoverIfNeeded(ref current, _recoveryContextFactory);

        /// <summary>
        /// Recovers only the block hash and number, transaction index and transaction hash, which is all a log carries;
        /// the other receipt fields stay as decoded for the rest of the iteration.
        /// </summary>
        public void RecoverLogFieldsIfNeeded(ref TxReceiptStructRef current)
        {
            if (RecoverLogFieldsIfNeeded(ref current, out ValueHash256 transactionHash)) current.TxHash = transactionHash.ToCommitment().ToStructRef();
        }

        /// <inheritdoc cref="RecoverLogFieldsIfNeeded(ref TxReceiptStructRef)"/>
        /// <returns>
        /// <see langword="true"/> when <paramref name="transactionHash"/> holds the recovered transaction hash;
        /// <see langword="false"/> when <paramref name="current"/> carries it.
        /// </returns>
        public bool RecoverLogFieldsIfNeeded(ref TxReceiptStructRef current, out ValueHash256 transactionHash)
        {
            transactionHash = default;
            if (_recoveryContextConfigured) return false;
            if (_receiptIndex == _logRecoveryReceiptIndex)
            {
                transactionHash = _logRecoveryTransactionHash;
                return _logRecoveryReceiptIndex != 0;
            }

            if (_blockHash is not null && !_txHashes.IsEmpty)
            {
                transactionHash = _logRecoveryTransactionHash = RecoverStoredLogFields(ref current, _receiptIndex - 1);
                _logRecoveryReceiptIndex = _receiptIndex;
                return true;
            }

            if (_selectiveLogRecoveryContext is null)
            {
                IReceiptsRecovery.IRecoveryContext? context = _logRecoveryContextFactory?.Invoke();
                if (context is not IReceiptsRecovery.ISelectiveLogRecoveryContext selective)
                {
                    ConfigureRecovery(ref current, context);
                    return false;
                }

                _selectiveLogRecoveryContext = selective;
            }

            transactionHash = _logRecoveryTransactionHash = _selectiveLogRecoveryContext!.RecoverReceiptData(ref current, _receiptIndex - 1);
            _logRecoveryReceiptIndex = _receiptIndex;
            return true;
        }

        private readonly ValueHash256 RecoverStoredLogFields(ref TxReceiptStructRef current, int transactionIndex)
        {
            int offset = transactionIndex * Hash256.Size;
            if ((uint)offset > (uint)(_txHashes.Length - Hash256.Size))
            {
                throw new InvalidOperationException($"Receipt {transactionIndex} has no stored transaction hash, the block stores {_txHashes.Length / Hash256.Size}.");
            }

            current.BlockHash = _blockHash!.ToStructRef();
            current.BlockNumber = _blockNumber;
            current.Index = transactionIndex;
            return new ValueHash256(_txHashes.Slice(offset, Hash256.Size));
        }

        private void RecoverIfNeeded(ref TxReceiptStructRef current, Func<IReceiptsRecovery.IRecoveryContext?>? recoveryContextFactory)
        {
            if (_recoveryContextConfigured) return;

            ConfigureRecovery(ref current, _deferredRecoveryContext is null
                ? recoveryContextFactory?.Invoke()
                : _deferredRecoveryContext.CreateFullRecoveryContext());
        }

        private void ConfigureRecovery(ref TxReceiptStructRef current, IReceiptsRecovery.IRecoveryContext? context)
        {
            _recoveryContext = context;
            if (_recoveryContext is not null)
            {
                // Need to replay the context.
                _reader = _start;
                for (int i = 0; i < _receiptIndex; i++)
                {
                    Debug.Assert(_receiptRefDecoder is not null);
                    _receiptRefDecoder.DecodeStructRef(ref _reader, RlpBehaviors.Storage | RlpBehaviors.TrustedInput, out current);
                    _recoveryContext?.RecoverReceiptData(ref current);
                }
            }

            _recoveryContextConfigured = true;
        }

        public readonly void Dispose()
        {
            _data.Dispose();
            _recoveryContext?.Dispose();
            _selectiveLogRecoveryContext?.Dispose();
        }

        public readonly LogEntriesIterator IterateLogs(TxReceiptStructRef receipt)
        {
            if (receipt.Logs is not null) return new LogEntriesIterator(receipt.Logs);

            Debug.Assert(_receiptRefDecoder is not null);
            return new LogEntriesIterator(receipt.LogsRlp, _receiptRefDecoder);
        }

        public readonly Hash256[] DecodeTopics(RlpReader reader)
        {
            Debug.Assert(_receiptRefDecoder is not null);
            return _receiptRefDecoder.DecodeTopics(reader, RlpBehaviors.TrustedInput);
        }

        /// <summary>Starts decoding the topics of a log read without them, as when <see cref="LogEntryStructRef.Topics"/> is null, one at a time.</summary>
        /// <returns><c>false</c> when the decoder is not an <see cref="IReceiptRefTopicDecoder"/>; use <see cref="DecodeTopics"/> instead.</returns>
        public readonly bool TryIterateTopics(ReadOnlySpan<byte> topicsRlp, out LogTopicsIterator topics)
        {
            if (_receiptRefTopicDecoder is null)
            {
                topics = default;
                return false;
            }

            topics = new LogTopicsIterator(topicsRlp, _receiptRefTopicDecoder);
            return true;
        }

        public readonly bool CanDecodeBloom => _receiptRefDecoder is null || _receiptRefDecoder.CanDecodeBloom;
    }
}
