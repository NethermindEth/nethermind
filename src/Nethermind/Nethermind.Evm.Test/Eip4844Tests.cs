// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Specs;
using NUnit.Framework;
using Nethermind.Int256;
using Nethermind.Core;

namespace Nethermind.Evm.Test;

[TestFixture]
public class Eip4844Tests : VirtualMachineTestsBase
{
    protected override ulong BlockNumber => MainnetSpecProvider.ParisBlockNumber;
    protected override ulong Timestamp => MainnetSpecProvider.CancunBlockTimestamp;

    [TestCase(0, 0, Description = "Should return 0 when no hashes")]
    [TestCase(1, 1, Description = "Should return 0 when out of range")]
    [TestCase(2, 1, Description = "Should return 0 when way out of range")]
    [TestCase(0, 1, Description = "Should return hash, when exists")]
    [TestCase(1, 3, Description = "Should return hash, when exists")]
    [TestCase(1L << 32, 1, Description = "A wide index must not alias the first hash")]
    [TestCase(0, 1, 31, Description = "A short hash is left padded")]
    public void Test_blobhash_index_in_range(long index, int blobhashesCount, int hashLength = 32)
    {
        byte[][] hashes = new byte[blobhashesCount][];
        for (int i = 0; i < blobhashesCount; i++)
        {
            hashes[i] = new byte[hashLength];
            for (int n = 0; n < blobhashesCount; n++)
            {
                hashes[i][n] = (byte)((i * 3 + 10 * 7) % 256);
            }
        }
        byte[] expectedOutput = new byte[32];
        if (index < blobhashesCount) hashes[index].CopyTo(expectedOutput, 32 - hashLength);

        // Cost of transaction call + PUSH1 x4 + MSTORE (entry cost + 1 memory cell used)
        const ulong gasCostOfCallingWrapper = GasCostOf.Transaction + GasCostOf.VeryLow * 5 + GasCostOf.Memory;

        byte[] code = Prepare.EvmCode
            .PushData(new UInt256((ulong)index))
            .BLOBHASH()
            .MSTORE(0)
            .Return(32, 0)
            .Done;

        TestAllTracerWithOutput result = Execute(Activation, 50000, code, blobVersionedHashes: hashes);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(result.ReturnValue, Is.EqualTo(expectedOutput));
        }
        AssertGas(result, gasCostOfCallingWrapper + GasCostOf.BlobHash);
    }

    [Test]
    public void Test_blobhash_null_hash_throws()
    {
        byte[] code = Prepare.EvmCode
            .PushData(UInt256.Zero)
            .BLOBHASH()
            .Done;

        Assert.That(
            () => Execute(Activation, 50000, code, blobVersionedHashes: [null!]),
            Throws.TypeOf<InvalidOperationException>()
                .With.Message.EqualTo("Blob versioned hashes must not contain null elements."));
    }
}
