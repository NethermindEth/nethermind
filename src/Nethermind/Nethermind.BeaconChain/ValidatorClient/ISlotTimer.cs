// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.BeaconChain.ValidatorClient;

/// <summary>Waits for the moments within a slot at which duties are due.</summary>
public interface ISlotTimer
{
    /// <summary>Waits until <paramref name="unixMilliseconds"/>, never returning before it.</summary>
    Task WaitUntil(long unixMilliseconds, CancellationToken cancellationToken);
}
