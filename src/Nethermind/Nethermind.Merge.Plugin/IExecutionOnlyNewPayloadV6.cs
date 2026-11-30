// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading.Tasks;
using Nethermind.JsonRpc;
using Nethermind.Merge.Plugin.Data;

namespace Nethermind.Merge.Plugin;

/// <summary>An engine module that executes a payload as <c>engine_newPayloadV6</c> does, without the inclusion check.</summary>
public interface IExecutionOnlyNewPayloadV6
{
    Task<ResultWrapper<PayloadStatusV1>> NewPayloadV6WithoutInclusionCheck(ExecutionPayloadParams<ExecutionPayloadV4> executionPayloadParams);
}
