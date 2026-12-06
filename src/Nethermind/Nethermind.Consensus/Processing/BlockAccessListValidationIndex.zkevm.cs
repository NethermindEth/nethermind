// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Collections;

namespace Nethermind.Consensus.Processing;

/// <remarks>The guest indexes slices only in order, so one growable bitmap holds every account.</remarks>
internal sealed partial class BlockAccessListValidationIndex
{
    private partial ulong[] ExtraAccountWords => [];

    private void RecordIfOverflow(bool added, uint index, Address address)
    {
        if (added || _generatedOverflow is not null) return;
        _generatedOverflow = new GeneratedOverflow(address, index);
    }

    private bool HasAccountOrdinal(int accountOrdinal) => TestBit(_hasAccountWords, accountOrdinal);

    private void MarkAccount(int accountOrdinal)
    {
        int word = accountOrdinal >> WordShift;
        if ((uint)word >= (uint)_hasAccountWords.Length) PooledArrays.Grow(ref _hasAccountWords, word + 1);
        _hasAccountWords[word] |= 1UL << (accountOrdinal & BitMask);
    }

    internal sealed partial class AddressIndex
    {
        public int GetOrAdd(Address address) => GetOrAdd(_ordinals, address);

        public bool TryGet(Address address, out int ordinal) => _ordinals.TryGetValue(address, out ordinal);
    }
}
