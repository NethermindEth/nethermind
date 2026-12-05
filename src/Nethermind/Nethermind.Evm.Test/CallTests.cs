// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Specs;
using NUnit.Framework;

namespace Nethermind.Evm.Test
{
    public class CallTests : VirtualMachineTestsBase
    {
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_isDisposed")]
        private static extern ref bool GetIsDisposed(VmState<EthereumGasPolicy> state);

        protected override ulong BlockNumber => MainnetSpecProvider.ParisBlockNumber;
        protected override ulong Timestamp => MainnetSpecProvider.OsakaBlockTimestamp;

        [Test]
        public void Stack_underflow_on_call([Values(Instruction.CALL, Instruction.CALLCODE, Instruction.DELEGATECALL, Instruction.STATICCALL)] Instruction instruction)
        {
            byte[] code = Prepare.EvmCode
                .PushData(0)
                .PushData(0)
                .PushData("0x805e0d3cde3764a4d0a02f33cf624c8b7cfd911a")
                .PushData("0x793d1e")
                .Op(instruction)
                .Done;

            TestAllTracerWithOutput result = Execute(Activation, 21020, code);
            Assert.That(result.Error, Is.EqualTo("StackUnderflow"));
        }

        [Test]
        public void Out_of_gas_on_call([Values(Instruction.CALL, Instruction.CALLCODE, Instruction.DELEGATECALL, Instruction.STATICCALL)] Instruction instruction)
        {
            byte[] code = Prepare.EvmCode
                .PushData(0)
                .PushData(0)
                .PushData("0x805e0d3cde3764a4d0a02f33cf624c8b7cfd911a")
                .PushData("0x793d1e")
                .PushData("0x793d1e")
                .PushData("0x793d1e")
                .PushData("0x793d1e")
                .Op(instruction)
                .Done;

            TestAllTracerWithOutput result = Execute(Activation, 21020, code);
            Assert.That(result.Error, Is.EqualTo("OutOfGas"));
        }

