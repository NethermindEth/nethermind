// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.ValidatorApi;

/// <summary>Serves <see cref="IBeaconNodeValidatorApi"/> from the head the import worker last published.</summary>
public sealed class BeaconNodeValidatorApi(HeadSnapshotHolder headSnapshots, ValidatorApiHead apiHead) : IBeaconNodeValidatorApi
{
    /// <inheritdoc/>
    public ValueTask<SyncingStatus> GetSyncingStatus(CancellationToken cancellationToken) => new(apiHead.Status(headSnapshots.Current));

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<ValidatorSummary>> GetValidators(IReadOnlyList<BlsPublicKey> publicKeys, CancellationToken cancellationToken)
    {
        ReadOnlySpan<Validator> validators = apiHead.RequireHeadState().State.ReadOnlyValidators;
        HashSet<BlsPublicKey> wanted = [.. publicKeys];
        List<ValidatorSummary> found = [];
        for (int index = 0; index < validators.Length && found.Count < wanted.Count; index++)
        {
            Validator validator = validators[index];
            if (wanted.Contains(validator.Pubkey))
                found.Add(new ValidatorSummary(validator.Pubkey, (ulong)index, validator.ActivationEpoch, validator.ExitEpoch, validator.Slashed));
        }

        return new(found);
    }

    /// <inheritdoc/>
    public ValueTask<Hash256> GetHeadBlockRoot(CancellationToken cancellationToken) =>
        new((headSnapshots.Current ?? throw ValidatorApiHead.NotReady("The node has no head yet.")).Status.HeadRoot!);
}
