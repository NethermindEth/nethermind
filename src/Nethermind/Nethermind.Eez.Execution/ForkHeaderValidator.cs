// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Blockchain;
using Nethermind.Consensus;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Logging;

namespace Nethermind.Eez.Execution;

/// <summary>
/// Validates the headers of a chain that continues another chain at a fork block. A header at or below the fork block goes to the
/// legacy validator unchanged. An era header must have every field <see cref="ForkHeaderRules"/> gives it, the rules derivation and
/// settlement check too; the checks bound to the parent's gas limit and total difficulty and, for the first era block, its blob gas, do
/// not apply. Every other Ethereum header check still runs.
/// </summary>
/// <param name="legacy">The chain's validator for headers at or below the fork block; <see langword="null"/> validates them as Ethereum headers.</param>
public sealed class ForkHeaderValidator(IBlockTree blockTree, ISealValidator sealValidator, ISpecProvider specProvider, ILogManager logManager,
    EezChainRules rules, IHeaderValidator? legacy = null) : HeaderValidator(blockTree, sealValidator, specProvider, logManager)
{
    private readonly ForkAnchor _fork = rules.Fork ?? throw new ArgumentException("A fork header validator needs a chain with a fork block.", nameof(rules));
    private readonly ForkHeaderRules _headerRules = new(specProvider, rules);

    protected override bool Validate<TOrphaned>(BlockHeader header, BlockHeader? parent, bool isUncle, out string? error, bool validateHash)
    {
        bool orphaned = typeof(TOrphaned) == typeof(OnFlag);
        if (!_fork.IsEraBlock(header.Number))
        {
            return legacy is null ? base.Validate<TOrphaned>(header, parent, isUncle, out error, validateHash)
                : orphaned ? legacy.ValidateOrphaned(header, out error)
                : legacy.Validate(header, parent!, isUncle, out error, validateHash);
        }

        if (!base.Validate<TOrphaned>(header, parent, isUncle, out error, validateHash))
        {
            return false;
        }

        string? mismatch = orphaned ? _headerRules.GridMismatch(header) : _headerRules.HeaderMismatch(header, parent!);
        error = mismatch is null ? null : $"Era block {header.Number} has {mismatch}.";
        return mismatch is null;
    }

    protected override bool ValidateGasLimitRange(BlockHeader header, BlockHeader parent, IReleaseSpec spec, ref string? error) =>
        _fork.IsEraBlock(header.Number) || base.ValidateGasLimitRange(header, parent, spec, ref error);

    protected override bool ValidateTotalDifficulty(BlockHeader header, BlockHeader parent, ref string? error) =>
        _fork.IsEraBlock(header.Number) || base.ValidateTotalDifficulty(header, parent, ref error);

    protected override bool ValidateExcessBlobGas(BlockHeader header, BlockHeader parent, IReleaseSpec spec, ref string? error) =>
        header.Number == _fork.FirstEraNumber || base.ValidateExcessBlobGas(header, parent, spec, ref error);
}
