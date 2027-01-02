// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Evm
{
    public static class MemoryAllowance
    {
        public const int CodeCacheSize = 4_096 + 1_024;

        /// <summary>Process cache entries up to 8 KiB. Bytecode and host dispatch maps can each occupy 128 MiB before padding.</summary>
        public const int SmallCodeCacheSize = 16_384;

        /// <summary>Process cache entries up to 24 KiB. Bytecode and host dispatch maps can each occupy 96 MiB before padding.</summary>
        public const int MediumCodeCacheSize = 4_096;

        /// <summary>Process cache entries up to 64 KiB. This tier holds up to 64 MiB of code. Host maps apply only through 32 KiB.</summary>
        public const int LargeCodeCacheSize = 1_024;
    }
}
