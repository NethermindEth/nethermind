// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;

namespace Nethermind.Consensus;

public interface IBlockAdmissionDelay
{
    bool ShouldDefer(BlockHeader header);
}

public sealed class NoBlockAdmissionDelay : IBlockAdmissionDelay
{
    public static readonly NoBlockAdmissionDelay Instance = new();

    private NoBlockAdmissionDelay() { }

    public bool ShouldDefer(BlockHeader header) => false;
}
