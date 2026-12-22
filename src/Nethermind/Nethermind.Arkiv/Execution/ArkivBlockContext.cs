// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Arkiv.Native;

namespace Nethermind.Arkiv.Execution;

/// <summary>The block a processing scope is executing, shared by its block processor, which runs it natively, and its transaction processor, which hands out the outcomes.</summary>
public sealed class ArkivBlockContext
{
    private int _next;

    /// <summary>The executing block's native result, or null outside block processing (calls, estimates).</summary>
    public ArkivBlockResult? Current { get; private set; }

    public ArkivBuild? Build { get; private set; }

    public ArkivImport? Import { get; private set; }

    public void Begin(ArkivBlockResult result)
    {
        Current = result;
        _next = 0;
    }

    /// <summary>Begins the block <paramref name="import"/> executed, which the caller still accepts or refuses.</summary>
    public void Begin(ArkivImport import)
    {
        Begin(import.Result);
        Import = import;
    }

    public void BeginBuild(ArkivBuild build) => Build = build;

    /// <summary>Ends whatever ran; a build not finished by then is abandoned.</summary>
    public void End()
    {
        Current = null;
        Import = null;
        Build?.Dispose();
        Build = null;
    }

    /// <summary>The next transaction's receipt and the cumulative gas before it.</summary>
    public (ArkivReceipt Receipt, ulong GasBefore) TakeNext()
    {
        ArkivBlockResult block = Current!;
        int index = _next++;
        ulong before = index == 0 ? 0 : block.Receipts[index - 1].CumulativeGasUsed;
        return (block.Receipts[index], before);
    }
}
