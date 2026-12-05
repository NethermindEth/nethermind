// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Api.Extensions;
using Nethermind.Api;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Profiles;
using Nethermind.Specs.ChainSpecStyle;

namespace Nethermind.Eez;

public sealed class EezRollupXPlugin(ChainSpec chainSpec, IEezConfig eezConfig, IInitConfig initConfig)
    : EezPlugin(chainSpec, eezConfig, initConfig), INethermindPlugin
{
    protected override EezExecutionProfile ExecutionProfile => RollupXExecutionProfile.Instance;

    protected override EezRollupModule CreateProfileModule(IEezConfig config, EezChainRules rules) => new RollupXModule(config, rules);
}
