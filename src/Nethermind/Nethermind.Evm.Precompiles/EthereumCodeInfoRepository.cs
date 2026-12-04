// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Evm;
using Nethermind.Evm.State;

namespace Nethermind.Evm.Precompiles;

// Mainly used by tests
public class EthereumCodeInfoRepository(IWorldState worldState) : CacheCodeInfoRepository(worldState, new EthereumPrecompileProvider(), StaticCodeCache.Instance)
{
}
