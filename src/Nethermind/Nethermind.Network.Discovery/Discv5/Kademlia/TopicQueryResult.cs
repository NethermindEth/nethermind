// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Discv5.Kademlia;

/// <summary>A complete or partially received reply to a single TOPICQUERY.</summary>
/// <param name="Advertisers">Usable advertisers for the caller.</param>
/// <param name="AuxiliaryNodes">Registrar candidates, separate from the lookup results.</param>
/// <param name="AdvertisementCount">Distinct valid advertisements before capability and self filtering.</param>
/// <param name="IsComplete">Whether the entire announced reply arrived.</param>
public sealed record TopicQueryResult(Node[] Advertisers, Node[] AuxiliaryNodes, int AdvertisementCount, bool IsComplete);
