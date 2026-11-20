// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Specs.Forks;

/// <summary>
/// Prototype fork for EIP-8141 PROOF mode on top of EIP-8141 frame transactions. Not scheduled on any network; a devnet
/// activates it through <c>eip8141ProofModeTransitionTimestamp</c> or this label.
/// </summary>
public class Eip8141ProofPrototype() : NamedReleaseSpec<Eip8141ProofPrototype>(Eip8141Prototype.Instance)
{
    public override void Apply(NamedReleaseSpec spec)
    {
        spec.Name = "Eip8141ProofPrototype";
        spec.IsEip8141ProofModeEnabled = true;
    }
}
