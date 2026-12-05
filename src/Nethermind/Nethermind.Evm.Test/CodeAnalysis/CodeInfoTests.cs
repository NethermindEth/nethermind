// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.Precompiles;
using NUnit.Framework;

namespace Nethermind.Evm.Test.CodeAnalysis
{
    [TestFixture]
    public class CodeInfoTests
    {
        [Test]
        [Repeat(10)]
        public async Task Concurrent_first_use_publishes_complete_bitmap([Values(64, 66, 32768)] int length)
        {
            // Readers that use the code first at the same time each analyze it; each must see a complete bitmap.
            const int Readers = 4;
            CodeInfo codeInfo = new(GroupedJumpDestinations(length));
            TaskCompletionSource startReaders = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task[] readers = new Task[Readers];
            for (int reader = 0; reader < readers.Length; reader++)
            {
                readers[reader] = Task.Run(async () =>
                {
                    await startReaders.Task;
                    AssertGroupedJumpDestinations(codeInfo, length);
                });
            }

            startReaders.TrySetResult();
            await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(30));
        }

        private const int GroupSize = 4;
        private const int JumpDestOffset = 2;

        /// <summary>Repeats PUSH1 JUMPDEST JUMPDEST STOP, so the third byte of each whole group is the only jump destination.</summary>
        private static byte[] GroupedJumpDestinations(int length)
        {
            byte[] code = new byte[length];
            for (int i = 0; i <= length - GroupSize; i += GroupSize)
            {
                code[i] = (byte)Instruction.PUSH1;
                code[i + 1] = (byte)Instruction.JUMPDEST;
                code[i + JumpDestOffset] = (byte)Instruction.JUMPDEST;
            }

            return code;
        }

        private static void AssertGroupedJumpDestinations(CodeInfo codeInfo, int length)
        {
            int mismatch = -1;
            for (int offset = 0; offset < length && mismatch < 0; offset++)
            {
                bool expected = offset < length - length % GroupSize && offset % GroupSize == JumpDestOffset;
                if (codeInfo.ValidateJump(offset) != expected) mismatch = offset;
            }
            Assert.That(mismatch, Is.EqualTo(-1), "first offset with an unexpected jump-destination bit");
        }

        [Test]
        public async Task Analysis_failure_is_reported_to_every_reader([Values(1, 23)] int length)
        {
            InvalidOperationException expected = new("analysis failed");
            using GatedCodeMemory memory = new(new byte[length], () => throw expected);
            CodeInfo codeInfo = new(memory.Memory);

            for (int reader = 0; reader < 2; reader++)
            {
                Exception? actual = await Task.Run(() =>
                {
                    try
                    {
                        codeInfo.ValidateJump(0);
                        return null;
                    }
                    catch (Exception exception)
                    {
                        return exception;
                    }
                }).WaitAsync(TimeSpan.FromSeconds(30));
                Assert.That(actual, Is.SameAs(expected));
            }
        }

