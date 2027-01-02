// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using NUnit.Framework;

namespace Nethermind.Evm.Test
{
    [TestFixture]
    [Parallelizable(ParallelScope.Self)]
    public class Keccak256Tests : VirtualMachineTestsBase
    {
        private bool _setAuthor;

        protected override Block BuildBlock(ForkActivation activation, SenderRecipientAndMiner senderRecipientAndMiner, Transaction? transaction, ulong blockGasLimit = DefaultBlockGasLimit, ulong excessBlobGas = 0, ulong slotNumber = 0)
        {
            Block block = base.BuildBlock(activation, senderRecipientAndMiner, transaction, blockGasLimit, excessBlobGas);
            if (_setAuthor) block.Header.Author = TestItem.AddressC;
            block.Header.Beneficiary = TestItem.AddressB;
            return block;
        }

        [Test]
        public void Spin_sha3()
        {
            _setAuthor = true;

            byte[] code = Prepare.EvmCode
                .Op(Instruction.JUMPDEST)
                .PushData(32)
                .PushData(0)
                .Op(Instruction.KECCAK256)
                .Op(Instruction.POP)
                .PushData(0)
                .Op(Instruction.JUMP)
                .Done;

            TestAllTracerWithOutput receipt = Execute((8000000, 0), 8000000, code);

            AssertGas(receipt, 8000000);
        }

        [Test]
        public void Empty_keccak_with_zero_or_huge_offset_returns_empty_hash_without_memory_expansion(
            [Values("0x00", "0xffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff")] string offsetHex)
        {
            byte[] code = Prepare.EvmCode
                .PushData(0)
                .PushData(Bytes.FromHexString(offsetHex))
                .Op(Instruction.KECCAK256)
                .PushData(0)
                .Op(Instruction.SSTORE)
                .Done;

            TestAllTracerWithOutput receipt = Execute(Activation, 500_000UL, code);
            Assert.That(receipt.StatusCode, Is.EqualTo(StatusCode.Success));

            AssertStorage(UInt256.Zero, ValueKeccak.OfAnEmptyString.Bytes);
        }
    }

    [TestFixture]
    [Parallelizable(ParallelScope.Self)]
    public class KeccakMemoTests : VirtualMachineTestsBase
    {
        protected override TestAllTracerWithOutput CreateTracer() => new Untraced();

        private sealed class Untraced : TestAllTracerWithOutput
        {
            public override bool IsTracingInstructions => false;
            public override bool IsTracingActions => false;
        }

        private void AssertMemoPopulated(bool expectEviction = false)
        {
            KeccakMemo? memo = Machine._keccakMemo;
            Assert.That(memo, Is.Not.Null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(memo.Entries32, Is.Not.Null);
                Assert.That(memo.Entries64, Is.Not.Null);
                if (expectEviction)
                {
                    // Replacing an entry in a full set toggles its victim bit.
                    Assert.That(memo.Victim32[..].ContainsAnyExcept(0UL), Is.True);
                    Assert.That(memo.Victim64[..].ContainsAnyExcept(0UL), Is.True);
                }
            }
        }

