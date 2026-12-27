// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Specs;

namespace Nethermind.Eez.Execution.Settlement;

/// <summary>The one choice of rollup0 header rules the producer, derivation and the settlement check share.</summary>
public static class EezHeaderRules
{
    /// <returns>
    /// The fork rules on a chain that continues another chain at a fork block, the rollup0 rules over <paramref name="context"/> otherwise.
    /// A fork's era blocks carry the Rollup0 gas limit and the era grid's block interval, which <paramref name="context"/> must agree with.
    /// </returns>
    public static IDerivedHeaderRules For(EezChainRules rules, ISpecProvider specProvider, EezSettlementContext context) =>
        rules.Fork is null ? new Rollup0HeaderRules(specProvider, context) : new ForkHeaderRules(specProvider, rules);
}
