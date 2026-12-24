// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core.Extensions;
using Nethermind.Specs;
using Nethermind.Evm.State;
using Nethermind.Core.Test.Builders;
using NUnit.Framework;
using System.Diagnostics;
using Nethermind.Core;
using Nethermind.Int256;

namespace Nethermind.Evm.Test;

/// <summary>
/// Tests functionality of Transient Storage
/// </summary>
internal class Eip1153Tests : VirtualMachineTestsBase
{
    protected override ulong BlockNumber => MainnetSpecProvider.ParisBlockNumber;
    protected override ulong Timestamp => MainnetSpecProvider.CancunBlockTimestamp;

    /// <summary>
    /// Transient storage should be activated after activation hardfork
    /// </summary>
    [Test]
    public void after_activation_can_call_tstore_tload()
    {
        byte[] code = Prepare.EvmCode
            .StoreDataInTransientStorage(1, 8)
            .LoadDataFromTransientStorage(1)
            .Done;

        TestAllTracerWithOutput result = Execute(code);
        Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
    }

    /// <summary>
    /// Transient storage should not be activated until after activation hardfork
    /// </summary>
    [Test]
    public void before_activation_can_not_call_tstore_tload()
    {
        byte[] code = Prepare.EvmCode
            .StoreDataInTransientStorage(1, 8)
            .Done;

        TestAllTracerWithOutput result = Execute((MainnetSpecProvider.GrayGlacierBlockNumber, MainnetSpecProvider.CancunBlockTimestamp - 1), 100000, code);
        Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Failure));

        code = Prepare.EvmCode
            .LoadDataFromTransientStorage(1)
            .Done;

        result = Execute((MainnetSpecProvider.GrayGlacierBlockNumber, MainnetSpecProvider.CancunBlockTimestamp - 1), 100000, code);
        Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Failure));
    }

    /// <summary>
    /// Uninitialized transient storage is zero
    /// </summary>
    [Test]
    public void tload_uninitialized_returns_zero()
    {
        byte[] code = Prepare.EvmCode
            .LoadDataFromTransientStorage(1)
            .DataOnStackToMemory(0)
            .Return(32, 0)
            .Done;

        TestAllTracerWithOutput result = Execute(code);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));

            // Should be 0 since it's not yet set
            Assert.That((int)result.ReturnValue!.ToUInt256(), Is.EqualTo(0));
        }
    }

    /// <summary>
    /// Simple performance test
    /// </summary>
    [Explicit("Depends on hardware")]
    [Test]
    public void transient_storage_performance_test()
    {
        ulong blockGasLimit = 30000000;
        ulong numOfOps = (blockGasLimit * 95UL / 100UL) / (GasCostOf.TLoad + GasCostOf.TStore + GasCostOf.VeryLow * 4);
        Prepare prepare = Prepare.EvmCode;
        for (ulong i = 0; i < numOfOps; i++)
        {
            prepare.StoreDataInTransientStorage(1, 8);
            prepare.LoadDataFromTransientStorage(1);
            prepare.Op(Instruction.POP);
        }

        byte[] code = prepare.Done;

        long startTime = Stopwatch.GetTimestamp();
        TestAllTracerWithOutput result = Execute((MainnetSpecProvider.GrayGlacierBlockNumber, Timestamp), blockGasLimit, code, blockGasLimit);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(Stopwatch.GetElapsedTime(startTime).TotalMilliseconds < 5000, Is.True);
        }
    }

    /// <summary>
    /// Simple functionality test
    /// </summary>
    [Test]
    public void tload_after_tstore()
    {
        byte[] code = Prepare.EvmCode
            .StoreDataInTransientStorage(1, 8)
            .LoadDataFromTransientStorage(1)
            .DataOnStackToMemory(0)
            .Return(32, 0)
            .Done;

        TestAllTracerWithOutput result = Execute(code);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));

            Assert.That((int)result.ReturnValue!.ToUInt256(), Is.EqualTo(8));
        }
    }

    private static readonly UInt256[] TransientValues =
        [UInt256.Zero, UInt256.One, (UInt256)255, new UInt256(1_000_000_000_000_000_000UL), UInt256.MaxValue,
         new UInt256(0x0123456789abcdef, 0xfedcba9876543210, 0x1020304050607080, 0x8070605040302010)];

    [Test]
    public void storage_load_reuses_key_slot(
        [Values(Instruction.SLOAD, Instruction.TLOAD)] Instruction instruction,
        [Values(0, 1, 1024)] int depth)
    {
        Prepare code = Prepare.EvmCode;
        for (int i = 0; i < depth; i++) code.PushData(UInt256.MaxValue);
        code.Op(instruction);
        TestAllTracerWithOutput result = Execute(code.Done);
        Assert.That(result.StatusCode, Is.EqualTo(depth == 0 ? StatusCode.Failure : StatusCode.Success));
    }

    [Test]
    public void repeated_tstore_preserves_value_and_gas([ValueSource(nameof(TransientValues))] UInt256 value)
    {
        byte[] code = Prepare.EvmCode
            .PushData(value).PushData(0).Op(Instruction.TSTORE)
            .PushData(value).PushData(0).Op(Instruction.TSTORE)
            .LoadDataFromTransientStorage(0)
            .DataOnStackToMemory(0)
            .Return(32, 0)
            .Done;

        TransientStoreTracer result = Execute(new TransientStoreTracer(), code);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(result.ReturnValue!.ToUInt256(), Is.EqualTo(value));
            Assert.That(result.GasSpent, Is.EqualTo(GasCostOf.Transaction + 2 * GasCostOf.TStore + GasCostOf.TLoad + 10 * GasCostOf.VeryLow));
            Assert.That(result.LoadedBytes, Is.EqualTo(value.IsZero ? new byte[] { 0 } : value.ToBigEndian()));
            Assert.That(result.Changes, Is.EqualTo(new (UInt256 NewValue, UInt256 CurrentValue)[]
            {
                (value, UInt256.Zero),
                (value, value),
            }));
        }
    }

    [Test]
    public void tstore_tracing_reports_previous_value([Values] bool tracing)
    {
        byte[] code = Prepare.EvmCode
            .StoreDataInTransientStorage(1, 8)
            .StoreDataInTransientStorage(1, 9)
            .LoadDataFromTransientStorage(1)
            .DataOnStackToMemory(0)
            .Return(32, 0)
            .Done;

        TransientStoreTracer result = Execute(new TransientStoreTracer(tracing), code);
        (UInt256 NewValue, UInt256 CurrentValue)[] expectedChanges = tracing
            ? [((UInt256)8, UInt256.Zero), ((UInt256)9, (UInt256)8)]
            : [];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(result.ReturnValue!.ToUInt256(), Is.EqualTo((UInt256)9));
            Assert.That(result.Changes, Is.EqualTo(expectedChanges));
        }
    }

    [Test]
    public void tstore_tracing_reports_restored_value_after_revert()
    {
        byte[] revertedCode = Prepare.EvmCode
            .StoreDataInTransientStorage(1, 8)
            .Revert(0, 0)
            .Done;

        TestState.CreateAccount(TestItem.AddressD, 1.Ether);
        TestState.InsertCode(TestItem.AddressD, revertedCode, Spec);

        byte[] code = Prepare.EvmCode
            .StoreDataInTransientStorage(1, 7)
            .DynamicCallWithInput(Instruction.DELEGATECALL, TestItem.AddressD, 50000, new byte[32])
            .StoreDataInTransientStorage(1, 9)
            .LoadDataFromTransientStorage(1)
            .DataOnStackToMemory(0)
            .Return(32, 0)
            .Done;

        TransientStoreTracer result = Execute(new TransientStoreTracer(), code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(result.ReturnValue!.ToUInt256(), Is.EqualTo((UInt256)9));
            Assert.That(result.Changes, Is.EqualTo(new (UInt256 NewValue, UInt256 CurrentValue)[]
            {
                ((UInt256)7, UInt256.Zero),
                ((UInt256)8, (UInt256)7),
                ((UInt256)9, (UInt256)7),
            }));
        }
    }

    private sealed class TransientStoreTracer(bool isTracingOpLevelStorage = true) : TestAllTracerWithOutput
    {
        public override bool IsTracingOpLevelStorage => isTracingOpLevelStorage;
        public byte[]? LoadedBytes { get; private set; }
        public List<(UInt256 NewValue, UInt256 CurrentValue)> Changes { get; } = [];

        public override void LoadOperationTransientStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> value)
            => LoadedBytes = value.ToArray();

        public override void SetOperationTransientStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> newValue, ReadOnlySpan<byte> currentValue)
            => Changes.Add((new UInt256(newValue, isBigEndian: true), new UInt256(currentValue, isBigEndian: true)));
    }

    /// <summary>
    /// Testing transient data store/load from different locations
    /// </summary>
    /// <param name="loadLocation">Location</param>
    [Test]
    public void tload_after_tstore_from_different_locations([Values(2, 3, 4, 5, 6)] int loadLocation)
    {
        byte[] code = Prepare.EvmCode
            .StoreDataInTransientStorage(1, 8)
            .LoadDataFromTransientStorage(loadLocation)
            .DataOnStackToMemory(0)
            .Return(32, 0)
            .Done;

        TestAllTracerWithOutput result = Execute(code);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));

            Assert.That((int)result.ReturnValue!.ToUInt256(), Is.EqualTo(0));
        }
    }

    /// <summary>
    /// Contracts have separate transient storage
    /// </summary>
    [Test]
    public void tload_from_different_contract()
    {
        // TLOAD and RETURN the resulting value
        byte[] contractCode = Prepare.EvmCode
            .PushData(1)
            .Op(Instruction.TLOAD)
            .DataOnStackToMemory(0)
            .PushData(32)
            .PushData(0)
            .Op(Instruction.RETURN)
            .Done;

        TestState.CreateAccount(TestItem.AddressD, 1.Ether);
        TestState.InsertCode(TestItem.AddressD, contractCode, Spec);

        // Store 8 at index 1 and call contract from above
        // Return the result received from the contract
        byte[] code = Prepare.EvmCode
            .StoreDataInTransientStorage(1, 8)
            .Call(TestItem.AddressD, 50000)
            .ReturnInnerCallResult()
            .Done;

        TestAllTracerWithOutput result = Execute(code);

        // If transient state was not isolated, the return value would be 8
        Assert.That((int)result.ReturnValue!.ToUInt256(), Is.EqualTo(0));
    }

    /// <summary>
    /// Reentrant calls access the same transient storage
    /// </summary>
    [Test]
    public void tload_from_reentrant_call()
    {
        // If caller is self, TLOAD and return value (break recursion)
        // Else, TSTORE and call self, return the response
        byte[] contractCode = Prepare.EvmCode
            // Check if caller is self
            .Op(Instruction.CALLER)
            .PushData(TestItem.AddressD)
            .Op(Instruction.EQ)
            .PushData(78)
            .Op(Instruction.JUMPI)

            // Non-reentrant, call self after TSTORE
            .StoreDataInTransientStorage(1, 8)
            .Call(TestItem.AddressD, 50000)
            // Return the response
            .ReturnInnerCallResult()

            // Reentrant, TLOAD and return value
            .Op(Instruction.JUMPDEST)
            .LoadDataFromTransientStorage(1)
            .DataOnStackToMemory(0)
            .PushData(32)
            .PushData(0)
            .Op(Instruction.RETURN)
            .Done;

        TestState.CreateAccount(TestItem.AddressD, 1.Ether);
        TestState.InsertCode(TestItem.AddressD, contractCode, Spec);

        // Return the result received from the contract
        byte[] code = Prepare.EvmCode
            .Call(TestItem.AddressD, 50000)
            .ReturnInnerCallResult()
            .Done;

        TestAllTracerWithOutput result = Execute(code);

        Assert.That((int)result.ReturnValue!.ToUInt256(), Is.EqualTo(8));
    }

    /// <summary>
    /// Reentrant calls can manipulate the same transient storage
    /// </summary>
    [Test]
    public void tstore_from_reentrant_call()
    {
        // If caller is self, TLOAD and return value (break recursion)
        // Else, TSTORE and call self, return the response
        byte[] contractCode = Prepare.EvmCode
            // Check if caller is self
            .Op(Instruction.CALLER)
            .PushData(TestItem.AddressD)
            .Op(Instruction.EQ)
            .PushData(78)
            .Op(Instruction.JUMPI)

            // Non-reentrant, call self after TSTORE
            .StoreDataInTransientStorage(1, 8)
            .Call(TestItem.AddressD, 50000)
            // Return the response
            .ReturnInnerCallResult()

            // Reentrant, TLOAD and return value
            .Op(Instruction.JUMPDEST) // PC = 78
            .StoreDataInTransientStorage(1, 9)
            .LoadDataFromTransientStorage(1)
            .DataOnStackToMemory(0)
            .PushData(32)
            .PushData(0)
            .Op(Instruction.RETURN)
            .Done;

        TestState.CreateAccount(TestItem.AddressD, 1.Ether);
        TestState.InsertCode(TestItem.AddressD, contractCode, Spec);

        // Return the result received from the contract
        byte[] code = Prepare.EvmCode
            .Call(TestItem.AddressD, 50000)
            .ReturnInnerCallResult()
            .Done;

        TestAllTracerWithOutput result = Execute(code);

        Assert.That((int)result.ReturnValue!.ToUInt256(), Is.EqualTo(9));
    }

    /// <summary>
    /// Successfully returned calls do not revert transient storage writes
    /// </summary>
    [Test]
    public void tstore_from_reentrant_call_read_by_caller()
    {
        // If caller is self, TLOAD and return value (break recursion)
        // Else, TSTORE and call self, return the response
        byte[] contractCode = Prepare.EvmCode
            // Check if caller is self
            .Op(Instruction.CALLER)
            .PushData(TestItem.AddressD)
            .Op(Instruction.EQ)
            .PushData(77)
            .Op(Instruction.JUMPI)

            // Non-reentrant, call self after TSTORE
            .StoreDataInTransientStorage(1, 8)
            .Call(TestItem.AddressD, 50000)
            // TLOAD and return value (should be 9)
            .LoadDataFromTransientStorage(1)
            .DataOnStackToMemory(0)
            .PushData(32)
            .PushData(0)
            .Op(Instruction.RETURN)

            // Reentrant, TSTORE 9
            .Op(Instruction.JUMPDEST) // PC = 77
            .StoreDataInTransientStorage(1, 9)
            .Done;

        TestState.CreateAccount(TestItem.AddressD, 1.Ether);
        TestState.InsertCode(TestItem.AddressD, contractCode, Spec);

        // Return the result received from the contract
        byte[] code = Prepare.EvmCode
            .Call(TestItem.AddressD, 50000)
            .ReturnInnerCallResult()
            .Done;

        TestAllTracerWithOutput result = Execute(code);

        Assert.That((int)result.ReturnValue!.ToUInt256(), Is.EqualTo(9));
    }

    /// <summary>
    /// Revert undoes the transient storage write from the failed call
    /// </summary>
    [Test]
    public void revert_resets_transient_state()
    {
        // If caller is self, TLOAD and return value (break recursion)
        // Else, TSTORE and call self, return the response
        byte[] contractCode = Prepare.EvmCode
            // Check if caller is self
            .Op(Instruction.CALLER)
            .PushData(TestItem.AddressD)
            .Op(Instruction.EQ)
            .PushData(77)
            .Op(Instruction.JUMPI)

            // Non-reentrant, call self after TSTORE
            .StoreDataInTransientStorage(1, 8)
            .Call(TestItem.AddressD, 50000)
            // TLOAD and return value
            .LoadDataFromTransientStorage(1)
            .DataOnStackToMemory(0)
            .PushData(32)
            .PushData(0)
            .Op(Instruction.RETURN)

            // Reentrant, TSTORE 9 but REVERT
            .Op(Instruction.JUMPDEST) // PC = 77
            .StoreDataInTransientStorage(1, 9)
            .Op(Instruction.REVERT)
            .Done;

        TestState.CreateAccount(TestItem.AddressD, 1.Ether);
        TestState.InsertCode(TestItem.AddressD, contractCode, Spec);

        // Return the result received from the contract
        byte[] code = Prepare.EvmCode
            .Call(TestItem.AddressD, 50000)
            .ReturnInnerCallResult()
            .Done;

        TestAllTracerWithOutput result = Execute(code);

        // Should be original TSTORE value
        Assert.That((int)result.ReturnValue!.ToUInt256(), Is.EqualTo(8));
    }

    /// <summary>
    /// Revert undoes all the transient storage writes to the same key from the failed call
    /// </summary>
    [Test]
    public void revert_resets_all_transient_state()
    {
        // If caller is self, TLOAD and return value (break recursion)
        // Else, TSTORE and call self, return the response
        byte[] contractCode = Prepare.EvmCode
            // Check if caller is self
            .Op(Instruction.CALLER)
            .PushData(TestItem.AddressD)
            .Op(Instruction.EQ)
            .PushData(77)
            .Op(Instruction.JUMPI)

            // Non-reentrant, call self after TSTORE
            .StoreDataInTransientStorage(1, 8)
            .Call(TestItem.AddressD, 50000)
            // TLOAD and return value
            .LoadDataFromTransientStorage(1)
            .DataOnStackToMemory(0)
            .PushData(32)
            .PushData(0)
            .Op(Instruction.RETURN)

            // Reentrant, TSTORE 9 but REVERT
            .Op(Instruction.JUMPDEST) // PC = 77
            .StoreDataInTransientStorage(1, 9)
            .StoreDataInTransientStorage(1, 10)
            .Op(Instruction.REVERT)
            .Done;

        TestState.CreateAccount(TestItem.AddressD, 1.Ether);
        TestState.InsertCode(TestItem.AddressD, contractCode, Spec);

        // Return the result received from the contract
        byte[] code = Prepare.EvmCode
            .Call(TestItem.AddressD, 50000)
            .ReturnInnerCallResult()
            .Done;

        TestAllTracerWithOutput result = Execute(code);

        // Should be original TSTORE value
        Assert.That((int)result.ReturnValue!.ToUInt256(), Is.EqualTo(8));
    }

    /// <summary>
    /// Revert undoes transient storage writes from inner calls that successfully returned
    /// </summary>
    [Test]
    public void revert_resets_transient_state_from_successful_calls()
    {
        // If caller is self, TLOAD and return value (break recursion)
        // Else, TSTORE and call self, return the response
        byte[] contractCode = Prepare.EvmCode
            // Check call depth
            .PushData(0)
            .Op(Instruction.CALLDATALOAD)
            // Store input in mem and reload it to stack
            .DataOnStackToMemory(5)
            .PushData(5)
            .Op(Instruction.MLOAD)

            // See if we're at call depth 1
            .PushData(1)
            .Op(Instruction.EQ)
            .PushData(84)
            .Op(Instruction.JUMPI)

            // See if we're at call depth 2
            .PushData(5)
            .Op(Instruction.MLOAD)
            .PushData(2)
            .Op(Instruction.EQ)
            .PushData(135)
            .Op(Instruction.JUMPI)

            // Call depth = 0, call self after TSTORE 8
            .StoreDataInTransientStorage(1, 8)

                // Recursive call with input
                // Depth++
                .PushData(5)
                .Op(Instruction.MLOAD)
                .PushData(1)
                .Op(Instruction.ADD)

                .CallWithInput(TestItem.AddressD, 50000)

            // TLOAD and return value
            .LoadDataFromTransientStorage(1)
            .DataOnStackToMemory(0)
            .PushData(32)
            .PushData(0)
            .Op(Instruction.RETURN)

            // Call depth 1, TSTORE 9 but REVERT after recursion
            .Op(Instruction.JUMPDEST) // PC = 84
            .StoreDataInTransientStorage(1, 9)

                // Recursive call with input
                // Depth++
                .PushData(5)
                .Op(Instruction.MLOAD)
                .PushData(1)
                .Op(Instruction.ADD)

                .CallWithInput(TestItem.AddressD, 50000)

            .Op(Instruction.REVERT)

            // Call depth 2, TSTORE 10 and complete
            .Op(Instruction.JUMPDEST) // PC = 135
            .StoreDataInTransientStorage(1, 10)
            .Done;

        TestState.CreateAccount(TestItem.AddressD, 1.Ether);
        TestState.InsertCode(TestItem.AddressD, contractCode, Spec);

        // Return the result received from the contract
        byte[] code = Prepare.EvmCode
            .CallWithInput(TestItem.AddressD, 50000, new byte[32])
            .ReturnInnerCallResult()
            .Done;

        TestAllTracerWithOutput result = Execute(code);

        // Should be original TSTORE value
        Assert.That((int)result.ReturnValue!.ToUInt256(), Is.EqualTo(8));
    }

    /// <summary>
    /// Transient storage cannot be manipulated in a static context
    /// </summary>
    [TestCase(Instruction.CALL, 1)]
    [TestCase(Instruction.STATICCALL, 0)]
    public void tstore_in_staticcall(Instruction callType, int expectedResult)
    {
        byte[] contractCode = Prepare.EvmCode
            .StoreDataInTransientStorage(1, 8)
            .PushData(1)
            .DataOnStackToMemory(0)
            .PushData(32)
            .PushData(0)
            .Op(Instruction.RETURN)
            .Done;

        TestState.CreateAccount(TestItem.AddressD, 1.Ether);
        TestState.InsertCode(TestItem.AddressD, contractCode, Spec);

        // Return the result received from the contract (1 if successful)
        byte[] code = Prepare.EvmCode
            .StoreDataInTransientStorage(1, 7)
            .DynamicCallWithInput(callType, TestItem.AddressD, 50000, new byte[32])
            .ReturnInnerCallResult()
            .Done;

        TestAllTracerWithOutput result = Execute(code);

        Assert.That((int)result.ReturnValue!.ToUInt256(), Is.EqualTo(expectedResult));
    }

    /// <summary>
    /// Transient storage cannot be manipulated in a static context when calling self
    /// </summary>
    [TestCase(Instruction.CALL, 9)]
    [TestCase(Instruction.STATICCALL, 8)]
    public void tstore_from_static_reentrant_call(Instruction callType, int expectedResult)
    {
        // If caller is self, TSTORE 9 and break recursion
        // Else, TSTORE 8 and call self, return the result of TLOAD
        byte[] contractCode = Prepare.EvmCode
            // Check if caller is self
            .Op(Instruction.CALLER)
            .PushData(TestItem.AddressD)
            .Op(Instruction.EQ)
            .PushData(callType == Instruction.CALL ? 113 : 111)
            .Op(Instruction.JUMPI)

            // Non-reentrant, call self after TSTORE 8
            .StoreDataInTransientStorage(1, 8)
            .DynamicCallWithInput(callType, TestItem.AddressD, 50000, new byte[32])
            // Return the TLOAD value
            // Should be 8 if call fails, 9 if success
            .LoadDataFromTransientStorage(1)
            .DataOnStackToMemory(0)
            .PushData(32)
            .PushData(0)
            .Op(Instruction.RETURN)

            // Reentrant, TSTORE 9
            .Op(Instruction.JUMPDEST) // PC = 113
            .StoreDataInTransientStorage(1, 9)
            .Done;

        TestState.CreateAccount(TestItem.AddressD, 1.Ether);
        TestState.InsertCode(TestItem.AddressD, contractCode, Spec);

        // Return the result received from the contract
        byte[] code = Prepare.EvmCode
            .Call(TestItem.AddressD, 50000)
            .ReturnInnerCallResult()
            .Done;

        TestAllTracerWithOutput result = Execute(code);

        Assert.That((int)result.ReturnValue!.ToUInt256(), Is.EqualTo(expectedResult));
    }

    /// <summary>
    /// Transient storage cannot be manipulated in a nested static context
    /// </summary>
    [TestCase(Instruction.CALL, 10)]
    [TestCase(Instruction.STATICCALL, 8)]
    public void tstore_from_nonstatic_reentrant_call_with_static_intermediary(Instruction callType, int expectedResult)
    {
        // If caller is self, TLOAD and return value (break recursion)
        // Else, TSTORE and call self, return the response
        byte[] contractCode = Prepare.EvmCode
            // Check call depth
            .PushData(0)
            .Op(Instruction.CALLDATALOAD)
            // Store input in mem and reload it to stack
            .DataOnStackToMemory(5)
            .PushData(5)
            .Op(Instruction.MLOAD)

            // See if we're at call depth 1
            .PushData(1)
            .Op(Instruction.EQ)
            .PushData(callType == Instruction.CALL ? 84 : 82)
            .Op(Instruction.JUMPI)

            // See if we're at call depth 2
            .PushData(5)
            .Op(Instruction.MLOAD)
            .PushData(2)
            .Op(Instruction.EQ)
            .PushData(callType == Instruction.CALL ? 140 : 138)
            .Op(Instruction.JUMPI)

            // Call depth = 0, call self after TSTORE 8
            .StoreDataInTransientStorage(1, 8)

                // Recursive call with input
                // Depth++
                .PushData(5)
                .Op(Instruction.MLOAD)
                .PushData(1)
                .Op(Instruction.ADD)

                .DynamicCallWithInput(callType, TestItem.AddressD, 50000)

            // TLOAD and return value
            .LoadDataFromTransientStorage(1)
            .DataOnStackToMemory(0)
            .PushData(32)
            .PushData(0)
            .Op(Instruction.RETURN)

            // Call depth 1, TSTORE 9 but REVERT after recursion
            .Op(Instruction.JUMPDEST) // PC = 84

                // Recursive call with input
                // Depth++
                .PushData(5)
                .Op(Instruction.MLOAD)
                .PushData(1)
                .Op(Instruction.ADD)
                .CallWithInput(TestItem.AddressD, 50000)

                // TLOAD and return value
                .LoadDataFromTransientStorage(1)
                .DataOnStackToMemory(0)
                .PushData(32)
                .PushData(0)
                .Op(Instruction.RETURN)

            // Call depth 2, TSTORE 10 and complete
            .Op(Instruction.JUMPDEST) // PC = 140
            .StoreDataInTransientStorage(1, 10) // This will fail
            .Done;

        TestState.CreateAccount(TestItem.AddressD, 1.Ether);
        TestState.InsertCode(TestItem.AddressD, contractCode, Spec);

        // Return the result received from the contract
        byte[] code = Prepare.EvmCode
            .CallWithInput(TestItem.AddressD, 50000, new byte[32])
            .ReturnInnerCallResult()
            .Done;

        TestAllTracerWithOutput result = Execute(code);

        // Should be original TSTORE value
        Assert.That((int)result.ReturnValue!.ToUInt256(), Is.EqualTo(expectedResult));
    }

    /// <summary>
    /// Delegatecall manipulates transient storage in the context of the current address
    /// </summary>
    [TestCase(Instruction.CALL, 7)]
    [TestCase(Instruction.DELEGATECALL, 8)]
    public void tstore_in_delegatecall(Instruction callType, int expectedResult)
    {
        byte[] contractCode = Prepare.EvmCode
            .StoreDataInTransientStorage(1, 8)
            .Done;

        TestState.CreateAccount(TestItem.AddressD, 1.Ether);
        TestState.InsertCode(TestItem.AddressD, contractCode, Spec);

        byte[] code = Prepare.EvmCode
            .StoreDataInTransientStorage(1, 7)
            .DynamicCallWithInput(callType, TestItem.AddressD, 50000, new byte[32])
            // TLOAD and return value
            .LoadDataFromTransientStorage(1)
            .DataOnStackToMemory(0)
            .PushData(32)
            .PushData(0)
            .Op(Instruction.RETURN)
            .Done;

        TestAllTracerWithOutput result = Execute(code);

        Assert.That((int)result.ReturnValue!.ToUInt256(), Is.EqualTo(expectedResult));
    }

    /// <summary>
    /// Delegatecall reads transient storage in the context of the current address
    /// </summary>
    [TestCase(Instruction.CALL, 0)]
    [TestCase(Instruction.DELEGATECALL, 7)]
    public void tload_in_delegatecall(Instruction callType, int expectedResult)
    {
        byte[] contractCode = Prepare.EvmCode
            .LoadDataFromTransientStorage(1)
            .DataOnStackToMemory(0)
            .PushData(32)
            .PushData(0)
            .Op(Instruction.RETURN)
            .Done;

        TestState.CreateAccount(TestItem.AddressD, 1.Ether);
        TestState.InsertCode(TestItem.AddressD, contractCode, Spec);

        byte[] code = Prepare.EvmCode
            .StoreDataInTransientStorage(1, 7)
            .DynamicCallWithInput(callType, TestItem.AddressD, 50000, new byte[32])
            // Return response from nested call
            .ReturnInnerCallResult()
            .Done;

        TestAllTracerWithOutput result = Execute(code);

        Assert.That((int)result.ReturnValue!.ToUInt256(), Is.EqualTo(expectedResult));
    }

    /// <summary>
    /// Zeroing out a transient storage slot does not result in gas refund
    /// </summary>
    [Test]
    public void tstore_does_not_result_in_gasrefund()
    {
        byte[] code = Prepare.EvmCode
            .StoreDataInTransientStorage(1, 7)
            .StoreDataInTransientStorage(1, 0)
            .Done;

        TestAllTracerWithOutput receipt = Execute(code);
        Assert.That(receipt.GasSpent, Is.EqualTo(GasCostOf.Transaction + GasCostOf.VeryLow * 4 + GasCostOf.TStore * 2), "gas");
    }

    /// <summary>
    /// Transient storage does not persist beyond a single transaction
    /// </summary>
    [Test]
    public void transient_state_not_persisted_across_txs()
    {
        // Return the result received from the contract
        byte[] code = Prepare.EvmCode
            .LoadDataFromTransientStorage(1)
            // See if we're at call depth 1
            .PushData(1)
            .Op(Instruction.EQ)
            .PushData(24)
            .Op(Instruction.JUMPI)

            // TSTORE 1 and Return 1
            .StoreDataInTransientStorage(1, 1)
            .PushData(1)
            .DataOnStackToMemory(0)
            .PushData(32)
            .PushData(0)
            .Op(Instruction.RETURN)

            // Return 0
            .Op(Instruction.JUMPDEST) // PC = 24
            .PushData(0)
            .DataOnStackToMemory(0)
            .PushData(32)
            .PushData(0)
            .Op(Instruction.RETURN)
            .Done;

        TestAllTracerWithOutput result = Execute(code);
        Assert.That((int)result.ReturnValue!.ToUInt256(), Is.EqualTo(1));

        // If transient state persisted across txs, calling again would return 0
        result = Execute(code);
        Assert.That((int)result.ReturnValue!.ToUInt256(), Is.EqualTo(1));
    }


    /// <summary>
    /// Transient storage can be accessed in a static context when calling self
    /// </summary>
    [TestCase(Instruction.CALL, 8)]
    [TestCase(Instruction.STATICCALL, 8)]
    public void tload_from_static_reentrant_call(Instruction callType, int expectedResult)
    {
        // If caller is self, TLOAD and break recursion
        // Else, TSTORE 8 and call self, return the result of the inner call
        byte[] contractCode = Prepare.EvmCode
            // Check if caller is self
            .Op(Instruction.CALLER)
            .PushData(TestItem.AddressD)
            .Op(Instruction.EQ)
            .PushData(callType == Instruction.CALL ? 114 : 112)
            .Op(Instruction.JUMPI)

            // Non-reentrant, call self after TSTORE 8
            .StoreDataInTransientStorage(1, 8)
            .DynamicCallWithInput(callType, TestItem.AddressD, 50000, new byte[32])
            .ReturnInnerCallResult()

            // Reentrant, TLOAD and return
            .Op(Instruction.JUMPDEST) // PC = 114
            .LoadDataFromTransientStorage(1)
            .DataOnStackToMemory(0)
            .PushData(32)
            .PushData(0)
            .Op(Instruction.RETURN)
            .Done;

        TestState.CreateAccount(TestItem.AddressD, 1.Ether);
        TestState.InsertCode(TestItem.AddressD, contractCode, Spec);

        // Return the result received from the contract
        byte[] code = Prepare.EvmCode
            .Call(TestItem.AddressD, 50000)
            .ReturnInnerCallResult()
            .Done;

        TestAllTracerWithOutput result = Execute(code);

        Assert.That((int)result.ReturnValue!.ToUInt256(), Is.EqualTo(expectedResult));
    }
}