        [TestCase(Instruction.CALL, 99, 1)]
        [TestCase(Instruction.CALLCODE, 100, 0)]
        [TestCase(Instruction.DELEGATECALL, 100, 0)]
        [TestCase(Instruction.STATICCALL, 100, 0)]
        public void Empty_code_call_preserves_balance_semantics(Instruction instruction, int expectedRecipientBalance, int expectedTargetBalance)
        {
            Address target = TestItem.AddressC;
            byte[] code = BuildEmptyCodeCall(instruction, target);
            (Block block, Transaction transaction) = PrepareTx(Activation, 100_000, code, value: 0);

            TransactionResult result = _processor.Execute(
                transaction,
                new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)),
                NullTxTracer.Instance);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.TransactionExecuted, Is.True);
                Assert.That(TestState.GetBalance(Recipient), Is.EqualTo((UInt256)expectedRecipientBalance * 1.Ether));
                Assert.That(TestState.GetBalance(target), Is.EqualTo((UInt256)expectedTargetBalance * 1.Ether));
            }
        }

        [Test]
        public void Empty_code_staticcall_touches_existing_empty_account()
        {
            Address target = TestItem.AddressC;
            TestState.CreateAccount(target, UInt256.Zero);
            byte[] code = BuildEmptyCodeCall(Instruction.STATICCALL, target);
            (Block block, Transaction transaction) = PrepareTx(Activation, 100_000, code, value: 0);

            TransactionResult result = _processor.Execute(
                transaction,
                new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)),
                NullTxTracer.Instance);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.TransactionExecuted, Is.True);
                Assert.That(TestState.AccountExists(target), Is.False);
            }
        }

        [Test]
        public void Value_less_precompile_call_deletes_only_an_existing_empty_account(
            [Values(Instruction.CALL, Instruction.STATICCALL)] Instruction instruction,
            [Values(false, true)] bool exists,
            [Values(false, true)] bool empty,
            [Values(false, true)] bool traceActions)
        {
            Address precompile = IdentityPrecompile.Address;
            if (exists)
            {
                TestState.CreateAccount(precompile, UInt256.Zero);
                if (!empty) TestState.IncrementNonce(precompile, 1);
            }

            // An action tracer keeps STATICCALL off the inline precompile path, so the call reaches RunPrecompile.
            TransactionResult result = ExecuteValueLessPrecompileCall(
                instruction, precompile, Activation, new TracingFlagsTracer(traceActions, false, false, false));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.TransactionExecuted, Is.True);
                Assert.That(TestState.AccountExists(precompile), Is.EqualTo(exists && !empty));
            }
        }

        [Test]
        public void Value_less_precompile_call_keeps_the_created_account_before_eip158()
        {
            Address precompile = IdentityPrecompile.Address;

            TransactionResult result = ExecuteValueLessPrecompileCall(
                Instruction.CALL, precompile, (MainnetSpecProvider.TangerineWhistleBlockNumber, 0UL), NullTxTracer.Instance);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.TransactionExecuted, Is.True);
                Assert.That(TestState.AccountExists(precompile), Is.True);
            }
        }

        private TransactionResult ExecuteValueLessPrecompileCall(Instruction instruction, Address precompile, ForkActivation activation, ITxTracer tracer)
        {
            byte[] code = instruction == Instruction.CALL
                ? Prepare.EvmCode.Call(precompile, 50_000).Done
                : Prepare.EvmCode.StaticCall(precompile, 50_000).Done;
            (Block block, Transaction transaction) = PrepareTx(activation, 100_000, code, value: 0);
            return _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);
        }

        [Test]
        public void Nested_halt_preserves_ripemd_empty_account_deletion([Values(Instruction.INVALID, Instruction.REVERT)] Instruction halt)
        {
            Address child = TestItem.AddressC;
            TestState.CreateAccount(child, UInt256.Zero);
            byte[] childCode = BuildRipemdTouchThenHalt(halt);
            TestState.InsertCode(child, childCode, SpecProvider.GenesisSpec);
            byte[] code = Prepare.EvmCode
                .Call(child, 150_000)
                .Op(Instruction.POP)
                .Op(Instruction.STOP)
                .Done;
            AssertRipemdTouchPreserved(code, (MainnetSpecProvider.ByzantiumBlockNumber, 0), 300_000);
        }

        [Test]
        public void Top_level_halt_preserves_ripemd_empty_account_deletion([Values(Instruction.INVALID, Instruction.REVERT)] Instruction halt)
        {
            byte[] code = BuildRipemdTouchThenHalt(halt);
            AssertRipemdTouchPreserved(code, (MainnetSpecProvider.ByzantiumBlockNumber, 0), 300_000);
        }

        [Test]
        public void Failed_nested_code_deposit_preserves_ripemd_empty_account_deletion()
        {
            byte[] initCode = BuildRipemdTouchThenReturnInvalidCode();
            byte[] code = Prepare.EvmCode
                .Create(initCode, UInt256.Zero)
                .Op(Instruction.POP)
                .Op(Instruction.STOP)
                .Done;
            AssertRipemdTouchPreserved(code, (MainnetSpecProvider.LondonBlockNumber, 0), 500_000);
        }

        [Test]
        public void Failed_top_level_code_deposit_preserves_ripemd_empty_account_deletion()
        {
            byte[] initCode = BuildRipemdTouchThenReturnInvalidCode();
            AssertRipemdTouchPreserved(initCode, (MainnetSpecProvider.LondonBlockNumber, 0), 500_000, contractCreation: true);
        }

        private void AssertRipemdTouchPreserved(
            byte[] code,
            ForkActivation activation,
            ulong gasLimit,
            bool contractCreation = false)
        {
            TestState.CreateAccount(Ripemd160Precompile.Address, UInt256.Zero);
            (Block block, Transaction transaction) = PrepareTx(activation, gasLimit, code, value: 0);
            if (contractCreation)
            {
                transaction.To = null;
                transaction.Data = code;
            }

            TransactionResult result = _processor.Execute(
                transaction,
                new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)),
                NullTxTracer.Instance);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.TransactionExecuted, Is.True);
                Assert.That(TestState.AccountExists(Ripemd160Precompile.Address), Is.False);
            }
        }

        private static byte[] BuildRipemdTouchThenHalt(Instruction halt)
        {
            Prepare code = Prepare.EvmCode
                .Call(Ripemd160Precompile.Address, 50_000)
                .Op(Instruction.POP)
                .Call(BN254PairingCheckPrecompile.Address, 0)
                .Op(Instruction.POP);

            return halt switch
            {
                Instruction.INVALID => code.Op(Instruction.INVALID).Done,
                Instruction.REVERT => code.Revert(0, 0).Done,
                _ => throw new ArgumentOutOfRangeException(nameof(halt), halt, null),
            };
        }

        private static byte[] BuildRipemdTouchThenReturnInvalidCode() => Prepare.EvmCode
            .Call(Ripemd160Precompile.Address, 50_000)
            .Op(Instruction.POP)
            .PushData(0xef)
            .PushData(0)
            .Op(Instruction.MSTORE8)
            .PushData(1)
            .PushData(0)
            .Op(Instruction.RETURN)
            .Done;

        [Test]
        public void Child_output_copy_preserves_memory_beyond_returned_bytes(
            [Values] bool revert, [Values(0, 31, 1023, 1024)] int outputOffset,
            [Values(0, 1, 8, 64)] int requestedLength, [Values] bool traced, [Values] bool repeatCall)
        {
            Address target = TestItem.AddressC;
            Prepare childBuilder = Prepare.EvmCode
                .PushData("0x010203")
                .PushData(0)
                .Op(Instruction.MSTORE);
            byte[] childCode = (revert ? childBuilder.REVERT(29, 3) : childBuilder.RETURN(29, 3)).Done;
            TestState.CreateAccount(target, UInt256.Zero);
            TestState.InsertCode(target, childCode, SpecProvider.GenesisSpec);

            byte[] dirtyWord = Enumerable.Repeat((byte)0xff, EvmPooledMemory.WordSize).ToArray();
            Prepare parentBuilder = Prepare.EvmCode
                .MSTORE((UInt256)outputOffset, dirtyWord)
                .CALL(50_000, target, 0, 0, 0, (UInt256)outputOffset, (UInt256)requestedLength)
                .Op(Instruction.POP);
            if (repeatCall)
            {
                parentBuilder.CALL(50_000, target, 0, 0, 0, (UInt256)outputOffset, (UInt256)requestedLength)
                    .Op(Instruction.POP);
            }

            byte[] parentCode = parentBuilder
                .Op(Instruction.RETURNDATASIZE)
                .MSTORE((UInt256)(outputOffset + 11))
                .RETURNDATACOPY((UInt256)(outputOffset + 8), 0, 3)
                .RETURN((UInt256)outputOffset, 43)
                .Done;

            TestAllTracerWithOutput tracer = new OutputCopyTracer(traced);
            Execute(tracer, parentCode);
            byte[] expected = new byte[43];
            expected.AsSpan(0, 8).Fill(0xff);
            expected[8] = 1;
            expected[9] = 2;
            expected[10] = 3;
            expected[42] = 3;
            for (int i = 0; i < Math.Min(3, requestedLength); i++) expected[i] = (byte)(i + 1);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tracer.Error, Is.Null);
                Assert.That(tracer.ReturnValue, Is.EqualTo(expected));
            }
        }

        private sealed class OutputCopyTracer(bool traced) : TestAllTracerWithOutput
        {
            public override bool IsTracingInstructions => traced;
            public List<byte[]> StackPushes { get; } = [];
            public override void ReportStackPush(in ReadOnlySpan<byte> stackItem) => StackPushes.Add(stackItem.ToArray());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Nested_return_scratch_keeps_logical_length_after_larger_sibling(bool smallReverts)
        {
            (Address largeTarget, Address smallTarget, byte[] largeOutput, byte[] smallOutput) = SetUpSiblingReturnTargets(smallReverts);

            byte[] dirtyMemory = Enumerable.Repeat(byte.MaxValue, EvmPooledMemory.WordSize).ToArray();
            byte[] parentCode = Prepare.EvmCode
                .CALL(100_000, largeTarget, 0, 0, 0, 0, 0).Op(Instruction.POP)
                .CALL(100_000, smallTarget, 0, 0, 0, 0, 0).Op(Instruction.POP)
                .StoreDataInMemory(0, dirtyMemory)
                .Op(Instruction.RETURNDATASIZE).MSTORE(EvmPooledMemory.WordSize)
                .RETURNDATACOPY(0, 0, (UInt256)smallOutput.Length)
                .RETURN(0, EvmPooledMemory.WordSize * 2)
                .Done;

            byte[] expected = new byte[EvmPooledMemory.WordSize * 2];
            expected.AsSpan(0, EvmPooledMemory.WordSize).Fill(byte.MaxValue);
            smallOutput.CopyTo(expected, 0);
            ((UInt256)smallOutput.Length).ToBigEndian().CopyTo(expected, EvmPooledMemory.WordSize);

            TransactionSubstate result = ExecuteDirect(parentCode, new ReceiptOnlyTracer());

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.ShouldRevert, Is.False);
                Assert.That(result.Output, Is.SequenceEqualTo(expected));
                Assert.That(Machine.RetainedReturnDataScratchLength, Is.GreaterThanOrEqualTo(largeOutput.Length));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Direct_return_data_assignment_preserves_the_full_array(bool reverts)
        {
            byte[] stagedOutput = [0x01];
            byte[] assignedOutput = [0x11, 0x22, 0x33, 0x44];
            DirectReturnDataAssignmentTracer tracer = new(Machine, assignedOutput);
            Prepare code = Prepare.EvmCode.StoreDataInMemory(0, stagedOutput);

            TransactionSubstate result = ExecuteDirect(
                (reverts ? code.REVERT(0, (UInt256)stagedOutput.Length) : code.RETURN(0, (UInt256)stagedOutput.Length)).Done,
                tracer);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tracer.Assigned, Is.True);
                Assert.That(result.ShouldRevert, Is.EqualTo(reverts));
                Assert.That(result.Output, Is.SequenceEqualTo(assignedOutput));
            }
        }

        [Test]
        public void Top_level_return_output_survives_a_later_nested_return()
        {
            byte[] firstOutput = [0x11, 0x22, 0x33, 0x44];
            TransactionSubstate first = ExecuteDirect(
                Prepare.EvmCode.StoreDataInMemory(0, firstOutput).RETURN(0, (UInt256)firstOutput.Length).Done);
            ReadOnlyMemory<byte> retainedOutput = first.Output;

            Address child = TestItem.AddressC;
            byte[] secondOutput = [0x99, 0x88, 0x77, 0x66];
            TestState.CreateAccount(child, UInt256.Zero);
            TestState.InsertCode(child,
                Prepare.EvmCode.StoreDataInMemory(0, secondOutput).RETURN(0, (UInt256)secondOutput.Length).Done,
                SpecProvider.GenesisSpec);
            byte[] secondCode = Prepare.EvmCode
                .CALL(100_000, child, 0, 0, 0, 0, 0).Op(Instruction.POP)
                .Op(Instruction.STOP)
                .Done;

            ExecuteDirect(secondCode);

            Assert.That(retainedOutput, Is.SequenceEqualTo(firstOutput));
        }

        [Test]
        public void Create_deployed_code_is_not_aliased_by_nested_return_scratch()
        {
            TestState.CreateAccount(Recipient, UInt256.Zero);
            Address filler = TestItem.AddressC;
            TestState.CreateAccount(filler, UInt256.Zero);
            TestState.InsertCode(filler,
                Prepare.EvmCode.PushData(0x99).PushData(0).Op(Instruction.MSTORE8).PushData(1).PushData(0).Op(Instruction.RETURN).Done,
                SpecProvider.GenesisSpec);

            byte[] runtimeCode = Prepare.EvmCode
                .PushData(0x2a).PushData(0).Op(Instruction.MSTORE8)
                .PushData(1).PushData(0).Op(Instruction.RETURN)
                .Done;
            byte[] initCode = Prepare.EvmCode.StoreDataInMemory(0, runtimeCode)
                .RETURN(0, (UInt256)runtimeCode.Length)
                .Done;
            Address deployed = ContractAddress.From(Recipient, 0);
            byte[] parentCode = Prepare.EvmCode
                .Create(initCode, UInt256.Zero).Op(Instruction.POP)
                .CALL(100_000, filler, 0, 0, 0, 0, 0).Op(Instruction.POP)
                .CALL(100_000, deployed, 0, 0, 0, 0, 1).Op(Instruction.POP)
                .RETURN(0, 1)
                .Done;

            TransactionSubstate result = ExecuteDirect(parentCode);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.EvmExceptionType, Is.EqualTo(EvmExceptionType.None));
                Assert.That(result.Output, Is.SequenceEqualTo(new byte[] { 0x2a }));
            }
        }

        [Test]
        public void Top_level_create_deployed_code_survives_a_later_nested_return()
        {
            byte[] runtimeCode = Prepare.EvmCode
                .PushData(0x2a).PushData(0).Op(Instruction.MSTORE8)
                .PushData(1).PushData(0).Op(Instruction.RETURN)
                .Op(Instruction.STOP).Op(Instruction.STOP).Op(Instruction.STOP)
                .Op(Instruction.STOP).Op(Instruction.STOP).Op(Instruction.STOP)
                .Done;
            Assert.That(BitOperations.IsPow2(runtimeCode.Length), "precondition: a power-of-two length would fill the reusable scratch exactly");
            byte[] initCode = Prepare.EvmCode.StoreDataInMemory(0, runtimeCode)
                .RETURN(0, (UInt256)runtimeCode.Length)
                .Done;
            (Block block, Transaction deployTx) = PrepareInitTx(Activation, 100_000, initCode);
            Address deployed = ContractAddress.From(Sender, deployTx.Nonce);
            _processor.Execute(deployTx, new BlockExecutionContext(block.Header, Spec), new ReceiptOnlyTracer());

            Address filler = TestItem.AddressC;
            byte[] fillerOutput = Enumerable.Repeat((byte)0x99, runtimeCode.Length).ToArray();
            TestState.CreateAccount(filler, UInt256.Zero);
            TestState.InsertCode(filler,
                Prepare.EvmCode.StoreDataInMemory(0, fillerOutput).RETURN(0, (UInt256)fillerOutput.Length).Done,
                SpecProvider.GenesisSpec);

            Assert.That(TestState.GetCode(deployed), Is.SequenceEqualTo(runtimeCode), "precondition: the create stores the returned bytes");

            ExecuteDirect(Prepare.EvmCode
                .CALL(100_000, filler, 0, 0, 0, 0, 0).Op(Instruction.POP)
                .RETURN(0, (UInt256)runtimeCode.Length)
                .Done, new ReceiptOnlyTracer());

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Machine.RetainedReturnDataScratchLength, Is.GreaterThanOrEqualTo(fillerOutput.Length), "the nested return went through the reusable scratch");
                Assert.That(TestState.GetCode(deployed), Is.SequenceEqualTo(runtimeCode), "later return staging must not rewrite stored code");
            }
        }

        [Test]
        public void Tracer_can_retain_nested_return_output_after_later_sibling_return()
        {
            (Address largeTarget, Address smallTarget, byte[] largeOutput, byte[] smallOutput) = SetUpSiblingReturnTargets(false);
            byte[] parentCode = Prepare.EvmCode
                .CALL(100_000, largeTarget, 0, 0, 0, 0, 0).Op(Instruction.POP)
                .CALL(100_000, smallTarget, 0, 0, 0, 0, 0).Op(Instruction.POP)
                .Op(Instruction.STOP)
                .Done;
            RetainingOutputTracer tracer = new();

            ExecuteDirect(parentCode, tracer);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tracer.Outputs.Count, Is.GreaterThanOrEqualTo(2));
                Assert.That(tracer.Outputs[0], Is.SequenceEqualTo(largeOutput));
                Assert.That(tracer.Outputs[1], Is.SequenceEqualTo(smallOutput));
                Assert.That(Machine.RetainedReturnDataScratchLength, Is.Zero);
            }
        }

        [TestCase(false, false, false, false, true, TestName = "Nested_return_scratch_WithoutRetainingTracer_IsUsed")]
        [TestCase(true, false, false, false, false, TestName = "Nested_return_scratch_WhenTracingActions_IsNotUsed")]
        [TestCase(false, true, false, false, false, TestName = "Nested_return_scratch_WhenTracingInstructions_IsNotUsed")]
        [TestCase(false, false, true, false, false, TestName = "Nested_return_scratch_WhenTracingMemory_IsNotUsed")]
        [TestCase(false, false, false, true, false, TestName = "Nested_return_scratch_WhenTracingReturnData_IsNotUsed")]
        public void Nested_return_scratch_follows_tracer_capabilities(
            bool actions, bool instructions, bool memory, bool returnData, bool expectScratch)
        {
            (Address largeTarget, _, byte[] largeOutput, _) = SetUpSiblingReturnTargets(false);
            byte[] parentCode = Prepare.EvmCode
                .CALL(100_000, largeTarget, 0, 0, 0, 0, 0).Op(Instruction.POP)
                .Op(Instruction.STOP)
                .Done;

            ExecuteDirect(parentCode, new TracingFlagsTracer(actions, instructions, memory, returnData));

            Assert.That(Machine.RetainedReturnDataScratchLength,
                expectScratch ? Is.GreaterThanOrEqualTo(largeOutput.Length) : Is.Zero,
                "a tracer that may keep a nested output must disable the reusable return scratch");
        }

        [Test]
        public void Top_level_output_uses_scratch_only_when_the_tracer_reads_no_output(
            [Values] bool reverts, [Values] bool tracesOutput, [Values] bool isCreate)
        {
            byte[] data = [0x01, 0x02, 0x03];
            Prepare code = Prepare.EvmCode.StoreDataInMemory(0, data);

            TransactionSubstate result = ExecuteDirect(
                (reverts ? code.REVERT(0, (UInt256)data.Length) : code.RETURN(0, (UInt256)data.Length)).Done,
                new OutputFilterTracer(tracesOutput),
                isCreate ? ExecutionType.CREATE : ExecutionType.TRANSACTION);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.ShouldRevert, Is.EqualTo(reverts));
                Assert.That(result.Output, Is.SequenceEqualTo(data));
                Assert.That(Machine.RetainedReturnDataScratchLength,
                    tracesOutput || isCreate ? Is.Zero : Is.GreaterThanOrEqualTo(data.Length),
                    "only a call whose output no tracer reads may stage it in the reusable scratch");
            }
        }

        [Test]
        public void Transaction_output_reaches_only_a_tracer_that_reads_it([Values] bool reverts, [Values] bool tracesOutput)
        {
            byte[] data = [0x01, 0x02, 0x03];
            Prepare code = Prepare.EvmCode.StoreDataInMemory(0, data);

            OutputFilterAllTracer tracer = Execute(
                new OutputFilterAllTracer(tracesOutput),
                (reverts ? code.REVERT(0, (UInt256)data.Length) : code.RETURN(0, (UInt256)data.Length)).Done);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tracer.StatusCode, Is.EqualTo(reverts ? StatusCode.Failure : StatusCode.Success));
                Assert.That(tracer.ReturnValue, tracesOutput ? Is.EqualTo(data) : Is.Empty);
            }
        }

        private sealed class OutputFilterTracer(bool tracesOutput) : TxTracer, ITxOutputTracingFilter
        {
            public override bool IsTracingReceipt => true;
            public bool IsTracingOutput => tracesOutput;
        }

        private sealed class OutputFilterAllTracer(bool tracesOutput) : TestAllTracerWithOutput, ITxOutputTracingFilter
        {
            public bool IsTracingOutput => tracesOutput;
        }

        private (Address LargeTarget, Address SmallTarget, byte[] LargeOutput, byte[] SmallOutput) SetUpSiblingReturnTargets(bool smallReverts)
        {
            Address largeTarget = TestItem.AddressC;
            Address smallTarget = TestItem.AddressD;
            byte[] largeOutput = Enumerable.Repeat((byte)0xa5, 2048).ToArray();
            byte[] smallOutput = [0x12, 0x34];
            TestState.CreateAccount(largeTarget, UInt256.Zero);
            TestState.CreateAccount(smallTarget, UInt256.Zero);
            TestState.InsertCode(largeTarget,
                Prepare.EvmCode.StoreDataInMemory(0, largeOutput).RETURN(0, (UInt256)largeOutput.Length).Done,
                SpecProvider.GenesisSpec);
            Prepare smallCode = Prepare.EvmCode.StoreDataInMemory(0, smallOutput);
            TestState.InsertCode(smallTarget,
                (smallReverts ? smallCode.REVERT(0, (UInt256)smallOutput.Length) : smallCode.RETURN(0, (UInt256)smallOutput.Length)).Done,
                SpecProvider.GenesisSpec);
            return (largeTarget, smallTarget, largeOutput, smallOutput);
        }

        private sealed class ReceiptOnlyTracer : TxTracer
        {
            public override bool IsTracingReceipt => true;
        }

        private sealed class DirectReturnDataAssignmentTracer(EthereumVirtualMachine machine, byte[] output) : TxTracer
        {
            public bool Assigned { get; private set; }

            public override bool IsTracingInstructions => true;

            public override void ReportOperationRemainingGas(ulong gas)
            {
                if (!Assigned && machine.ReturnData is byte[])
                {
                    machine.ReturnData = output;
                    Assigned = true;
                }
            }
        }

        private sealed class TracingFlagsTracer : TxTracer
        {
            public TracingFlagsTracer(bool actions, bool instructions, bool memory, bool returnData)
            {
                IsTracingActions = actions;
                IsTracingInstructions = instructions;
                IsTracingMemory = memory;
                IsTracingReturnData = returnData;
            }
        }

        private sealed class RetainingOutputTracer : TxTracer
        {
            public override bool IsTracingActions => true;
            public List<ReadOnlyMemory<byte>> Outputs { get; } = [];

            public override void ReportActionEnd(ulong gas, ReadOnlyMemory<byte> output)
            {
                if (!output.IsEmpty) Outputs.Add(output);
            }
        }

        private TransactionSubstate ExecuteDirect(byte[] code, ITxTracer? tracer = null, ExecutionType executionType = ExecutionType.TRANSACTION)
        {
            if (!TestState.AccountExists(Recipient)) TestState.CreateAccount(Recipient, UInt256.Zero);

            ExecutionEnvironment env = ExecutionEnvironment.Rent(
                new CodeInfo(code), Recipient, Sender, Recipient, 0, UInt256.Zero, ReadOnlyMemory<byte>.Empty);
            using StackAccessTracker accessTracker = new();
            Snapshot snapshot = TestState.TakeSnapshot();
            using VmState<EthereumGasPolicy> vmState = VmState<EthereumGasPolicy>.RentTopLevel(
                EthereumGasPolicy.FromULong(1_000_000), executionType, env, in accessTracker, in snapshot);
            Machine.SetBlockExecutionContext(new BlockExecutionContext(Build.A.Block.TestObject.Header, Spec));
            Machine.SetTxExecutionContext(new TxExecutionContext(Sender, CodeInfoRepository, null, UInt256.Zero));

            ITxTracer effectiveTracer = tracer ?? NullTxTracer.Instance;
            return effectiveTracer.IsTracingInstructions
                ? Machine.ExecuteTransaction<OnFlag>(vmState, TestState, effectiveTracer)
                : Machine.ExecuteTransaction<OffFlag>(vmState, TestState, effectiveTracer);
        }

        [Test]
        public void Child_receives_input_across_memory_boundaries(
            [Values(0, 31, 1023, 1024)] int inputOffset,
            [Values(0, 1, 32, 64)] int inputLength, [Values] bool traced)
        {
            byte[] data = new byte[64];
            for (int i = 0; i < data.Length; i++) data[i] = (byte)(i + 1);
            byte[] childCode = Prepare.EvmCode
                .Op(Instruction.CALLDATASIZE).PushData(0).PushData(0).Op(Instruction.CALLDATACOPY)
                .Op(Instruction.CALLDATASIZE).PushData(0).Op(Instruction.RETURN).Done;
            TestState.CreateAccount(TestItem.AddressC, UInt256.Zero);
            TestState.InsertCode(TestItem.AddressC, childCode, SpecProvider.GenesisSpec);
            byte[] parentCode = Prepare.EvmCode.StoreDataInMemory(inputOffset, data)
                .CALL(50_000, TestItem.AddressC, 0, (UInt256)inputOffset, (UInt256)inputLength, 2048, (UInt256)inputLength)
                .Op(Instruction.POP).RETURN(2048, (UInt256)inputLength).Done;
            AssertSuccessfulOutput(parentCode, data.AsSpan(0, inputLength).ToArray(), traced);
        }

        [Test]
        public void Resumed_call_pushes_status_after_a_full_stack(
            [Values(Instruction.CALL, Instruction.CALLCODE, Instruction.DELEGATECALL, Instruction.STATICCALL)] Instruction instruction,
            [Values] bool revert, [Values] bool traced)
        {
            byte[] childCode = Prepare.EvmCode.PushData(0).PushData(0)
                .Op(revert ? Instruction.REVERT : Instruction.RETURN).Done;
            TestState.CreateAccount(TestItem.AddressC, UInt256.Zero);
            TestState.InsertCode(TestItem.AddressC, childCode, SpecProvider.GenesisSpec);
            bool hasValue = instruction is Instruction.CALL or Instruction.CALLCODE;
            Prepare parent = Prepare.EvmCode;
            for (int i = 0; i < 1024 - (hasValue ? 7 : 6); i++) parent.Op(Instruction.PUSH0);
            parent.PushData(0).PushData(0).PushData(0).PushData(0);
            if (hasValue) parent.PushData(0);
            byte[] code = parent.PushData(TestItem.AddressC).PushData(50_000).Op(instruction)
                .PushData(0).Op(Instruction.MSTORE).RETURN(0, 32).Done;
            AssertSuccessfulOutput(code, ((UInt256)(revert ? 0 : 1)).ToBigEndian(), traced, [(byte)(revert ? 0 : 1)]);
        }

        [Test]
        public void Resumed_create_pushes_result_after_a_full_stack(
            [Values(Instruction.CREATE, Instruction.CREATE2)] Instruction instruction,
            [Values] bool revert, [Values] bool traced)
        {
            byte[] initCode = Prepare.EvmCode.PushData(0).PushData(0)
                .Op(revert ? Instruction.REVERT : Instruction.RETURN).Done;
            Prepare parent = Prepare.EvmCode.StoreDataInMemory(0, initCode);
            for (int i = 0; i < (instruction == Instruction.CREATE2 ? 1020 : 1021); i++) parent.Op(Instruction.PUSH0);
            if (instruction == Instruction.CREATE2) parent.Op(Instruction.PUSH0);
            byte[] code = parent.PushData(initCode.Length).PushData(0).PushData(0).Op(instruction)
                .PushData(0).Op(Instruction.MSTORE).RETURN(0, 32).Done;
            byte[] expected = new byte[32];
            if (!revert)
            {
                Address address = instruction == Instruction.CREATE2
                    ? ContractAddress.From(Recipient, new byte[32], initCode)
                    : ContractAddress.From(Recipient, 0);
                address.Bytes.CopyTo(expected.AsSpan(12));
            }
            AssertSuccessfulOutput(code, expected, traced, revert ? [0] : expected[12..]);
        }

        private void AssertSuccessfulOutput(byte[] code, byte[] expected, bool traced, byte[]? expectedResumePush = null)
        {
            OutputCopyTracer tracer = new(traced);
            Execute(tracer, code);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(tracer.Error, Is.Null);
                Assert.That(tracer.ReturnValue, Is.EqualTo(expected));
                // The resumed result precedes the three arguments pushed for MSTORE and RETURN.
                if (traced && expectedResumePush is not null)
                    Assert.That(tracer.StackPushes[^4], Is.EqualTo(expectedResumePush));
            }
        }

        [Test]
        public void Create_init_code_survives_reverted_frame_reuse()
        {
            byte[] initCode = Prepare.EvmCode.Revert(0, 0).Done;
            byte[] createCode = Prepare.EvmCode
                .Create(initCode, UInt256.Zero)
                .Op(Instruction.STOP)
                .Done;
            RetainedCreateInputTracer tracer = new(Machine);

            Execute(tracer, createCode);
            Assert.That(tracer.CreateInput, Is.SequenceEqualTo(initCode));

            byte[] replacement = new byte[EvmPooledMemory.WordSize];
            Array.Fill(replacement, (byte)0xa5);
            byte[] overwriteCode = Prepare.EvmCode
                .StoreDataInMemory(0, replacement)
                .Op(Instruction.STOP)
                .Done;
            Execute(tracer, overwriteCode);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tracer.CreateReverted, Is.True);
                Assert.That(tracer.SecondTopLevelState, Is.SameAs(tracer.FirstTopLevelState));
                Assert.That(tracer.CreateInput, Is.SequenceEqualTo(initCode));
            }
        }

        [Test]
        public void Cancellation_in_nested_frame_disposes_active_frames()
        {
            Address middle = TestItem.AddressC;
            Address leaf = TestItem.AddressD;
            TestState.CreateAccount(middle, UInt256.Zero);
            TestState.CreateAccount(leaf, UInt256.Zero);
            byte[] leafCode = [(byte)Instruction.STOP];
            TestState.InsertCode(leaf, leafCode, SpecProvider.GenesisSpec);
            byte[] middleCode = Prepare.EvmCode
                .CALL(50_000, leaf, 0, 0, 0, 0, 0)
                .Op(Instruction.STOP)
                .Done;
            TestState.InsertCode(middle, middleCode, SpecProvider.GenesisSpec);
            byte[] code = Prepare.EvmCode
                .CALL(50_000, middle, 0, 0, 0, 0, 0)
                .Op(Instruction.STOP)
                .Done;
            (Block block, Transaction transaction) = PrepareTx(Activation, 100_000, code, value: 0);
            CancelOnNestedFrameTracer tracer = new(Machine);

            Assert.Throws<OperationCanceledException>(() =>
                _processor.Execute(
                    transaction,
                    new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)),
                    tracer));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tracer.ParentState, Is.Not.Null);
                Assert.That(tracer.IntermediateState, Is.Not.Null);
                Assert.That(tracer.CancelledState, Is.Not.Null);
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(GetStateStack().Count, Is.Zero);
                Assert.That(tracer.IntermediateState, Is.Not.SameAs(tracer.ParentState));
                Assert.That(tracer.IntermediateState, Is.Not.SameAs(tracer.CancelledState));
                Assert.That(GetIsDisposed(tracer.ParentState!), Is.True);
                Assert.That(GetIsDisposed(tracer.IntermediateState!), Is.True);
                Assert.That(GetIsDisposed(tracer.CancelledState!), Is.True);
            }
        }

        private VmStateStack<EthereumGasPolicy> GetStateStack() =>
            (VmStateStack<EthereumGasPolicy>)typeof(VirtualMachine<EthereumGasPolicy>)
                .GetField("_stateStack", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(Machine)!;

        private sealed class CancelOnNestedFrameTracer(EthereumVirtualMachine machine) : TestAllTracerWithOutput, ITxTracer
        {
            private int _pollCount;

            public VmState<EthereumGasPolicy>? ParentState { get; private set; }
            public VmState<EthereumGasPolicy>? IntermediateState { get; private set; }
            public VmState<EthereumGasPolicy>? CancelledState { get; private set; }

            bool ITxTracer.IsCancelable => true;

            bool ITxTracer.IsCancelled
            {
                get
                {
                    if (++_pollCount == 1)
                    {
                        ParentState = machine.VmState;
                        return false;
                    }

                    if (_pollCount == 2)
                    {
                        IntermediateState = machine.VmState;
                        return false;
                    }

                    CancelledState = machine.VmState;
                    return true;
                }
            }
        }

        private sealed class RetainedCreateInputTracer(EthereumVirtualMachine machine) : TestAllTracerWithOutput
        {
            private int _transactionCount;

            public ReadOnlyMemory<byte> CreateInput { get; private set; }
            public bool CreateReverted { get; private set; }
            public VmState<EthereumGasPolicy>? FirstTopLevelState { get; private set; }
            public VmState<EthereumGasPolicy>? SecondTopLevelState { get; private set; }

            public override void ReportAction(ulong gas, UInt256 value, Address from, Address to,
                ReadOnlyMemory<byte> input, ExecutionType callType, bool isPrecompileCall = false)
            {
                base.ReportAction(gas, value, from, to, input, callType, isPrecompileCall);

                if (callType == ExecutionType.TRANSACTION)
                {
                    if (_transactionCount++ == 0)
                        FirstTopLevelState = machine.VmState;
                    else
                        SecondTopLevelState = machine.VmState;
                }
                else if (callType == ExecutionType.CREATE)
                {
                    CreateInput = input;
                }
            }

            public override void ReportActionRevert(ulong gas, ReadOnlyMemory<byte> output)
            {
                base.ReportActionRevert(gas, output);
                CreateReverted = true;
            }
        }

        private static byte[] BuildEmptyCodeCall(Instruction instruction, Address target) =>
            instruction switch
            {
                Instruction.CALL => Prepare.EvmCode.CallWithValue(target, 50_000, 1.Ether).Done,
                Instruction.CALLCODE => Prepare.EvmCode.CallCode(target, 50_000, 1.Ether).Done,
                Instruction.DELEGATECALL => Prepare.EvmCode.DelegateCall(target, 50_000).Done,
                Instruction.STATICCALL => Prepare.EvmCode.StaticCall(target, 50_000).Done,
                _ => throw new ArgumentOutOfRangeException(nameof(instruction), instruction, null)
            };

        [Test]
        public void Jump_after_a_nested_call_validates_against_the_resumed_frame()
        {
            TestState.CreateAccount(TestItem.AddressC, 1.Ether);
            TestState.InsertCode(TestItem.AddressC, Prepare.EvmCode.Op(Instruction.STOP).Done, SpecProvider.GenesisSpec);

            // The destination fits a PUSH1 in both builds, so the probe has the layout of the real code.
            int jumpDest = CallThenJump(1).Done.Length;
            byte[] code = CallThenJump(jumpDest)
                .Op(Instruction.JUMPDEST)
                .PushData(1)
                .PushData(0)
                .Op(Instruction.SSTORE)
                .Done;

            TestAllTracerWithOutput result = Execute(code);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Error, Is.Null);
                AssertStorage(UInt256.Zero, new byte[] { 1 });
            }

            static Prepare CallThenJump(int destination) => Prepare.EvmCode
                .Call(TestItem.AddressC, 50000)
                .Op(Instruction.POP)
                .PushData(destination)
                .Op(Instruction.JUMP)
                .Op(Instruction.INVALID);
        }

        public enum LeafCall
        {
            ReturnsMoreThanTheWindow,
            RevertsAfterStore,
            RunsOutOfGas,
            StoresReceivedValue,
            StoresInStaticCall,
            PrecompileReceivesValue,
            CreateFromInitCode,
        }

        private const int LeafValue = 7;

        [Test]
        public void Leaf_child_runs_as_on_the_frame_loop([Values] LeafCall leafCall)
        {
            Address leaf = leafCall switch
            {
                LeafCall.PrecompileReceivesValue => IdentityPrecompile.Address,
                LeafCall.CreateFromInitCode => ContractAddress.From(Recipient, 0),
                _ => TestItem.AddressC,
            };
            (Instruction instruction, UInt256 value, ulong gas, Prepare leafCode) = leafCall switch
            {
                LeafCall.ReturnsMoreThanTheWindow => (Instruction.STATICCALL, UInt256.Zero, 50_000UL,
                    Prepare.EvmCode.PushData(0x2a).PushData(0).Op(Instruction.MSTORE).PushData(0x2b).PushData(32).Op(Instruction.MSTORE).RETURN(0, 64)),
                LeafCall.RevertsAfterStore => (Instruction.CALL, UInt256.Zero, 50_000UL,
                    Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).PushData(0x2a).PushData(0).Op(Instruction.MSTORE).REVERT(0, 32)),
                LeafCall.RunsOutOfGas => (Instruction.CALL, UInt256.Zero, 10_000UL,
                    Prepare.EvmCode.Op(Instruction.JUMPDEST).PushData(0).Op(Instruction.JUMP)),
                LeafCall.StoresReceivedValue => (Instruction.CALL, (UInt256)LeafValue, 50_000UL,
                    Prepare.EvmCode.Op(Instruction.CALLVALUE).PushData(0).Op(Instruction.SSTORE)),
                LeafCall.StoresInStaticCall => (Instruction.STATICCALL, UInt256.Zero, 50_000UL,
                    Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE)),
                LeafCall.PrecompileReceivesValue => (Instruction.CALL, (UInt256)LeafValue, 50_000UL, Prepare.EvmCode),
                LeafCall.CreateFromInitCode => (Instruction.CREATE, UInt256.Zero, 0UL, Prepare.EvmCode.RETURN(0, 1)),
                _ => throw new ArgumentOutOfRangeException(nameof(leafCall), leafCall, null),
            };

            TestState.CreateAccount(Recipient, 1.Ether);
            if (leafCall is not (LeafCall.PrecompileReceivesValue or LeafCall.CreateFromInitCode))
            {
                TestState.CreateAccount(leaf, UInt256.Zero);
                TestState.InsertCode(leaf, leafCode.Done, SpecProvider.GenesisSpec);
            }

            byte[] parentCode = BuildLeafCallReport(instruction, leaf, value, gas, leafCode.Done);
            (byte[] output, UInt256 leafSlot, UInt256 leafBalance) = RunLeafCall(parentCode, leaf, callDepth: 0, nested: true);

            byte[] expectedResult = leafCall switch
            {
                LeafCall.CreateFromInitCode => leaf.Bytes.PadLeft(32),
                LeafCall.ReturnsMoreThanTheWindow or LeafCall.StoresReceivedValue or LeafCall.PrecompileReceivesValue => UInt256.One.ToBigEndian(),
                _ => UInt256.Zero.ToBigEndian(),
            };
            (int returnDataSize, int copiedWord, int storedValue, int receivedValue) = leafCall switch
            {
                LeafCall.ReturnsMoreThanTheWindow => (64, 0x2a, 0, 0),
                LeafCall.RevertsAfterStore => (32, 0x2a, 0, 0),
                LeafCall.StoresReceivedValue => (0, 0, LeafValue, LeafValue),
                LeafCall.PrecompileReceivesValue => (0, 0, 0, LeafValue),
                _ => (0, 0, 0, 0),
            };

            using (Assert.EnterMultipleScope())
            {
                Assert.That(output[..32], Is.EqualTo(((UInt256)copiedWord).ToBigEndian()), "copied output");
                Assert.That(output[32..64], Is.EqualTo(Enumerable.Repeat(byte.MaxValue, 32).ToArray()), "memory past the output window");
                Assert.That(output[64..96], Is.EqualTo(expectedResult), "call result");
                Assert.That(output[96..128], Is.EqualTo(((UInt256)returnDataSize).ToBigEndian()), "return data size");
                Assert.That(leafSlot, Is.EqualTo((UInt256)storedValue), "leaf storage");
                Assert.That(leafBalance, Is.EqualTo((UInt256)receivedValue), "leaf balance");
                Assert.That(RunLeafCall(parentCode, leaf, callDepth: 0, nested: false), Is.EqualTo((output, leafSlot, leafBalance)), "frame loop");
            }
        }

        [Test]
        public void Leaf_child_keeps_the_call_depth_limit([Values] bool atLimit)
        {
            byte[] leafCode = Prepare.EvmCode.PushData(0x2a).PushData(0).Op(Instruction.MSTORE).RETURN(0, 32).Done;
            TestState.CreateAccount(TestItem.AddressC, UInt256.Zero);
            TestState.InsertCode(TestItem.AddressC, leafCode, SpecProvider.GenesisSpec);
            byte[] parentCode = BuildLeafCallReport(Instruction.STATICCALL, TestItem.AddressC, UInt256.Zero, 50_000, leafCode);
            int callDepth = VirtualMachineStatics.MaxCallDepth - (atLimit ? 0 : 1);

            byte[] output = RunLeafCall(parentCode, TestItem.AddressC, callDepth, nested: true).Output;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(output[64..96], Is.EqualTo((atLimit ? UInt256.Zero : UInt256.One).ToBigEndian()), "call result");
                Assert.That(output[..32], Is.EqualTo((atLimit ? UInt256.Zero : (UInt256)0x2a).ToBigEndian()), "copied output");
                Assert.That(RunLeafCall(parentCode, TestItem.AddressC, callDepth, nested: false).Output, Is.EqualTo(output), "frame loop");
            }
        }

        /// <summary>
        /// Builds code that calls or creates <paramref name="target"/> with a 32-byte output window at 0, then returns five
        /// words: the window, the word after it (filled with ones first), the call result, the return data size and the gas left.
        /// </summary>
        private static byte[] BuildLeafCallReport(Instruction instruction, Address target, UInt256 value, ulong gas, byte[] initCode)
        {
            Prepare code = Prepare.EvmCode.StoreDataInMemory(32, Enumerable.Repeat(byte.MaxValue, 32).ToArray());
            if (instruction == Instruction.CREATE)
            {
                code = code.StoreDataInMemory(256, initCode).PushData(initCode.Length).PushData(256).PushData(value).Op(instruction);
            }
            else
            {
                code = code.PushData(32).PushData(0).PushData(0).PushData(0);
                if (instruction is Instruction.CALL or Instruction.CALLCODE) code = code.PushData(value);
                code = code.PushData(target).PushData((UInt256)gas).Op(instruction);
            }

            return code
                .PushData(64).Op(Instruction.MSTORE)
                .Op(Instruction.RETURNDATASIZE).PushData(96).Op(Instruction.MSTORE)
                .Op(Instruction.GAS).PushData(128).Op(Instruction.MSTORE)
                .RETURN(0, 160)
                .Done;
        }

        /// <summary>Runs <paramref name="parentCode"/> as a top-level frame at <paramref name="callDepth"/>, then restores the state.</summary>
        /// <param name="nested">Whether leaf children may run nested in their caller; an action tracer keeps every child on the frame loop.</param>
        private (byte[] Output, UInt256 LeafSlot, UInt256 LeafBalance) RunLeafCall(byte[] parentCode, Address leaf, int callDepth, bool nested)
        {
            if (!TestState.AccountExists(Recipient)) TestState.CreateAccount(Recipient, UInt256.Zero);

            Snapshot snapshot = TestState.TakeSnapshot();
            ExecutionEnvironment env = ExecutionEnvironment.Rent(
                new CodeInfo(parentCode), Recipient, Sender, Recipient, callDepth, UInt256.Zero, ReadOnlyMemory<byte>.Empty);
            using StackAccessTracker accessTracker = new();
            using VmState<EthereumGasPolicy> vmState = VmState<EthereumGasPolicy>.RentTopLevel(
                EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, in accessTracker, in snapshot);
            Machine.SetBlockExecutionContext(new BlockExecutionContext(Build.A.Block.TestObject.Header, Spec));
            Machine.SetTxExecutionContext(new TxExecutionContext(Sender, CodeInfoRepository, null, UInt256.Zero));

            ITxTracer tracer = nested ? new ReceiptOnlyTracer() : new TracingFlagsTracer(actions: true, instructions: false, memory: false, returnData: false);
            TransactionSubstate substate = Machine.ExecuteTransaction<OffFlag>(vmState, TestState, tracer);
            Assert.That(substate.IsError, Is.False, "parent frame");

            TestState.Get(new StorageCell(leaf, UInt256.Zero), out UInt256 leafSlot);
            (byte[], UInt256, UInt256) result = (substate.Output.ToArray(), leafSlot, TestState.GetBalance(leaf));
            TestState.Restore(snapshot);
            return result;
        }
    }
}
