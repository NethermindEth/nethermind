// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Specs;

namespace Nethermind.Evm;

/// <summary>Builds the <see cref="BlockExecutionContext"/> a chain executes transactions with outside block processing.</summary>
/// <remarks>Registered only by a chain whose block processor builds its context differently from
/// <see cref="BlockExecutionContext(BlockHeader, IReleaseSpec)"/>, so that a call run or traced against a header sees the
/// same opcode results as the block's own transactions.</remarks>
public interface IBlockExecutionContextFactory
{
    BlockExecutionContext Create(BlockHeader header, IReleaseSpec spec);
}
