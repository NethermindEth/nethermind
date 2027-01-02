// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Discv5.Kademlia;

/// <summary>
/// Result of a discv5 topic registration attempt.
/// </summary>
/// <param name="IsAdmitted">Whether the registrar admitted the advertisement.</param>
/// <param name="Ticket">Ticket to present on retry, or empty when admitted or rejected.</param>
/// <param name="WaitTime">Advertisement lifetime when admitted, otherwise the delay before retry.</param>
/// <param name="AuxiliaryNodes">Registrar candidates received with this confirmation.</param>
public sealed record TopicRegistrationResult(bool IsAdmitted, byte[] Ticket, TimeSpan WaitTime, Node[] AuxiliaryNodes);
