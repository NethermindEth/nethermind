// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using Autofac;
using Nethermind.Api;
using Nethermind.Eez.Execution;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.TxPool;

namespace Nethermind.Eez;

/// <summary>Registers the node services specific to an EEZ profile.</summary>
public abstract class EezRollupModule : Module
{
    /// <summary>Rejects roles that the profile cannot run with the node configuration.</summary>
    public abstract void ValidateRoles();
    /// <summary>Registers transaction decoder, validator and RPC bindings for the node process.</summary>
    public abstract void RegisterTransactionTypes(INethermindApi api);

    /// <summary>Publishes the profile's transaction decoder to the node's RPC and compatibility registries.</summary>
    protected static void RegisterTransactionType<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] T>(
        INethermindApi api, EezChainRules rules, ITxValidator validator) where T : TransactionForRpc, IFromTransaction<T> =>
        api.RegisterTxType<T>(rules.TransactionDecoder.GetDecoder(T.TxType), validator);
}
