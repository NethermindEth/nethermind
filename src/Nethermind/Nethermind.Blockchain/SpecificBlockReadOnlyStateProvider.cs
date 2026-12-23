// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.State;

namespace Nethermind.Blockchain
{
    public class SpecificBlockReadOnlyStateProvider(IStateReader stateReader, BlockHeader? baseBlock) : IReadOnlyStateProvider
    {
        private readonly IStateReader _stateReader = stateReader ?? throw new ArgumentNullException(nameof(stateReader));

        public Hash256 StateRoot => BaseBlock?.StateRoot ?? Keccak.EmptyTreeHash;
        public virtual BlockHeader? BaseBlock { get; } = baseBlock;

        /// <inheritdoc/>
        public void PrefetchAccounts(Span<Address> accounts) => _stateReader.PrefetchAccounts(BaseBlock, accounts);

        public bool TryGetAccount(Address address, out AccountStruct account) => _stateReader.TryGetAccount(BaseBlock, address, out account);

        public bool IsContract(Address address) => TryGetAccount(address, out AccountStruct account) && account.IsContract;

        [SkipLocalsInit]
        public ReadOnlyMemory<byte> GetCode(Address address)
        {
            TryGetAccount(address, out AccountStruct account);
            return !account.HasCode ? Array.Empty<byte>() : _stateReader.GetCode(account.CodeHash);
        }

        public ReadOnlyMemory<byte> GetCode(in ValueHash256 codeHash) => _stateReader.GetCode(in codeHash);

        public bool AccountExists(Address address) => _stateReader.TryGetAccount(BaseBlock, address, out _);

        public void Get(in StorageCell storageCell, out UInt256 value) =>
            _stateReader.GetStorage(BaseBlock, storageCell.Address, storageCell.Index, out value);

        [SkipLocalsInit]
        public bool IsDeadAccount(Address address) => !TryGetAccount(address, out AccountStruct account) || account.IsEmpty;
    }
}
