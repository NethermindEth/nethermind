// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Int256;

namespace Nethermind.Facade.Filters
{
    public abstract class FilterBase(UInt256 id)
    {
        public UInt256 Id { get; } = id;
        public DateTimeOffset LastUsed { get; set; } = DateTimeOffset.UtcNow;
        internal UInt128? Owner { get; set; }
    }
}
