// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json;
using Nethermind.Core.Crypto;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;

namespace Nethermind.Arkiv.Rpc;

/// <summary>Arkiv's read namespace, as <c>arkiv-reth</c> serves it (<c>arkiv-reth-rpc</c>).</summary>
/// <remarks>The state reads are not sharable: only such methods take one of the module pool's places, which bounds how many run at once.</remarks>
[RpcModule(ArkivRpcModule.ModuleName)]
public interface IArkivRpcModule : IRpcModule
{
    [JsonRpcMethod(Description = "An entity, as of the head or of a past block. Answered, for valid parameters, only while the head the arkiv database records is the canonical head (or, with `Arkiv.HoldHeadBlock`, its parent), and not while the store may have applied a block the arkiv database has not recorded yet, until the recovery the next import, build or start runs resolves that; -32006 otherwise. A gap in entity history alone leaves the head readable. A past block is answered from this node's entity archive only where the node knows the archive covers every block from genesis up to it: with `Arkiv.EntityHistory` on from genesis (the `rabdi_archive` preset), not with it off (the `rabdi` preset), nor across blocks it skipped while off, after a state-sync install, after a restore that lacked cached results, or in an arkiv database written without entity-history tracking whose rebuild could not prove them. Elsewhere a past block answers -32006.", IsImplemented = true, IsSharable = false)]
    ResultWrapper<JsonElement?> arkiv_getEntity(Hash256 key, string? block = null);

    [JsonRpcMethod(Description = "Whether an entity record exists, expired or not, at the head or at a past block. Past blocks follow `arkiv_getEntity`: answered only where the entity archive covers them, -32006 elsewhere.", IsImplemented = true, IsSharable = false)]
    ResultWrapper<JsonElement?> arkiv_debugEntityExists(Hash256 key, string? block = null);

    [JsonRpcMethod(Description = "Runs an Arkiv query (the typed query language) at the head.", IsImplemented = true, IsSharable = false)]
    ResultWrapper<JsonElement?> arkiv_query(string query, JsonElement? options = null);

    [JsonRpcMethod(Description = "Counts the live entities matching a query.", IsImplemented = true, IsSharable = false)]
    ResultWrapper<JsonElement?> arkiv_getEntityCount(JsonElement? request = null);

    [JsonRpcMethod(Description = "The head block's number, timestamp and distance from its parent.", IsImplemented = true, IsSharable = true)]
    ResultWrapper<JsonElement?> arkiv_getBlockTiming();
}
