// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;

namespace Nethermind.Consensus.Processing;

public partial class BlockAccessListManager
{
    private bool[] _slicePrecomputed = [];

    private partial void PrepareSlicePrecompute(int txCount)
    {
        int size = txCount + 2;
        if (_slicePrecomputed.Length < size) _slicePrecomputed = new bool[size];
        else Array.Clear(_slicePrecomputed, 0, size);
    }

    private partial void PrecomputeSliceValidation(uint balIndex)
    {
        if (_generatedValidationIndex is not { } generated || balIndex >= (uint)_slicePrecomputed.Length) return;
        if (_parallelTxProcessorWithWorldStateManager!.Value.GetStashedSlice(balIndex) is not { } slice) return;
        // The validator looks the record up by the slice's own index; a slice filed under another one must not be
        // indexed here, or the in-order path would index its row a second time.
        if (slice.Index != balIndex) return;
        if (!generated.TryAddConcurrent(slice)) return; // the validator takes the full in-order path for this slice

        _slicePrecomputed[balIndex] = true;
    }

    private partial bool TryTakePrecomputedSlice(uint balIndex)
    {
        if (balIndex >= (uint)_slicePrecomputed.Length || !_slicePrecomputed[balIndex]) return false;
        _slicePrecomputed[balIndex] = default;
        return true;
    }
}
