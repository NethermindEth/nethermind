// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Eez.Follower;

/// <summary>Where the follower's safe head was settled on L1.</summary>
public interface ISettledAnchorSource
{
    /// <summary>The L1 block that settled the safe head, or <see langword="null"/> before any settlement.</summary>
    SettledRecord? LastSettled { get; }
}
