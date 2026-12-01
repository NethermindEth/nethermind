// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.Api;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;

namespace Nethermind.Eez;

internal abstract class EezRollupModule : Module
{
    internal static EezRollupModule Select(IEezConfig config, EezChainRules rules) =>
        rules.IsRollupX ? new RollupXModule(config, rules) : new Rollup0Module(config, rules);

    internal abstract void ValidateRoles();
    internal abstract void RegisterTransactionTypes(INethermindApi api);
}
