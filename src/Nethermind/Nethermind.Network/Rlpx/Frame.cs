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

        /// <summary>The smallest size a frame buffer starts at when the frame does not arrive in one read.</summary>
        /// <remarks>
        /// The buffer starts large enough for the bytes already received and grows with the payload that follows, up to the
        /// frame size in the header. An authenticated header alone therefore cannot hold a buffer of the frame size limit.
        /// </remarks>
        internal const int InitialPartialFrameBufferSize = 64 * 1024;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int CalculatePadding(int size) => size % BlockSize == 0 ? 0 : BlockSize - size % BlockSize;
    }
}
