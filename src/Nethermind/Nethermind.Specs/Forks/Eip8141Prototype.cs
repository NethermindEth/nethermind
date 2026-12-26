// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Specs.Forks;

/// <summary>
/// Prototype fork for EIP-8141 frame transactions with EIP-4758 SENDALL. Not scheduled on any network; exists so
/// a devnet can activate them through this label or the Geth-genesis <c>eip8141PrototypeTime</c>, without joining
/// a fork that means more.
/// </summary>
/// <remarks>
/// <c>eip8141TransitionTimestamp</c> schedules frame transactions alone. Without EIP-4758, a sender created and
/// destroyed in the same frame transaction loses its nonce, so that transaction can be replayed.
/// </remarks>
public class Eip8141Prototype() : NamedReleaseSpec<Eip8141Prototype>(Amsterdam.Instance)
{
    public override void Apply(NamedReleaseSpec spec)
    {
        spec.Name = "Eip8141Prototype";
        spec.IsEip8141Enabled = true;
        spec.IsEip4758Enabled = true;
    }
}
