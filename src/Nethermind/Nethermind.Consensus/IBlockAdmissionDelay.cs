// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;

namespace Nethermind.Consensus;

public interface IBlockAdmissionDelay
{
    TimeSpan GetDelay(BlockHeader header);
}
