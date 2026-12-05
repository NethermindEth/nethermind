// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

namespace Nethermind.Evm
{
    /// <remarks>
    /// Holds at most three object references: the virtual machine copies the context into a field for every
    /// transaction, and the JIT copies a struct with four or more references through the bulk write-barrier helper
    /// rather than with one barrier per reference.
    /// </remarks>
    public readonly struct TxExecutionContext(
        Address origin,
        ICodeInfoRepository codeInfoRepository,
        byte[]?[]? blobVersionedHashes,
        in UInt256 gasPrice,
        FrameTxContext? frameTxContext = null)
    {
        public readonly ValueHash256 Origin = origin.ToHash();
        public readonly ICodeInfoRepository CodeInfoRepository = codeInfoRepository;
        public readonly byte[]?[]? BlobVersionedHashes = blobVersionedHashes;
        public readonly UInt256 GasPrice = gasPrice;

        // An EIP-8141 frame transaction's context or an EIP-8279 metered transaction's byte meter: frame transactions
        // are not metered, so one reference holds whichever the transaction has.
        private readonly object? _frameOrMeter = frameTxContext;

        /// <summary>Non-null only while processing an EIP-8141 frame transaction.</summary>
        public FrameTxContext? FrameTxContext => _frameOrMeter as FrameTxContext;

        /// <summary>EIP-8279 block access list byte meter; <see langword="null"/> when the transaction is not metered.</summary>
        internal BalDataMeter? BalDataMeter
        {
            get => _frameOrMeter as BalDataMeter;
            init
            {
                if (value is null) return;
                if (_frameOrMeter is not null) ThrowMeteredFrameTransaction();
                _frameOrMeter = value;
            }
        }

        internal bool SuppressLogs { get; init; }
        internal bool MaterializeLogMemory { get; init; }

        [DoesNotReturn]
        private static void ThrowMeteredFrameTransaction()
            => throw new InvalidOperationException("A frame transaction is not metered for its block access list bytes.");
    }
}
