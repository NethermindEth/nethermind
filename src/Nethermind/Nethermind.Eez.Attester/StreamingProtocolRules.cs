// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Grpc.Core;

namespace Nethermind.Eez.Attester;

internal enum StreamingSettlementProfile
{
    Rollup0Conditional,
    RollupXNative,
}

internal readonly record struct StreamingProtocolRules(StreamingSettlementProfile Profile)
{
    internal bool HasNativeHistory => Profile == StreamingSettlementProfile.RollupXNative;
    internal bool RetainsProvedWindow => Profile == StreamingSettlementProfile.Rollup0Conditional;
    internal bool ChargesWireFrames => HasNativeHistory;
    internal bool ReturnsBoundControlErrors => HasNativeHistory;
    internal StatusCode ZeroRollup => HasNativeHistory ? StatusCode.InvalidArgument : StatusCode.Unimplemented;
    internal StatusCode UnboundControl => HasNativeHistory ? StatusCode.PermissionDenied : StatusCode.InvalidArgument;
    internal StatusCode InvalidRange => HasNativeHistory ? StatusCode.FailedPrecondition : StatusCode.InvalidArgument;
    internal StatusCode InvalidAncestor => HasNativeHistory ? StatusCode.FailedPrecondition : StatusCode.InvalidArgument;
    internal StatusCode RetiredAttachment => HasNativeHistory ? StatusCode.PermissionDenied : StatusCode.Aborted;
    internal StatusCode MessageSize => HasNativeHistory ? StatusCode.OutOfRange : StatusCode.ResourceExhausted;
}
