// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Network.Test.Rlpx;

/// <summary>How a frame that arrives in pieces ends.</summary>
public enum PartialFrameEnd
{
    Complete,
    CorruptedMac,
    Truncated,
}
