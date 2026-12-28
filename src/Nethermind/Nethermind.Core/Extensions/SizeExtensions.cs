// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Nethermind.Core.Extensions;

public static class SizeExtensions
{
    private static readonly string[] SiSuffixes = ["B", "KB", "MB", "GB", "TB"];
    private static readonly string[] BinarySuffixes = ["B", "KiB", "MiB", "GiB", "TiB"];

    extension(long @this)
    {
        public long GB => @this * 1_000_000_000L;
        public long MB => @this * 1_000_000L;
        public long KB => @this * 1_000L;
        public long GiB => @this * 1024L * 1024L * 1024L;
        public long MiB => @this * 1024L * 1024L;
        public long KiB => @this * 1024L;

        public string SizeToString(bool useSi = false, bool addSpace = false, int precision = 1)
        {
            string[] suf = useSi ? SiSuffixes : BinarySuffixes;
            if (@this == 0)
            {
                return "0B";
            }

            // Integer/decimal only (no Math.Log/Pow): this assembly links into the zkEVM guest, which has no FPU.
            decimal bytes = Math.Abs((decimal)@this);
            long unit = useSi ? 1000L : 1024L;
            int place = 0;
            long divisor = 1;
            while (place < suf.Length - 1 && bytes >= divisor * unit)
            {
                divisor *= unit;
                place++;
            }

            decimal num = Math.Sign(@this) * Math.Round(bytes / divisor, precision);
            // decimal keeps its rounded scale, so 1025 would render "1.0KiB"; '#' drops the trailing zeros.
            // Invariant culture keeps '.' regardless of machine locale.
            string format = precision switch
            {
                <= 0 => "0",
                1 => "0.#",
                _ => "0." + new string('#', precision)
            };
            DefaultInterpolatedStringHandler result = new(0, 2, CultureInfo.InvariantCulture, stackalloc char[64]);
            result.AppendFormatted(num, format);
            if (addSpace) result.AppendLiteral(" ");
            result.AppendLiteral(suf[place]);
            return result.ToStringAndClear();
        }
    }

    extension(int @this)
    {
        public long GB => ((long)@this).GB;
        public long MB => ((long)@this).MB;
        public long KB => ((long)@this).KB;
        public long GiB => ((long)@this).GiB;
        public long MiB => ((long)@this).MiB;
        public long KiB => ((long)@this).KiB;
    }

    extension(ulong @this)
    {
        public ulong GB => @this * 1_000_000_000UL;
        public ulong MB => @this * 1_000_000UL;
        public ulong KB => @this * 1_000UL;
        public ulong GiB => @this * 1024UL * 1024UL * 1024UL;
        public ulong MiB => @this * 1024UL * 1024UL;
        public ulong KiB => @this * 1024UL;
    }
}
