// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.State.OverridableEnv;

/// <summary>Builds historical trace environments that can read the state left by earlier transactions without replaying them.</summary>
/// <remarks>Trace environments commit state overrides without calculating a new trie root. Read the overridden state
/// through the open scope's world state. The header root does not include the overrides.</remarks>
public interface ITraceEnvFactory
{
    IOverridableEnv CreateForTracing();
}
