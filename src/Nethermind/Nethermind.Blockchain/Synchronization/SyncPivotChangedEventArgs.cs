// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;

namespace Nethermind.Blockchain.Synchronization;

public class SyncPivotChangedEventArgs(
    (ulong BlockNumber, Hash256? BlockHash) previous,
    (ulong BlockNumber, Hash256? BlockHash) current) : EventArgs
{
    public (ulong BlockNumber, Hash256? BlockHash) Previous { get; } = previous;
    public (ulong BlockNumber, Hash256? BlockHash) Current { get; } = current;
}
