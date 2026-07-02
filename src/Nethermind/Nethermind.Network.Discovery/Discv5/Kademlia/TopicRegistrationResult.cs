// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Network.Discovery.Discv5.Kademlia;

/// <summary>
/// Result of a discv5 topic registration attempt.
/// </summary>
/// <param name="IsAdmitted">Whether the registrar admitted the advertisement.</param>
/// <param name="Ticket">Ticket to present on the next attempt, or empty when admitted.</param>
/// <param name="WaitTime">Advertisement lifetime when admitted, otherwise the delay before retry.</param>
public sealed record TopicRegistrationResult(bool IsAdmitted, byte[] Ticket, TimeSpan WaitTime);
