// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Consensus;
using Nethermind.Core;

namespace Nethermind.Merge.Plugin;

public class MergeSealValidator(
    IPoSSwitcher poSSwitcher,
    ISealValidator preMergeSealValidator)
    : ITimeDependentSealValidator
{
    public bool RequiresParentForSyncCredit => preMergeSealValidator.RequiresParentForSyncCredit;

    public bool CanCreditChild(BlockHeader parent, BlockHeader child) =>
        !poSSwitcher.IsPostMerge(child) && preMergeSealValidator.CanCreditChild(parent, child);

    public bool ValidateParams(BlockHeader parent, BlockHeader header, bool isUncle) =>
        ValidateParams(parent, header, isUncle, out _);

    public bool ValidateParams(BlockHeader parent, BlockHeader header, bool isUncle, out bool retryable)
    {
        retryable = false;
        return (!isUncle && poSSwitcher.IsPostMerge(header)) || preMergeSealValidator.ValidateParams(parent, header, isUncle, out retryable);
    }

    public bool ValidateSeal(BlockHeader header, bool force)
    {
        (bool isTerminal, bool isPostMerge) = poSSwitcher.GetBlockConsensusInfo(header);
        return isPostMerge || preMergeSealValidator.ValidateSeal(header, force || isTerminal);
    }

    // Must forward: the interface default is a no-op, so a decorator that omits this silently swallows the
    // hint and the pre-merge validator never prepares its cache.
    public void HintValidationRange(Guid guid, ulong start, ulong end) =>
        preMergeSealValidator.HintValidationRange(guid, start, end);

    public void ReleaseValidationRange(Guid guid) => preMergeSealValidator.ReleaseValidationRange(guid);
}
