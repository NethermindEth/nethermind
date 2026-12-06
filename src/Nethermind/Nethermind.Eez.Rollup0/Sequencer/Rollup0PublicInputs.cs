// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Proving;

namespace Nethermind.Eez.Sequencer;

/// <summary>A Rollup0 calldata batch binds no blobs and no posting block.</summary>
internal sealed class Rollup0PublicInputs : IPublicInputsProfile
{
    public static readonly Rollup0PublicInputs Instance = new();

    public ValueHash256 Hash(ProveRequest request, in ValueHash256 verificationKey) =>
        PostBatchProfile.PublicInputsHash(request.Batch, request.RollupId, in verificationKey);
}
