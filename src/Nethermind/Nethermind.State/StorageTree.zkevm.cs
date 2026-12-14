// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.InteropServices;
using Nethermind.Core.Crypto;

namespace Nethermind.State
{
    public partial class StorageTree
    {
        /// <summary>Precomputed Keccak-256 trie keys for the 32-byte big-endian slot indices 0 through 15.</summary>
        /// <remarks>
        /// Embedded rather than hashed at startup: the guest verifies one block, so hashing the table would cost more
        /// keccak permutations than it saves. Higher slots go through <see cref="KeccakCache"/>.
        /// </remarks>
        private static ReadOnlySpan<ulong> LowSlotHashes =>
        [
            0xa8628b54d9ec0d29, 0xc86f3888a94503d6, 0xf608404895bca64b, 0x63e5f30e16932f36,
            0x3b071276522d0eb1, 0x326a7e71fdcdee26, 0x73b0c2fa4a4bf40c, 0xf60cfab7e2cb9f2d,
            0xe023a812fa875740, 0xa83b1bc41c63b7f2, 0x111181ca21338b82, 0xce5abba33acd75fa,
            0x003c599e0e5a57c2, 0x28db122fc9f859f9, 0xd002053b5a39c369, 0x5bf8716f4416255e,
            0x1af85fc1fbac358a, 0xf209d74f347dae39, 0xc6658caab400868e, 0x9bd16be37ffe4bb6,
            0x91a7ecb584636b03, 0xbb790c2d156127c6, 0x4e6ffba504c10406, 0xb03dbb54313f70b0,
            0x5984e213232252f6, 0x165c11650b928d52, 0xc9edaa82fc3e4fc0, 0x3f0d7c373f9fe57b,
            0x2ab8edb528c96ca6, 0x5a1554299249bdf9, 0xcea4be942694b0b7, 0x88c636879a1d6644,
            0xb9aa4f36fea9f7f3, 0x1514320aa56d213b, 0x3ab215b4a2a0224f, 0xe36e638b9e16c884,
            0x960c6c1b1740156e, 0x07609f0d02a7710b, 0x90f5bba831f96a7f, 0xafc775cfda2302da,
            0x1c1c35d6b87b5ac6, 0x926acc16a3950cf7, 0xc38bd98266989c83, 0xa8d2f983488f955f,
            0x03774238a6b77501, 0x7a98bf9bbbe7dbf0, 0x339fe7347b715125, 0xb91da01f8d00b1b5,
            0x3d1c0571c96669df, 0x145306261659ec54, 0x2f8402a00414a593, 0xc7a8f45c7e9d0056,
            0x019171050199b6d7, 0x38a3f24471b7beda, 0xe997afd3ac33805c, 0xb51ead815e693a42,
            0x3949c34d454a7bbb, 0xed292382072f4823, 0xc22c58ff4e24e819, 0xfdc320364c55f804,
            0x277ccb0be108118d, 0xa093d6d92ec0dfdd, 0x42eaf46c029d0374, 0x02c81a587d0fb440,
        ];

        private static readonly ValueHash256[] Lookup = MemoryMarshal.Cast<ulong, ValueHash256>(LowSlotHashes).ToArray();
    }
}
