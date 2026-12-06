// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

namespace Nethermind.Evm
{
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

        /// <summary>Non-null only while processing an EIP-8141 frame transaction.</summary>
        public readonly FrameTxContext? FrameTxContext = frameTxContext;

        /// <summary>EIP-8279 block access list byte meter; <see langword="null"/> when the transaction is not metered.</summary>
        internal BalDataMeter? BalDataMeter { get; init; }

        /// <summary>Whether the frame is an EIP-8141 proof frame, whose verifier runs in the pure context.</summary>
        internal bool IsPureContext { get; init; }

        /// <summary>EIP-8298: the accounts created by the earlier system calls at this system call's block access index.</summary>
        internal IReadOnlySet<AddressAsKey>? CreatedByEarlierSystemCalls { get; init; }

        internal bool SuppressLogs { get; init; }
        internal bool MaterializeLogMemory { get; init; }
    }
}
