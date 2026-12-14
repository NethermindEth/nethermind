// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Config;
#if EEZ_COMPOSER || EEZ_SEQUENCER
using Nethermind.Eez.Config;
#endif

namespace Nethermind.Runner;

internal static class EezRunnerRole
{
    public static string? FindConflict(IConfigProvider configProvider) =>
#if EEZ_COMPOSER
        configProvider.GetConfig<IEezConfig>() is { Enabled: true, FollowerEnabled: true, ComposerEnabled: true, SequencerEnabled: false }
            ? null
            : "nethermind-eez-composer requires Eez.Enabled, Eez.FollowerEnabled and Eez.ComposerEnabled, with Eez.SequencerEnabled disabled.";
#elif EEZ_SEQUENCER
        configProvider.GetConfig<IEezConfig>() is { Enabled: true, FollowerEnabled: true, ComposerEnabled: false, SequencerEnabled: true }
            ? null
            : "nethermind-eez-sequencer requires Eez.Enabled, Eez.FollowerEnabled and Eez.SequencerEnabled, with Eez.ComposerEnabled disabled.";
#else
        null;
#endif
}
