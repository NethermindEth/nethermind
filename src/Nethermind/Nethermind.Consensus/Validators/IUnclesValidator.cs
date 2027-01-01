// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;

namespace Nethermind.Consensus.Validators
{
    public interface IUnclesValidator
    {
        bool Validate(BlockHeader header, BlockHeader[] uncles);

        /// <summary>Returns the uncle header error when available.</summary>
        bool Validate(BlockHeader header, BlockHeader[] uncles, out string? error)
        {
            error = null;
            return Validate(header, uncles);
        }
    }
}
