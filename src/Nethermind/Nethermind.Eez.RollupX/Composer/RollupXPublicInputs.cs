// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;

namespace Nethermind.Eez.Composer;

/// <summary>A RollupX blob batch binds its blob hashes and the L1 block it is posted in.</summary>
internal sealed class RollupXPublicInputs : IPublicInputsProfile
{
    public static readonly RollupXPublicInputs Instance = new();

    /// <exception cref="EezSequencerException">The window carries no blobs.</exception>
    public ValueHash256 Hash(ProveRequest request, in ValueHash256 verificationKey)
    {
        BlobSettlement blobs = request.Blobs ?? throw new EezSequencerException($"The RollupX window {request.FromBlock}-{request.ToBlock} carries no blobs to bind.");
        return RollupXPostBatchProfile.PublicInputsHash(request.Batch, request.RollupId, in verificationKey, blobs.BlobHashes, blobs.Target);
    }
}
