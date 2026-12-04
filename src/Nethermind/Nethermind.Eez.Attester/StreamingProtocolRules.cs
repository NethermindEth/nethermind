// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Grpc.Core;
using Nethermind.Eez.Prove.V2;

namespace Nethermind.Eez.Attester;

internal sealed record StreamingProtocolRules(
    bool HasNativeHistory,
    bool RetainsProvedWindow,
    bool ChargesWireFrames,
    bool ReturnsBoundControlErrors,
    StatusCode ZeroRollup,
    StatusCode UnboundControl,
    StatusCode InvalidRange,
    StatusCode InvalidAncestor,
    StatusCode RetiredAttachment,
    StatusCode MessageSize,
    Action<SettlementInput?> ValidateSettlement);
