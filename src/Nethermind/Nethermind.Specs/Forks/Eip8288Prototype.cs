// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Specs.Forks;

/// <summary>Devnet-only prototype fork for EIP-8288 aggregated dependency proofs, extending EIP-8141.</summary>
/// <remarks>Activated by <c>eip8288TransitionTimestamp</c>, this label, or the Geth-genesis <c>eip8288PrototypeTime</c>.</remarks>
public class Eip8288Prototype() : NamedReleaseSpec<Eip8288Prototype>(Eip8141Prototype.Instance)
{
    public override void Apply(NamedReleaseSpec spec)
    {
        spec.Name = "Eip8288Prototype";
        spec.IsEip8288Enabled = true;
        spec.IsDependencyProofEnabled = true;
    }
}
