// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.KeyStore.Config;

namespace Nethermind.Eez.Test;

internal static class EezTestProfiles
{
    internal static EezModule CreateModule(IEezConfig config, EezChainRules rules) => new(config, rules, CreateProfile(config, rules));

    internal static void ValidateRoles(IEezConfig config, EezChainRules rules) => CreateProfile(config, rules).ValidateRoles();

    internal static void EnsureSequencerConfig(IEezConfig config, IKeyStoreConfig keyStoreConfig, EezChainRules rules) =>
        EezPlugin.EnsureSequencerConfig(config, keyStoreConfig, CreateProfile(config, rules));

    private static EezRollupModule CreateProfile(IEezConfig config, EezChainRules rules) =>
        rules.IsRollupX ? new RollupXModule(config, rules) : new Rollup0Module(config, rules);
}
