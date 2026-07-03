// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Network.Discovery.Discv5.Kademlia;

/// <summary>
/// Result of one standardized TopDisc advertisement placement cycle.
/// </summary>
/// <param name="ActiveRegistrations">Registrar placements that have admitted the advertisement.</param>
/// <param name="PendingRegistrations">Registrar placements waiting on retry tickets.</param>
/// <param name="AttemptedRegistrations">Registration requests sent during the cycle.</param>
public sealed record TopicDiscoveryAdvertisementResult(int ActiveRegistrations, int PendingRegistrations, int AttemptedRegistrations);
