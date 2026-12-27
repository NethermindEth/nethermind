// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution.Settlement;

namespace Nethermind.Eez.Execution;

/// <summary>
/// The first era block, the child of the fork block: it carries the first era timestamp, the fork block's prevRandao, zero blob gas
/// and the era gas limit, whatever the fork block carries, and its base fee follows from the fork block under the era spec.
/// <see cref="ForkHeaderRules"/> builds and checks it here for the producer, derivation, the header validator and the attester.
/// </summary>
public static class ForkFirstBlock
{
    /// <summary>The first era block on <paramref name="parent"/>, the fork block, before execution fills in its roots and gas.</summary>
    public static BlockHeader Build(BlockHeader parent, ForkAnchor fork, IReleaseSpec spec, ulong gasLimit, Address beneficiary, byte[] extraData) =>
        DerivedHeader.BuildCore(parent, spec, gasLimit, fork.FirstEraTimestamp, parent.MixHash ?? Keccak.Zero, spec.IsEip4844Enabled ? 0 : null, beneficiary, extraData);

    /// <returns>
    /// The first field of <paramref name="header"/> that differs from the first era block, or <see langword="null"/>; the fields every
    /// era block shares are checked by <see cref="ForkHeaderRules"/>.
    /// </returns>
    public static string? Mismatch(BlockHeader header, BlockHeader parent, ForkAnchor fork, IReleaseSpec spec, ulong gasLimit)
    {
        BlockHeader expected = Build(parent, fork, spec, gasLimit, header.Beneficiary ?? Address.Zero, header.ExtraData);
        ulong? blobGasUsed = spec.IsEip4844Enabled ? 0 : null;
        return parent.Hash != fork.Hash ? $"parent {parent.Hash}, not the fork block {fork.Hash}"
            : header.ParentHash != fork.Hash ? $"parent hash {header.ParentHash}, not the fork block {fork.Hash}"
            : header.Number != fork.FirstEraNumber ? $"height {header.Number}, not the first era block {fork.FirstEraNumber}"
            : header.Timestamp != expected.Timestamp ? $"timestamp {header.Timestamp}, not the first era timestamp {expected.Timestamp}"
            : header.GasLimit != expected.GasLimit ? $"gas limit {header.GasLimit}, not the era gas limit {expected.GasLimit}"
            : header.MixHash != expected.MixHash ? $"prevRandao {header.MixHash}, not the fork block's {expected.MixHash}"
            : header.BaseFeePerGas != expected.BaseFeePerGas ? $"base fee {header.BaseFeePerGas}, not {expected.BaseFeePerGas} from the fork block under the era spec"
            : header.BlobGasUsed != blobGasUsed || header.ExcessBlobGas != expected.ExcessBlobGas
                ? $"blob gas used {header.BlobGasUsed} and excess blob gas {header.ExcessBlobGas}, not the era's reset values"
            : header.ParentBeaconBlockRoot != expected.ParentBeaconBlockRoot ? "a parent beacon block root other than the zero root"
            : DerivedHeader.ConsensusFields(header, expected);
    }
}
