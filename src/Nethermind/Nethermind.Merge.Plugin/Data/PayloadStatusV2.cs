// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json.Serialization;

namespace Nethermind.Merge.Plugin.Data;

/// <summary>Result of <c>engine_newPayloadV6</c> (EIP-7805).</summary>
/// <remarks>An unsatisfied inclusion list does not change execution validity, so a payload that omitted an
/// appendable inclusion-list transaction is still <c>VALID</c>, with <see cref="InclusionListSatisfied"/> false.</remarks>
public class PayloadStatusV2 : PayloadStatusV1
{
    /// <summary>The completed inclusion verdict when the status is <c>VALID</c>; <c>null</c> otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public bool? InclusionListSatisfied { get; set; }
}