        [Test]
        public async Task Concurrent_delegation_getter_returns_same_address_instance()
        {
            const int Workers = 4;
            byte[] code = new byte[Eip7702Constants.DelegationHeaderLength + Address.Size];
            Eip7702Constants.DelegationHeader.CopyTo(code);
            using Barrier barrier = new(Workers);
            using GatedCodeMemory memory = new(code, () =>
            {
                if (!barrier.SignalAndWait(TimeSpan.FromSeconds(30)))
                {
                    throw new TimeoutException("delegation getters did not reach the span barrier");
                }
            });
            CodeInfo codeInfo = new(memory.Memory);

            Task<Address?>[] workers = new Task<Address?>[Workers];
            for (int worker = 0; worker < workers.Length; worker++)
            {
                workers[worker] = Task.Factory.StartNew(
                    () => codeInfo.DelegatedAddress,
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
            }

            Address?[] addresses = await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(30));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(addresses, Is.All.SameAs(addresses[0]));
                Assert.That(addresses[0], Is.EqualTo(Address.Zero));
            }
        }

        [Test]
        public void Execution_code_replaces_the_callers_code([Values] bool sliced)
        {
            byte[] source = [0xfe, 0x60, 0x01, 0x60, 0x02, 0x01, 0xfe];
            ReadOnlyMemory<byte> code = sliced ? source.AsMemory(1, 5) : source;
            CodeInfo codeInfo = new(code);
            ReadOnlyMemory<byte> earlierView = codeInfo.Code;

            ReadOnlySpan<byte> execution = codeInfo.ExecutionCodeSpan;
            ReadOnlySpan<byte> padding = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref MemoryMarshal.GetReference(execution), execution.Length), CodeInfo.ExecutionPadding);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(execution, Is.SequenceEqualTo(code));
                Assert.That(padding.ToArray(), Is.All.EqualTo(0));
                Assert.That(Unsafe.AreSame(ref MemoryMarshal.GetReference(codeInfo.CodeSpan), ref MemoryMarshal.GetReference(execution)), Is.True,
                    "Code must be served from the padded copy rather than keep the caller's array alongside it");
                Assert.That(Unsafe.AreSame(ref MemoryMarshal.GetReference(codeInfo.ExecutionCodeSpan), ref MemoryMarshal.GetReference(execution)), Is.True);
                Assert.That(earlierView, Is.SequenceEqualTo(code));
            }
        }

        [TestCase(5)]
        [TestCase(0, TestName = "Empty code")]
        public void Executable_code_memory_executes_without_a_copy(int length)
        {
            // Storage reads code straight into this memory, so first execution must not copy it a second time.
            ReadOnlyMemory<byte> code = ExecutableCodeMemory.Allocate(length, out Span<byte> destination);
            destination.Fill(0x5b);
            CodeInfo codeInfo = new(code);

            ReadOnlySpan<byte> execution = codeInfo.ExecutionCodeSpan;
            ReadOnlySpan<byte> padding = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref MemoryMarshal.GetReference(execution), execution.Length), CodeInfo.ExecutionPadding);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(execution, Is.SequenceEqualTo(code));
                Assert.That(padding.ToArray(), Is.All.EqualTo(0));
                Assert.That(Unsafe.AreSame(ref MemoryMarshal.GetReference(code.Span), ref MemoryMarshal.GetReference(execution)), Is.True);
            }
        }

        [Test]
        public void Precompile_descriptor_preserves_stored_code_for_inspection([Values] bool hasCode)
        {
            byte[] code = hasCode ? [(byte)Instruction.JUMPDEST] : [];
            CodeInfo codeInfo = new(IdentityPrecompile.Instance, code);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(codeInfo.Precompile, Is.SameAs(IdentityPrecompile.Instance));
                Assert.That(codeInfo.IsPrecompile, Is.True);
                Assert.That(codeInfo.IsEmpty, Is.False);
                Assert.That(codeInfo.Code.ToArray(), Is.EqualTo(code));
                Assert.That(codeInfo.CodeSpan.SequenceEqual(code), Is.True);
                Assert.That(codeInfo.ValidateJump(0), Is.False);
            }
        }

        [Test]
        public void Precompile_descriptor_without_stored_code_remains_a_nonempty_marker()
        {
            CodeInfo codeInfo = new(IdentityPrecompile.Instance);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(codeInfo.Precompile, Is.SameAs(IdentityPrecompile.Instance));
                Assert.That(codeInfo.IsPrecompile, Is.True);
                Assert.That(codeInfo.IsEmpty, Is.False);
                Assert.That(codeInfo.CodeSpan.IsEmpty, Is.True);
                Assert.That(codeInfo.ValidateJump(0), Is.False);
            }
        }

        [Test]
        public void A_slice_of_executable_code_memory_is_copied()
        {
            // Only the whole allocation is followed by zeroed padding; a slice's next bytes are more code.
            ReadOnlyMemory<byte> code = ExecutableCodeMemory.Allocate(4, out Span<byte> destination);
            destination.Fill(0x60);
            CodeInfo codeInfo = new(code[..2]);

            ReadOnlySpan<byte> execution = codeInfo.ExecutionCodeSpan;
            ReadOnlySpan<byte> padding = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref MemoryMarshal.GetReference(execution), execution.Length), CodeInfo.ExecutionPadding);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(execution, Is.SequenceEqualTo(new byte[] { 0x60, 0x60 }));
                Assert.That(padding.ToArray(), Is.All.EqualTo(0));
                Assert.That(Unsafe.AreSame(ref MemoryMarshal.GetReference(code.Span), ref MemoryMarshal.GetReference(execution)), Is.False);
            }
        }

        [TestCase(0, TestName = "Apart")]
        [TestCase(8, TestName = "Overlapping its source")]
        public unsafe void Placed_code_memory_is_padded_in_place(int sourceOffset)
        {
            byte[] memory = GC.AllocateArray<byte>(64, pinned: true);
            memory.AsSpan().Fill(0xff);
            byte[] code = [0x60, 0x01, 0x5b];
            code.CopyTo(memory.AsSpan(sourceOffset));
            ReadOnlySpan<byte> source = sourceOffset == 0 ? code : memory.AsSpan(sourceOffset, code.Length);

            ReadOnlyMemory<byte> placed = ExecutableCodeMemory.Place(memory, source, out ValueHash256 codeHash);

            using MemoryHandle whole = placed.Pin();
            using MemoryHandle tail = placed[1..].Pin();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(placed.ToArray(), Is.EqualTo(code));
                Assert.That(codeHash, Is.EqualTo(ValueKeccak.Compute(code)));
                Assert.That(memory.AsSpan(code.Length, CodeInfo.ExecutionPadding).ToArray(), Is.All.EqualTo(0));
                Assert.That(memory[code.Length + CodeInfo.ExecutionPadding], Is.EqualTo(0xff));
                Assert.That(Unsafe.AreSame(ref MemoryMarshal.GetReference(placed.Span), ref memory[0]), Is.True);
                Assert.That((nint)whole.Pointer, Is.EqualTo((nint)Unsafe.AsPointer(ref memory[0])));
                Assert.That((nint)tail.Pointer, Is.EqualTo((nint)Unsafe.AsPointer(ref memory[1])));
                Assert.That(ExecutableCodeMemory.IsPlaced(placed), Is.True);
                Assert.That(ExecutableCodeMemory.TryGetExecutionBuffer(placed, out _), Is.False);
            }
        }

        [Test]
        public void Only_the_whole_of_placed_code_memory_is_recognised()
        {
            byte[] memory = GC.AllocateArray<byte>(64, pinned: true);
            ReadOnlyMemory<byte> placed = ExecutableCodeMemory.Place(memory, [0x60, 0x01, 0x5b], out _);

            using (Assert.EnterMultipleScope())
            {
                // A slice's next bytes are more code; wrapped memory promises no padding.
                Assert.That(ExecutableCodeMemory.IsPlaced(placed[1..]), Is.False);
                Assert.That(ExecutableCodeMemory.IsPlaced(placed[..2]), Is.False);
                Assert.That(ExecutableCodeMemory.IsPlaced(ExecutableCodeMemory.Wrap(memory.AsSpan(0, 3))), Is.False);
                Assert.That(ExecutableCodeMemory.IsPlaced(ExecutableCodeMemory.Copy(memory.AsSpan(0, 3))), Is.False);
                Assert.That(ExecutableCodeMemory.IsPlaced(memory.AsMemory(0, 3)), Is.False);
            }
        }

        [Test]
        public unsafe void Input_buffer_code_memory_is_padded_in_place()
        {
            byte[] code = [0x60, 0x01, 0x5b];
            byte[] codeAndPadding = new byte[code.Length + CodeInfo.ExecutionPadding];
            codeAndPadding.AsSpan().Fill(0xff);
            code.CopyTo(codeAndPadding, 0);

            ReadOnlyMemory<byte> wrapped = ExecutableCodeMemory.WrapInputBuffer(codeAndPadding, code.Length);

            using MemoryHandle whole = wrapped.Pin();
            using MemoryHandle tail = wrapped[1..].Pin();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(wrapped.ToArray(), Is.EqualTo(code));
                Assert.That((nint)whole.Pointer, Is.EqualTo((nint)Unsafe.AsPointer(ref codeAndPadding[0])));
                Assert.That((nint)tail.Pointer, Is.EqualTo((nint)Unsafe.AsPointer(ref codeAndPadding[1])));
                Assert.That(() => ExecutableCodeMemory.WrapInputBuffer(new byte[code.Length + CodeInfo.ExecutionPadding - 1], code.Length), Throws.InstanceOf<ArgumentOutOfRangeException>());
                Assert.That(codeAndPadding.AsSpan(code.Length).ToArray(), Is.All.EqualTo(0));
                Assert.That(Unsafe.AreSame(ref MemoryMarshal.GetReference(wrapped.Span), ref codeAndPadding[0]), Is.True);
                Assert.That(ExecutableCodeMemory.TryGetInputBuffer(wrapped, out byte[]? buffer), Is.True);
                Assert.That(buffer, Is.SameAs(codeAndPadding));
                Assert.That(ExecutableCodeMemory.TryGetExecutionBuffer(wrapped, out _), Is.False);
                Assert.That(ExecutableCodeMemory.IsPlaced(wrapped), Is.False);
            }
        }

        [Test]
        public void Only_the_whole_of_input_buffer_code_memory_is_recognised()
        {
            byte[] codeAndPadding = new byte[3 + CodeInfo.ExecutionPadding];
            ReadOnlyMemory<byte> wrapped = ExecutableCodeMemory.WrapInputBuffer(codeAndPadding, 3);
            byte[] memory = GC.AllocateArray<byte>(64, pinned: true);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(ExecutableCodeMemory.TryGetInputBuffer(wrapped[..3], out _), Is.True);
                Assert.That(ExecutableCodeMemory.TryGetInputBuffer(wrapped[1..], out _), Is.False);
                Assert.That(ExecutableCodeMemory.TryGetInputBuffer(wrapped[..2], out _), Is.False);
                Assert.That(ExecutableCodeMemory.TryGetInputBuffer(wrapped[1..2], out _), Is.False);
                Assert.That(ExecutableCodeMemory.TryGetInputBuffer(ExecutableCodeMemory.Wrap(memory.AsSpan(0, 3)), out _), Is.False);
                Assert.That(ExecutableCodeMemory.TryGetInputBuffer(ExecutableCodeMemory.Place(memory, [0x60, 0x01, 0x5b], out _), out _), Is.False);
                Assert.That(ExecutableCodeMemory.TryGetInputBuffer(ExecutableCodeMemory.Copy(memory.AsSpan(0, 3)), out _), Is.False);
                Assert.That(ExecutableCodeMemory.TryGetInputBuffer(codeAndPadding.AsMemory(0, 3), out _), Is.False);
            }
        }

        [Test]
        public void Wrapped_code_memory_reads_in_place()
        {
            byte[] memory = GC.AllocateArray<byte>(8, pinned: true);
            memory.AsSpan().Fill(0x5b);

            ReadOnlyMemory<byte> wrapped = ExecutableCodeMemory.Wrap(memory.AsSpan(2, 4));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(wrapped.Length, Is.EqualTo(4));
                Assert.That(Unsafe.AreSame(ref MemoryMarshal.GetReference(wrapped.Span), ref memory[2]), Is.True);
                Assert.That(Unsafe.AreSame(ref MemoryMarshal.GetReference(wrapped[1..].Span), ref memory[3]), Is.True);
            }
        }

        [Test]
        public void Retains_a_whole_array_without_boxing()
        {
            byte[] source = [0x60, 0x01, 0x60, 0x02, 0x01];

            Assert.That(CodeField(new CodeInfo(source)), Is.SameAs(source));
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_code")]
        private static extern ref object CodeField(CodeInfo codeInfo);

        [TestCase("", ExpectedResult = true, TestName = "Empty code")]
        [TestCase("6001600201", ExpectedResult = true, TestName = "No call or create")]
        [TestCase("6000f1", ExpectedResult = false, TestName = "CALL")]
        [TestCase("f2", ExpectedResult = false, TestName = "CALLCODE")]
        [TestCase("f4", ExpectedResult = false, TestName = "DELEGATECALL")]
        [TestCase("fa", ExpectedResult = false, TestName = "STATICCALL")]
        [TestCase("f0", ExpectedResult = false, TestName = "CREATE")]
        [TestCase("f5", ExpectedResult = false, TestName = "CREATE2")]
        [TestCase("60f1", ExpectedResult = true, TestName = "CALL in PUSH1 data")]
        [TestCase("7f00000000000000000000000000000000000000000000000000000000000000f1", ExpectedResult = true, TestName = "CALL in the last byte of PUSH32 data")]
        [TestCase("7f00000000000000000000000000000000000000000000000000000000000000f100f0", ExpectedResult = false, TestName = "CREATE after PUSH32 data")]
        [TestCase("62f1f0", ExpectedResult = true, TestName = "CALL and CREATE in truncated PUSH3 data")]
        public bool Is_leaf_when_no_call_or_create_is_outside_push_data(string code) =>
            new CodeInfo(Bytes.FromHexString(code)).IsLeaf;

        [TestCase(-1, false)]
        [TestCase(0, true)]
        [TestCase(1, false)]
        public void Validates_when_only_jump_dest_present(int destination, bool isValid)
        {
            byte[] code =
            {
                (byte)Instruction.JUMPDEST
            };

            CodeInfo codeInfo = new(code);

            Assert.That(codeInfo.ValidateJump(destination), Is.EqualTo(isValid));
        }

        [Test]
        public void Validates_when_push_with_data_like_jump_dest()
        {
            byte[] code =
            {
                (byte)Instruction.PUSH1,
                (byte)Instruction.JUMPDEST
            };

            CodeInfo codeInfo = new(code);

            Assert.That(codeInfo.ValidateJump(1), Is.False);
        }

        [Test]
        public void Validate_CodeBitmap_With_Push10()
        {
            byte[] code =
            {
                (byte)Instruction.PUSH10,
                1,2,3,4,5,6,7,8,9,10,
                (byte)Instruction.JUMPDEST
            };

            CodeInfo codeInfo = new(code);

            Assert.That(codeInfo.ValidateJump(11), Is.True);
        }

        [Test]
        public void Validate_CodeBitmap_With_Push30()
        {
            byte[] code =
            {
                (byte)Instruction.PUSH30,
                1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28,29,30,
                (byte)Instruction.JUMPDEST
            };

            CodeInfo codeInfo = new(code);

            Assert.That(codeInfo.ValidateJump(31), Is.True);
        }

        [Test]
        public void Small_Jumpdest()
        {
            byte[] code =
            {
                0x5b,0x5b,0x5b,0x5b,0x5b,0x5b,0x5b,0x5b,0x5b,0x5b,0x5b,0x5b,0x5b,0x5b,0x5b,0x5b,0x5b,0x5b,0x5b,0x5b
            };

            CodeInfo codeInfo = new(code);

            Assert.That(codeInfo.ValidateJump(10), Is.True);
        }

        [Test]
        public void Small_Push1()
        {
            byte[] code =
            {
                0x60,0x60,0x60,0x60,0x60,0x60,0x60,0x60,0x60,0x60,0x60,0x60,0x60,0x60,0x60,0x60,0x60,0x60,0x60,0x60,0x60,0x60,
            };

            CodeInfo codeInfo = new(code);

            Assert.That(codeInfo.ValidateJump(10), Is.False);
        }

        [Test]
        public void Jumpdest_Over10k()
        {
            byte[] code = Enumerable.Repeat((byte)0x5b, 10_001).ToArray();

            CodeInfo codeInfo = new(code);

            Assert.That(codeInfo.ValidateJump(10), Is.True);
        }

        [Test]
        public void Push1_Over10k()
        {
            byte[] code = Enumerable.Repeat((byte)0x60, 10_001).ToArray();

            CodeInfo codeInfo = new(code);

            Assert.That(codeInfo.ValidateJump(10), Is.False);
        }

        [Test]
        public void Push1Jumpdest_Over10k()
        {
            byte[] code = new byte[10_001];
            for (int i = 0; i < code.Length; i++)
            {
                code[i] = i % 2 == 0 ? (byte)0x60 : (byte)0x5b;
            }

            CodeInfo codeInfo = new(code);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(codeInfo.ValidateJump(10), Is.False);
                Assert.That(codeInfo.ValidateJump(11), Is.False); // 0x5b but not JUMPDEST but data
            }
        }

        [Test]
        public void PushNJumpdest_Over10k([Range(1, 32)] int n)
        {
            byte[] code = new byte[10_001];

            // One vector (aligned), half vector to unalign
            int i;
            for (i = 0; i < Vector256<byte>.Count * 2 + Vector128<byte>.Count; i++)
            {
                code[i] = (byte)0x5b;
            }
            for (; i < Vector256<byte>.Count * 3; i++)
            {
                //
            }
            bool triggerPushes = false;
            for (; i < code.Length; i++)
            {
                if (i % (n + 1) == 0)
                {
                    triggerPushes = true;
                }
                if (triggerPushes)
                {
                    code[i] = i % (n + 1) == 0 ? (byte)(0x60 + n - 1) : (byte)0x5b;
                }
            }

            CodeInfo codeInfo = new(code);

            for (i = 0; i < Vector256<byte>.Count * 2 + Vector128<byte>.Count; i++)
            {
                Assert.That(codeInfo.ValidateJump(i), Is.True);
            }
            for (; i < Vector256<byte>.Count * 3; i++)
            {
                Assert.That(codeInfo.ValidateJump(i), Is.False);
            }
            for (; i < code.Length; i++)
            {
                Assert.That(codeInfo.ValidateJump(i), Is.False); // Are 0x5b but not JUMPDEST but data
            }
        }

        [TestCaseSource(nameof(Codes))]
        public void JumpDestinationAnalyzer_are_equivalent(byte[] codeInput)
        {
            for (int i = 1; i <= codeInput.Length; i++)
            {
                AssertKernelsMatchReference(codeInput.AsSpan(0, i));
            }

            AssertAnalysisMatchesReference(codeInput);
        }

        [Test]
        public void Every_opcode_matches_the_reference_at_block_edges([Range(0, 255)] int op)
        {
            byte[] code = new byte[200];
            foreach (int position in BlockEdgeOffsets)
            {
                code.AsSpan().Fill((byte)Instruction.JUMPDEST);
                code[position] = (byte)op;
                AssertKernelsMatchReference(code);
            }
        }

        /// <param name="background">0: JUMPDEST everywhere; 1: STOP everywhere; 2: PUSH1 JUMPDEST pairs before the push and JUMPDEST after it.</param>
        [Test]
        public void Every_push_matches_the_reference_at_every_offset([Range((int)Instruction.PUSH1, (int)Instruction.PUSH32)] int push, [Range(0, 2)] int background)
        {
            byte[] code = new byte[256];
            for (int position = 0; position < 200; position++)
            {
                code.AsSpan().Fill(background == 1 ? (byte)Instruction.STOP : (byte)Instruction.JUMPDEST);
                if (background == 2)
                {
                    for (int i = 0; i < position; i += 2) code[i] = (byte)Instruction.PUSH1;
                }

                code[position] = (byte)push;
                AssertKernelsMatchReference(code);
            }
        }

        [Test]
        public void Random_bytecode_matches_the_reference([Range(0, 59)] int seed)
        {
            byte[][] alphabets =
            [
                [0x00, 0x5b], [0x00, 0x5b, 0x60], [0x5b, 0x60], [0x5b, 0x60, 0x61, 0x7f], [0x60, 0x7f, 0x5b, 0x70],
                [0x5b, 0x60, 0x61], [0x60, 0x61], [0x7f], [0x00],
            ];
            uint state = ((uint)seed * 2654435761u) | 1u;
            for (int sample = 0; sample < 40; sample++)
            {
                int length = 1 + (int)(NextRandom(ref state) % (sample % 10 == 0 ? 5000u : 700u));
                byte[] code = new byte[length];
                byte[] alphabet = alphabets[seed % alphabets.Length];
                for (int i = 0; i < length; i++)
                {
                    // Seeds 0..19 draw any byte; 20..39 keep one alphabet; 40..59 switch alphabet every 64 bytes.
                    if (seed >= 40 && (i & 63) == 0) alphabet = alphabets[NextRandom(ref state) % (uint)alphabets.Length];
                    code[i] = seed < 20 ? (byte)NextRandom(ref state) : alphabet[NextRandom(ref state) % (uint)alphabet.Length];
                }

                AssertKernelsMatchReference(code);
            }
        }

        /// <remarks>
        /// Even seeds leave out DUPN, SWAPN and EXCHANGE, so a CALLDEST byte is never an EIP-8024 immediate and the analysis
        /// takes its vectorized form; odd seeds include them, so most samples take the EIP-8024 walk.
        /// </remarks>
        [Test]
        public void Call_destinations_match_the_eip8024_walk([Range(0, 19)] int seed)
        {
            byte[] alphabet = seed % 2 == 0
                ? [0x00, 0x5b, 0xbb, 0x60, 0x61, 0x7f]
                : [0x00, 0x5b, 0xbb, 0x60, 0x61, 0x7f, 0xe6, 0xe7, 0xe8];
            uint state = ((uint)seed * 2654435761u) | 1u;
            for (int sample = 0; sample < 40; sample++)
            {
                byte[] code = new byte[1 + (int)(NextRandom(ref state) % (sample % 10 == 0 ? 5000u : 700u))];
                for (int i = 0; i < code.Length; i++)
                    code[i] = sample % 4 == 0 ? (byte)NextRandom(ref state) : alphabet[NextRandom(ref state) % (uint)alphabet.Length];

                CodeInfo codeInfo = new(code);
                Assert.That(codeInfo.JumpAndCallDestinationBitmap, Is.EqualTo(CallDestinationWalk(code)), $"seed {seed} sample {sample}");
            }
        }

        [Test]
        public void Code_without_call_destinations_shares_the_jump_bitmap()
        {
            CodeInfo codeInfo = new(new byte[] { (byte)Instruction.PUSH1, (byte)Instruction.CALLDEST - 1, (byte)Instruction.JUMPDEST });

            Assert.That(codeInfo.JumpAndCallDestinationBitmap, Is.SameAs(codeInfo.JumpDestinationBitmap));
        }

        /// <summary>Marks every JUMPDEST and CALLDEST instruction, stepping over PUSH data and valid EIP-8024 immediates.</summary>
        private static long[] CallDestinationWalk(byte[] code)
        {
            long[] bitmap = JumpDestinationAnalyzer.CreateBitmap(code.Length);
            // Code that starts with STOP halts before any jump, so it is not analyzed.
            if (code[0] == (byte)Instruction.STOP) return new long[1];

            for (int pc = 0; pc < code.Length; pc++)
            {
                byte op = code[pc];
                byte next = pc + 1 < code.Length ? code[pc + 1] : (byte)0x5b;
                if (op is (byte)Instruction.JUMPDEST or (byte)Instruction.CALLDEST) bitmap[pc >> 6] |= 1L << pc;
                else if (op is >= (byte)Instruction.PUSH1 and <= (byte)Instruction.PUSH32) pc += op - (byte)Instruction.PUSH1 + 1;
                else if (op is (byte)Instruction.DUPN or (byte)Instruction.SWAPN && next is not (>= 0x5b and <= 0x7f)) pc++;
                else if (op is (byte)Instruction.EXCHANGE && next is not (>= 0x52 and <= 0x7f)) pc++;
            }

            return bitmap;
        }

        [TestCaseSource(nameof(EdgeCases))]
        public void Edge_cases_match_the_reference(byte[] code)
        {
            AssertKernelsMatchReference(code);
            AssertAnalysisMatchesReference(code);
        }

        private static IEnumerable<TestCaseData> EdgeCases()
        {
            // Two blocks analyzed together must each be lifted from their own entry. A PUSH2 keeps a pair off the
            // PUSH1 carry arithmetic, which would otherwise decode it without lifting.
            yield return Case("JUMPDEST at 0 and PUSH2 at 126", Filled(128, 0x00, (0, 0x5b), (126, 0x61)));
            yield return Case("JUMPDEST at 0, PUSH2 at 126, JUMPDEST at 129", Filled(192, 0x00, (0, 0x5b), (126, 0x61), (129, 0x5b)));
            // Pairs without PUSH2..PUSH32 take the PUSH1 carry arithmetic, which must honor PUSH data carried in from
            // a general pair, carry a PUSH1 at the last byte of a block or pair, and hand that carry back.
            yield return Case("JUMPDEST at 0 and PUSH1 at 127 before two JUMPDESTs", Filled(130, 0x00, (0, 0x5b), (127, 0x60), (128, 0x5b), (129, 0x5b)));
            yield return Case("PUSH2 at 126 carries into a PUSH1 at 128", Filled(256, 0x5b, (126, 0x61), (128, 0x60)));
            yield return Case("PUSH2 at 126 carries into the first of two pairs without PUSH", Filled(384, 0x5b, (126, 0x61)));
            yield return Case("PUSH1 at 63 carries into a PUSH1 at 64", Filled(128, 0x5b, (63, 0x60), (64, 0x60)));
            yield return Case("PUSH1 at 127 carries into a pair with a PUSH2", Filled(256, 0x5b, (127, 0x60), (200, 0x61)));
            yield return Case("Odd 0x60 run filling block B carries into the next pair", [.. Filled(128, 0x60, (0, 0x5b)), .. Filled(128, 0x5b)]);
            yield return Case("Even 0x60 run filling block B carries nothing", [.. Filled(128, 0x60, (0, 0x5b), (1, 0x5b)), .. Filled(128, 0x5b)]);
            // A block without a JUMPDEST still carries PUSH data into the next block.
            yield return Case("PUSH4 at 62 covers JUMPDESTs at 64 to 66", Filled(128, 0x00, (62, 0x63), (64, 0x5b), (65, 0x5b), (66, 0x5b), (67, 0x5b)));
            // PUSH32 data covers two whole 16-byte blocks.
            yield return Case("PUSH32 at 15 among JUMPDESTs", Filled(80, 0x5b, (15, 0x7f)));
            // PUSH bytes inside data before the entry must not start instructions.
            yield return Case("PUSH32 data holding PUSH32 bytes", Filled(160, 0x5b, (40, 0x7f), (64, 0x7f), (66, 0x7f), (70, 0x7f), (72, 0x7f)));
            yield return Case("PUSH1 run over offsets 60 to 70", Filled(128, 0x5b, (60, 0x60), (61, 0x60), (62, 0x60), (63, 0x60), (64, 0x60), (65, 0x60), (66, 0x60), (67, 0x60), (68, 0x60), (69, 0x60), (70, 0x60)));
            // EIP-8024: DUPN, SWAPN and EXCHANGE immediates are not skipped by jump-destination analysis.
            yield return Case("DUPN JUMPDEST", [0xe6, 0x5b]);
            yield return Case("DUPN PUSH1 JUMPDEST", [0xe6, 0x60, 0x5b]);
            yield return Case("DUPN, SWAPN and EXCHANGE before JUMPDESTs in 70 bytes", Filled(70, 0x00, (0, 0x5b), (40, 0xe6), (41, 0x5b), (60, 0xe7), (61, 0x5b), (62, 0xe8), (63, 0x5b)));
            yield return Case("PUSH32 as the last byte", Filled(129, 0x5b, (128, 0x7f)));
            yield return Case("64 KiB STOP body", Initcode64KiB(static (_, _) => 0x00));
            yield return Case("64 KiB PUSH1 JUMPDEST body", Initcode64KiB(static (_, i) => (i & 1) == 0 ? (byte)0x60 : (byte)0x5b));
            yield return Case("64 KiB random STOP JUMPDEST", Initcode64KiB(static (random, _) => Pick(random, 0x00, 0x5b)));
            yield return Case("64 KiB random STOP JUMPDEST PUSH1", Initcode64KiB(static (random, _) => Pick(random, 0x00, 0x5b, 0x60)));
            yield return Case("64 KiB random JUMPDEST PUSH1", Initcode64KiB(static (random, _) => Pick(random, 0x5b, 0x60)));
            yield return Case("64 KiB random JUMPDEST PUSH1 PUSH2 PUSH3", Initcode64KiB(static (random, _) => Pick(random, 0x5b, 0x60, 0x61, 0x62)));
        }

        private static readonly int[] BlockEdgeOffsets = [0, 1, 14, 15, 16, 17, 31, 32, 33, 62, 63, 64, 65, 126, 127, 128, 129];

        private static TestCaseData Case(string name, byte[] code) => new TestCaseData(code).SetName($"{{m}}({name})");

        private static byte[] Filled(int length, byte fill, params (int Position, byte Op)[] ops)
        {
            byte[] code = new byte[length];
            code.AsSpan().Fill(fill);
            foreach ((int position, byte op) in ops) code[position] = op;
            return code;
        }

        private static byte Pick(Random random, params byte[] ops) => ops[random.Next(ops.Length)];

        /// <summary>
        /// 64 KiB initcode shaped like the execution-specs JUMPDEST benchmarks: PUSH2 0xffff JUMP, 32 bytes that
        /// change per CREATE, the body, and 32 trailing JUMPDESTs.
        /// </summary>
        private static byte[] Initcode64KiB(Func<Random, int, byte> body)
        {
            Random random = new(0);
            byte[] code = new byte[65536];
            for (int i = 0; i < code.Length; i++) code[i] = body(random, i);
            code[0] = (byte)Instruction.PUSH2;
            code[1] = 0xff;
            code[2] = 0xff;
            code[3] = (byte)Instruction.JUMP;
            for (int i = 4; i < 36; i++) code[i] = (byte)random.Next(256);
            code.AsSpan(code.Length - 32).Fill((byte)Instruction.JUMPDEST);
            return code;
        }

        private static uint NextRandom(ref uint state)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            return state;
        }

        /// <summary>Walks the code from offset 0, marking JUMPDEST and skipping PUSH1..PUSH32 data.</summary>
        private static long[] ReferenceBitmap(ReadOnlySpan<byte> code)
        {
            long[] bitmap = JumpDestinationAnalyzer.CreateBitmap(code.Length);
            int position = 0;
            while (position < code.Length)
            {
                byte op = code[position];
                if (op == (byte)Instruction.JUMPDEST) bitmap[position >> 6] |= 1L << position;
                position += op is >= (byte)Instruction.PUSH1 and <= (byte)Instruction.PUSH32 ? op - (byte)Instruction.PUSH1 + 2 : 1;
            }

            return bitmap;
        }

        /// <summary>Checks every kernel the hardware supports against <see cref="ReferenceBitmap"/>.</summary>
        private static void AssertKernelsMatchReference(ReadOnlySpan<byte> code)
        {
            long[] expected = ReferenceBitmap(code);
            AssertBitmap("scalar", JumpDestinationAnalyzer.PopulateJumpDestinationBitmap_Scalar(JumpDestinationAnalyzer.CreateBitmap(code.Length), code), expected, code);
            if (Ssse3.IsSupported)
            {
                AssertBitmap("Ssse3", JumpDestinationAnalyzer.PopulateJumpDestinationBitmap_Ssse3(JumpDestinationAnalyzer.CreateBitmap(code.Length), code), expected, code);
            }

            if (AdvSimd.Arm64.IsSupported)
            {
                AssertBitmap("AdvSimd", JumpDestinationAnalyzer.PopulateJumpDestinationBitmap_AdvSimd(JumpDestinationAnalyzer.CreateBitmap(code.Length), code), expected, code);
            }

            if (Avx2.IsSupported)
            {
                AssertBitmap("Vector256", JumpDestinationAnalyzer.PopulateJumpDestinationBitmap_Vector256(JumpDestinationAnalyzer.CreateBitmap(code.Length), code), expected, code);
            }

            if (Avx512Vbmi.IsSupported && Vector512.IsHardwareAccelerated)
            {
                AssertBitmap("Vector512", JumpDestinationAnalyzer.PopulateJumpDestinationBitmap_Vector512(JumpDestinationAnalyzer.CreateBitmap(code.Length), code), expected, code);
            }
        }

        private static void AssertBitmap(string kernel, long[] actual, long[] expected, ReadOnlySpan<byte> code)
        {
            if (actual.AsSpan().SequenceEqual(expected)) return;

            int offset = 0;
            while (offset < code.Length && JumpDestinationAnalyzer.IsJumpDestination(actual, offset) == JumpDestinationAnalyzer.IsJumpDestination(expected, offset)) offset++;
            int start = Math.Max(0, offset - 64);
            Assert.Fail($"{kernel}: length {code.Length}, first wrong offset {offset}, code from offset {start}: {Convert.ToHexString(code[start..Math.Min(code.Length, offset + 64)])}");
        }

        /// <summary>Checks the production analysis through <see cref="CodeInfo.ValidateJump"/>, including its STOP-at-offset-0 shortcut.</summary>
        private static void AssertAnalysisMatchesReference(byte[] code)
        {
            long[] expected = code.Length == 0 || code[0] == (byte)Instruction.STOP ? JumpDestinationAnalyzer.EmptyBitmap : ReferenceBitmap(code);
            CodeInfo codeInfo = new(code);
            int mismatch = -1;
            for (int offset = 0; offset < code.Length && mismatch < 0; offset++)
            {
                if (codeInfo.ValidateJump(offset) != JumpDestinationAnalyzer.IsJumpDestination(expected, offset)) mismatch = offset;
            }

            Assert.That(mismatch, Is.EqualTo(-1), $"first offset where CodeInfo disagrees with the reference, length {code.Length}");
        }

        private static IEnumerable Codes
        {
            get
            {
                byte[] code = new byte[1024];
                TestCaseData test = new(code);
                test.TestName = "Code_All_0x00";
                yield return test;

                // Runs of plain one-byte instructions bracketing each width a scan steps over in one go: the
                // 8-byte scalar word, the 16-byte Vector128 block, the 32-byte PUSH32 payload and the 64-byte
                // Vector512 chunk. The per-prefix loop also cuts every run off at the end of the code.
                int[] runLengths = [1, 6, 7, 8, 9, 15, 16, 17, 31, 32, 33, 63, 64, 65];
                byte[] markers = [(byte)Instruction.JUMPDEST, (byte)Instruction.PUSH1, (byte)Instruction.PUSH32];
                foreach (int run in runLengths)
                {
                    foreach (byte marker in markers)
                    {
                        code = new byte[1024];
                        for (int i = run; i < code.Length; i += run + 1)
                        {
                            code[i] = marker;
                        }

                        test = new TestCaseData(code);
                        test.TestName = $"Code_Run{run}_{(Instruction)marker}";
                        yield return test;
                    }
                }

                code = new byte[1024];
                code.AsSpan().Fill((byte)0x5b);
                test = new TestCaseData(code);
                test.TestName = "Code_All_JUMPDEST";
                yield return test;

                code = new byte[1024];
                for (int i = 8; i < code.Length - 3; i += 4)
                {
                    code[i] = (byte)Instruction.JUMPDEST;
                    code[i + 1] = (byte)Instruction.PUSH1;
                    code[i + 2] = (byte)Instruction.JUMPDEST;
                    code[i + 3] = (byte)Instruction.JUMPDEST;
                }
                test = new TestCaseData(code);
                test.TestName = "Code_Unaligned_PUSH1_JUMPDEST";
                yield return test;

                for (int start = 0; start <= 1; start++)
                {
                    for (int push = 0x60; push <= 0x7f; push++)
                    {
                        code = new byte[1024];
                        for (int i = 0; i < code.Length; i++)
                        {
                            code[i] = (i + start) % 2 == 0 ? (byte)push : (byte)0x5b;
                        }
                        test = new TestCaseData(code);
                        test.TestName = start == 0 ?
                            $"Code_All_PUSH{push - 0x5f:00}JUMPDEST" :
                            $"Code_All_JUMPDESTPUSH{push - 0x5f:00}";
                        yield return test;
                    }
                }
            }
        }

        // Span callbacks control analysis without adding a production test hook; disposal owns no resources.
        private sealed class GatedCodeMemory(byte[] code, Action beforeRead) : MemoryManager<byte>
        {
            public override Memory<byte> Memory => CreateMemory(code.Length);
            public override Span<byte> GetSpan()
            {
                beforeRead();
                return code;
            }
            public override MemoryHandle Pin(int elementIndex = 0) =>
                throw new NotSupportedException("The analyzer test supports span access only.");
            public override void Unpin() { }
            protected override void Dispose(bool disposing) { }
        }
    }
}
