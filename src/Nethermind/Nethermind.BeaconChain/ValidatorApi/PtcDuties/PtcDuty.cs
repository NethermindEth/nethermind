// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Types;

namespace Nethermind.BeaconChain.ValidatorApi.PtcDuties;

/// <summary>Beacon API <c>PtcDuty</c>: a seat in the payload timeliness committee of <paramref name="Slot"/>.</summary>
public sealed record PtcDuty(BlsPublicKey PublicKey, ulong ValidatorIndex, ulong Slot);
