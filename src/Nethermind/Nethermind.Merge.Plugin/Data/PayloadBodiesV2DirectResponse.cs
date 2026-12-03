// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.JsonRpc;

namespace Nethermind.Merge.Plugin.Data;

/// <summary>Wraps payload body V2 results and writes JSON directly into a <see cref="PipeWriter"/>.</summary>
public sealed class PayloadBodiesV2DirectResponse : IStreamableResult, IReadOnlyList<ExecutionPayloadBodyV2Result?>, IDisposable
{
    private readonly ReadOnlyMemory<PayloadBody?> _items;
    private readonly IDisposable? _itemsOwner;
    private bool _disposed;

    /// <param name="items">The bodies to write.</param>
    /// <param name="itemsOwner">The owner of the memory the bodies are in, disposed with this response.</param>
    internal PayloadBodiesV2DirectResponse(ReadOnlyMemory<PayloadBody?> items, IDisposable? itemsOwner = null)
    {
        _items = items;
        _itemsOwner = itemsOwner;
    }

    public int Count => _items.Length;

    public ExecutionPayloadBodyV2Result? this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)_items.Length, nameof(index));
            return _items.Span[index]?.ToResult();
        }
    }

    public ValueTask WriteToAsync(PipeWriter writer, CancellationToken cancellationToken) =>
        StreamableResultWriter.WriteArrayAsync(writer, _items.Length, new ItemWriter(_items), cancellationToken);

    public IEnumerator<ExecutionPayloadBodyV2Result?> GetEnumerator()
    {
        for (int i = 0, count = _items.Length; i < count; i++)
        {
            yield return this[i];
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _itemsOwner?.Dispose();
    }

    private readonly struct ItemWriter(ReadOnlyMemory<PayloadBody?> items) : IJsonArrayItemWriter
    {
        public void WriteItem(PipeWriter writer, int index)
        {
            PayloadBody? item = items.Span[index];
            if (item is null)
            {
                writer.Write("null"u8);
                return;
            }

            item.GetValueOrDefault().WriteTo(writer);
        }
    }

    internal readonly struct PayloadBody
    {
        private readonly Transaction[]? _transactions;
        private readonly ReadOnlyMemory<byte> _blockRlp;
        private readonly Withdrawal[]? _withdrawals;
        private readonly ReadOnlyMemory<byte>? _blockAccessList;
        private readonly ReadOnlyMemory<byte>? _dependencyProof;
        private readonly bool _includeDependencyProof;

        public PayloadBody(Transaction[] transactions, Withdrawal[]? withdrawals, ReadOnlyMemory<byte>? blockAccessList)
        {
            _transactions = transactions;
            _blockRlp = default;
            _withdrawals = withdrawals;
            _blockAccessList = blockAccessList;
        }

        public PayloadBody(ReadOnlyMemory<byte> blockRlp, ReadOnlyMemory<byte>? blockAccessList)
        {
            _transactions = null;
            _blockRlp = blockRlp;
            _withdrawals = null;
            _blockAccessList = blockAccessList;
        }

        /// <summary>Creates an <see cref="ExecutionPayloadBodyV3Result"/> body, which carries the <c>dependencyProof</c> key.</summary>
        public PayloadBody(ReadOnlyMemory<byte> blockRlp, ReadOnlyMemory<byte>? blockAccessList, ReadOnlyMemory<byte>? dependencyProof)
            : this(blockRlp, blockAccessList)
        {
            _dependencyProof = dependencyProof;
            _includeDependencyProof = true;
        }

        public void WriteTo(PipeWriter writer)
        {
            if (_transactions is null)
            {
                PayloadBodiesDirectResponseWriter.WritePayloadBody(writer, _blockRlp.Span, _blockAccessList, includeBlockAccessList: true, _dependencyProof, _includeDependencyProof);
            }
            else
            {
                PayloadBodiesDirectResponseWriter.WritePayloadBody(writer, _transactions!, _withdrawals, _blockAccessList, includeBlockAccessList: true);
            }
        }

        public ExecutionPayloadBodyV2Result ToResult()
        {
            if (_transactions is null)
            {
                (byte[][] transactions, Withdrawal[]? withdrawals) = PayloadBodiesDirectResponseWriter.DecodePayloadBody(_blockRlp.Span);
                return _includeDependencyProof
                    ? new ExecutionPayloadBodyV3Result([], withdrawals, _blockAccessList?.ToArray(), _dependencyProof?.ToArray()) { Transactions = transactions }
                    : new ExecutionPayloadBodyV2Result([], withdrawals, _blockAccessList?.ToArray()) { Transactions = transactions };
            }

            return new ExecutionPayloadBodyV2Result(_transactions!, _withdrawals, _blockAccessList?.ToArray());
        }
    }
}
