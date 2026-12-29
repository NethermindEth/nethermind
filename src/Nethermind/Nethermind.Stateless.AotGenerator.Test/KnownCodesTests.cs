// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Stateless.AotGenerator;
using NUnit.Framework;

#pragma warning disable IDE0130 // What the linked KnownCodes takes from a guest build, in the namespace it looks in.
namespace Nethermind.Stateless.Execution.IO
#pragma warning restore IDE0130
{
    internal static class ZiskFlag
    {
        internal static bool IsActive => false;
    }

    /// <summary>Stands in for the table a guest build renders from its profile.</summary>
    internal static class KnownCodeTable
    {
        internal static byte[] HashBytes = [];
        internal static int[] OffsetValues = [0];
        internal static byte[] CodeBytes = [];

        internal static ReadOnlySpan<byte> Hashes => HashBytes;
        internal static ReadOnlySpan<int> Offsets => OffsetValues;
        internal static ReadOnlySpan<byte> Codes => CodeBytes;
    }
}

namespace Nethermind.Stateless.AotGenerator.Test
{
    using Nethermind.Stateless.Execution.IO;

    /// <summary>The guest's lookup of a witness code among the known codes.</summary>
    [NonParallelizable]
    public class KnownCodesTests
    {
        [TearDown]
        public void Clear() => Fill([]);

        [Test]
        public void Finds_each_code_and_no_other()
        {
            // Lengths alone and shared, codes that differ in the first, a middle or the last byte, and bytes past 0x7f.
            List<byte[]> codes = [Code(64), Code(200)];
            for (int i = 0; i < 20; i++) codes.Add(Code(100, (50, (byte)(i * 13))));
            codes.AddRange([Code(100, (0, 0xff)), Code(100, (0, 0x7f)), Code(100, (99, 0x80)), Code(100, (99, 1))]);
            Fill(codes);

            using (Assert.EnterMultipleScope())
            {
                foreach (byte[] code in codes)
                {
                    Assert.That(KnownCodes.TryGetHash(code, out ValueHash256 hash), Is.True, Convert.ToHexString(code));
                    Assert.That(hash, Is.EqualTo(ValueKeccak.Compute(code)));
                }

                byte[][] unknown = [[], Code(63), Code(65), Code(201), Code(64, (63, 1)), Code(100, (50, 1)), Code(100, (50, 0xff)), Code(100, (0, 0x80)), Code(200, (0, 1))];
                foreach (byte[] code in unknown)
                    Assert.That(KnownCodes.TryGetHash(code, out _), Is.False, Convert.ToHexString(code));
            }
        }

        [Test]
        public void Finds_nothing_without_a_profile() =>
            Assert.That(KnownCodes.TryGetHash(Code(64), out _), Is.False);

        private static byte[] Code(int length, params (int At, byte Value)[] bytes)
        {
            byte[] code = new byte[length];
            foreach ((int at, byte value) in bytes) code[at] = value;
            return code;
        }

        /// <summary>Lays the codes out as the generator does.</summary>
        private static void Fill(List<byte[]> codes)
        {
            ProfiledCode[] profile = [.. codes.Select(static c => new ProfiledCode(ValueKeccak.Compute(c).ToByteArray(), c, true, []))];
            KnownCodeTable.CodeBytes = Renderers.KnownCodeBytes(profile, out _);
            List<int> offsets = [0];
            List<byte> hashes = [];
            foreach (byte[] code in codes.OrderBy(static c => c.Length).ThenBy(static c => c, GuestProfile.ByteArrayComparer.Instance))
            {
                offsets.Add(offsets[^1] + code.Length);
                hashes.AddRange(ValueKeccak.Compute(code).ToByteArray());
            }

            KnownCodeTable.OffsetValues = [.. offsets];
            KnownCodeTable.HashBytes = [.. hashes];
        }
    }
}
