// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Consensus;
using Nethermind.Core;

namespace Nethermind.Hive;

/// <summary>Checks uncle seals the way block headers are checked, without forcing a full proof-of-work check.</summary>
/// <remarks>
/// Hive fixtures such as the rpc-compat <c>chain.rlp</c> are sealed with fake proof of work, and Hive does not tell the
/// client to skip it. Block headers only get a sampled seal check, so the fixtures import, but uncle validation forces a
/// full check of every uncle seal. Only the uncle validator gets this wrapper; every other seal check is unchanged.
/// </remarks>
internal sealed class HiveUncleSealValidator(ISealValidator sealValidator) : ISealValidator
{
    public bool ValidateParams(BlockHeader parent, BlockHeader header, bool isUncle = false) =>
        sealValidator.ValidateParams(parent, header, isUncle);

    public bool ValidateSeal(BlockHeader header, bool force) => sealValidator.ValidateSeal(header, force: false);

    public void HintValidationRange(Guid guid, ulong start, ulong end) => sealValidator.HintValidationRange(guid, start, end);

    public void ReleaseValidationRange(Guid guid) => sealValidator.ReleaseValidationRange(guid);
}
