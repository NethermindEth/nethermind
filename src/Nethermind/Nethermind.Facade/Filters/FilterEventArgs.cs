// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Int256;

namespace Nethermind.Facade.Filters
{
    public class FilterEventArgs(UInt256 filterId) : EventArgs
    {
        public UInt256 FilterId { get; } = filterId;
    }
}