        [Test]
        public void Repeated_mutated_and_swapped_32_and_64_byte_keccaks_match_reference()
        {
            byte[] wordA = Bytes.FromHexString("0x112233445566778899aabbccddeeff000102030405060708090a0b0c0d0e0f10");
            byte[] wordB = Bytes.FromHexString("0xfedcba98765432100123456789abcdefdeadbeefcafebabe0011223344556677");

            byte[] code = Prepare.EvmCode
                // Store A at 0, B at 32; hash 32B(0), repeat 32B(0), hash 64B(0) = A||B, repeat 64B(0)
                .PushData(wordA)
                .PushData(0)
                .Op(Instruction.MSTORE)
                .PushData(wordB)
                .PushData(32)
                .Op(Instruction.MSTORE)
                .PushData(32)
                .PushData(0)
                .Op(Instruction.KECCAK256)
                .Op(Instruction.POP)
                .PushData(32)
                .PushData(0)
                .Op(Instruction.KECCAK256)
                .PushData(0)
                .Op(Instruction.SSTORE)
                .PushData(64)
                .PushData(0)
                .Op(Instruction.KECCAK256)
                .Op(Instruction.POP)
                .PushData(64)
                .PushData(0)
                .Op(Instruction.KECCAK256)
                .PushData(1)
                .Op(Instruction.SSTORE)
                // Mutate in place to B||A at 0..64 and verify no stale memo hit
                .PushData(wordB)
                .PushData(0)
                .Op(Instruction.MSTORE)
                .PushData(wordA)
                .PushData(32)
                .Op(Instruction.MSTORE)
                .PushData(32)
                .PushData(0)
                .Op(Instruction.KECCAK256)
                .PushData(2)
                .Op(Instruction.SSTORE)
                .PushData(64)
                .PushData(0)
                .Op(Instruction.KECCAK256)
                .PushData(3)
                .Op(Instruction.SSTORE)
                .Done;

            TestAllTracerWithOutput receipt = Execute(Activation, 500_000UL, code);
            Assert.That(receipt.StatusCode, Is.EqualTo(StatusCode.Success));
            AssertMemoPopulated();

            byte[] ab = [.. wordA, .. wordB];
            byte[] ba = [.. wordB, .. wordA];
            AssertStorage(0, ValueKeccak.Compute(wordA).Bytes);
            AssertStorage(1, ValueKeccak.Compute(ab).Bytes);
            AssertStorage(2, ValueKeccak.Compute(wordB).Bytes);
            AssertStorage(3, ValueKeccak.Compute(ba).Bytes);
        }

        [Test]
        public void High_cardinality_32_and_64_byte_keccak_loops_exercise_memo_tags_and_eviction()
        {
            // Run 600 chained 32-byte and 64-byte hashes twice so occupied 256-set 2-way buckets exercise
            // both tag rejections and bimodal replacement without ever returning a stale digest.
            byte[] code = Prepare.EvmCode
                .PushData(1)
                .PushData(0)
                .Op(Instruction.MSTORE)
                .PushData(2)
                .PushData(32)
                .Op(Instruction.MSTORE)
                .PushData(600)
                .Op(Instruction.JUMPDEST) // PC 13
                .PushData(32)
                .PushData(0)
                .Op(Instruction.KECCAK256)
                .PushData(0)
                .Op(Instruction.MSTORE)
                .PushData(64)
                .PushData(0)
                .Op(Instruction.KECCAK256)
                .PushData(32)
                .Op(Instruction.MSTORE)
                .PushData(1)
                .Op(Instruction.SWAP1)
                .Op(Instruction.SUB)
                .Op(Instruction.DUP1)
                .PushData(13)
                .Op(Instruction.JUMPI)
                .Op(Instruction.POP)
                .PushData(0)
                .Op(Instruction.MLOAD)
                .PushData(0)
                .Op(Instruction.SSTORE)
                .PushData(32)
                .Op(Instruction.MLOAD)
                .PushData(1)
                .Op(Instruction.SSTORE)
                .Done;

            byte[] slot0 = new UInt256(1).ToBigEndian();
            byte[] slot1 = new UInt256(2).ToBigEndian();
            byte[] combined = new byte[64];
            for (int i = 0; i < 600; i++)
            {
                slot0 = ValueKeccak.Compute(slot0).Bytes.ToArray();
                Buffer.BlockCopy(slot0, 0, combined, 0, 32);
                Buffer.BlockCopy(slot1, 0, combined, 32, 32);
                slot1 = ValueKeccak.Compute(combined).Bytes.ToArray();
            }

            for (int pass = 0; pass < 2; pass++)
            {
                TestAllTracerWithOutput receipt = Execute(Activation, 5_000_000UL, code);
                Assert.That(receipt.StatusCode, Is.EqualTo(StatusCode.Success));
                AssertMemoPopulated(expectEviction: true);
                AssertStorage(0, slot0);
                AssertStorage(1, slot1);
            }
        }
    }
}
