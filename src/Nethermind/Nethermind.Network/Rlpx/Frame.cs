// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using Nethermind.Core.Extensions;

namespace Nethermind.Network.Rlpx
{
    public static class Frame
    {
        public const int MacSize = 16;

        public const int HeaderSize = 16;

        public const int BlockSize = 16;

        public const int DefaultMaxFrameSize = BlockSize * 64;

        // 12 MiB: generous upper bound for devp2p frames. Snap responses can reach ~3 MiB,
        // but block bodies and receipts can be larger. The cap is defense-in-depth against
        // OOM from malicious peers sending oversized frames — not a protocol-level limit.
        public static readonly int DefaultMaxInboundFrameSize = (int)12.MiB;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int CalculatePadding(int size) => size % BlockSize == 0 ? 0 : BlockSize - size % BlockSize;
    }
}
