// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Threading.Tasks;
using Nethermind.Consensus.Producers;
using Nethermind.Core.Crypto;
using Nethermind.JsonRpc;
using Nethermind.Merge.Plugin;

namespace Nethermind.Arkiv.Rpc;

/// <summary>The testing namespace on an Arkiv chain: <c>testing_buildBlockV1</c> from the pool only, no <c>testing_commitBlockV1</c>.</summary>
public sealed class ArkivTestingRpcModule(ITestingRpcModule inner) : ITestingRpcModule
{
    public const string ListNotSupported = "testing_buildBlockV1 takes no transaction list on an Arkiv chain: a block built on one starts with the protocol's own transaction, so none carries exactly a given list. Pass null to build from the pool";

    public const string CommitNotSupported = "testing_commitBlockV1 is not supported on an Arkiv chain: the Arkiv store follows a block only when it is imported. Build it with testing_buildBlockV1 and import it with engine_newPayload";

    public Task<ResultWrapper<object>> testing_buildBlockV1(Hash256 parentBlockHash, PayloadAttributes payloadAttributes, IEnumerable<byte[]>? txRlps, byte[]? extraData = null) =>
        txRlps is null
            ? inner.testing_buildBlockV1(parentBlockHash, payloadAttributes, null, extraData)
            : ResultWrapper<object>.Fail(ListNotSupported, ErrorCodes.InvalidInput);

    public Task<ResultWrapper<Hash256>> testing_commitBlockV1(PayloadAttributes payloadAttributes, IEnumerable<byte[]>? txRlps, byte[]? extraData = null) =>
        ResultWrapper<Hash256>.Fail(CommitNotSupported, ErrorCodes.MethodNotFound);
}
