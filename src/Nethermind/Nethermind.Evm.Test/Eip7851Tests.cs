// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Prestate;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Serialization.Json;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>
/// Tests for EIP-7851: the SETSELFDELEGATE opcode and the 0xef0101 ECDSA-disabled delegation indicator.
/// </summary>
/// <remarks><see cref="VirtualMachineTestsBase.Recipient"/> is the delegated account: each test installs its delegation
/// as the recipient's code, so the transaction runs <see cref="Wallet"/> in the recipient's context.</remarks>
public class Eip7851Tests : VirtualMachineTestsBase
{
    private const byte EcdsaEnabled = 0x00;
    private const byte EcdsaDisabled = 0x01;
    private static readonly Address Wallet = TestItem.AddressC;
    private static readonly Address NewDelegate = TestItem.AddressF;
    private static readonly Address Helper = TestItem.AddressE;
    private static readonly Address Enclosing = new("0x00000000000000000000000000000000000c0de1");
    private static readonly PrivateKey AuthorityKey = TestItem.PrivateKeyE;
    private bool _eip7851Enabled = true;
    private bool _eip8298Enabled;

    protected override ulong BlockNumber => MainnetSpecProvider.ParisBlockNumber;
    protected override ulong Timestamp => MainnetSpecProvider.BogotaBlockTimestamp;
    protected override ISpecProvider SpecProvider => new TestSpecProvider(new OverridableReleaseSpec(Bogota.Instance) { IsEip7851Enabled = _eip7851Enabled, IsEip8298Enabled = _eip8298Enabled });

    // Disable access tracing so cold/warm account access is charged per EIP-2929.
    protected override TestAllTracerWithOutput CreateTracer() => new() { IsTracingAccess = false };

    // NUnit reuses the fixture instance, so a test that disables the EIP must not leak into the next one.
    public override void Setup()
    {
        _eip7851Enabled = true;
        _eip8298Enabled = false;
        base.Setup();
    }

    private static byte[] Delegation(byte form, Address target) => [0xef, 0x01, form, .. target.Bytes];

    private void Deploy(Address address, byte[] code)
    {
        if (!TestState.AccountExists(address)) TestState.CreateAccount(address, 1.Ether);
        TestState.InsertCode(address, code, Spec);
    }

    private void AssertCode(Address address, byte[] expected) =>
        Assert.That(TestState.GetCode(address).ToArray(), Is.EqualTo(expected), "code");

    private static UInt256 Word(TestAllTracerWithOutput result, int index) => new(result.ReturnValue.AsSpan(index * 32, 32), true);

    // The instruction ends the frame like an empty RETURN, so the MSTORE and RETURN after it never run; the write
    // waits for the end of the transaction, so EXTCODEHASH inside it still sees the old indicator.
    [Test]
    public void SetSelfDelegate_EndsTheFrameAndWritesAfterTheTransaction([Values(EcdsaEnabled, EcdsaDisabled)] byte form)
    {
        Deploy(Wallet, Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).PushData(0xaa).MSTORE(0).Return(32, 0).Done);
        byte[] delegation = Delegation(form, Wallet);
        Deploy(Helper, delegation);

        TestAllTracerWithOutput result = Execute(Prepare.EvmCode
            .Call(Helper, 50_000).MSTORE(0)
            .Op(Instruction.RETURNDATASIZE).MSTORE(32)
            .EXTCODEHASH(Helper).MSTORE(64)
            .Return(96, 0).Done);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
            Assert.That(Word(result, 0), Is.EqualTo(UInt256.One), "call result");
            Assert.That(Word(result, 1), Is.EqualTo(UInt256.Zero), "return data size");
            Assert.That(result.ReturnValue.AsSpan(64, 32).ToArray(), Is.EqualTo(Keccak.Compute(delegation).BytesToArray()), "code hash inside the transaction");
            AssertCode(Helper, Delegation(EcdsaDisabled, NewDelegate));
        }
    }

    [Test]
    public void SetSelfDelegate_DelegateCalledFromDelegatedAccount_UpdatesThatAccount()
    {
        // The authority is the execution-context address, so a library the wallet DELEGATECALLs acts for the account.
        Deploy(Helper, Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).Done);
        Deploy(Wallet, Prepare.EvmCode.DelegateCall(Helper, 50_000).STOP().Done);

        TestAllTracerWithOutput result = Execute(Delegation(EcdsaEnabled, Wallet));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
            AssertCode(Recipient, Delegation(EcdsaDisabled, NewDelegate));
            AssertCode(Helper, Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).Done);
        }
    }

    public enum HaltScenario
    {
        /// <summary>Control: the delegated account itself, which succeeds.</summary>
        DelegatedAccount,
        /// <summary>A regular contract running the instruction in its own context.</summary>
        RegularContract,
        /// <summary>The delegated account reached through STATICCALL.</summary>
        StaticContext,
        /// <summary>The delegated account naming the zero delegate, which would restore ECDSA authority.</summary>
        ZeroDelegate,
    }

    // The outer contract returns whether its call succeeded (or the created address); a halt returns 0 and writes nothing.
    [TestCase(HaltScenario.DelegatedAccount, true)]
    [TestCase(HaltScenario.RegularContract, false)]
    [TestCase(HaltScenario.StaticContext, false)]
    [TestCase(HaltScenario.ZeroDelegate, false)]
    public void SetSelfDelegate_HaltsOutsideAWritableDelegation(HaltScenario scenario, bool succeeds)
    {
        byte[] walletCode = Prepare.EvmCode.SETSELFDELEGATE(scenario == HaltScenario.ZeroDelegate ? Address.Zero : NewDelegate).Done;
        byte[] delegation = Delegation(EcdsaEnabled, Wallet);
        Deploy(Wallet, walletCode);
        Deploy(Helper, delegation);
        Prepare outer = scenario switch
        {
            HaltScenario.DelegatedAccount or HaltScenario.ZeroDelegate => Prepare.EvmCode.Call(Helper, 50_000),
            HaltScenario.RegularContract => Prepare.EvmCode.Call(Wallet, 50_000),
            _ => Prepare.EvmCode.StaticCall(Helper, 50_000),
        };

        TestAllTracerWithOutput result = Execute(Activation, 1_000_000UL, outer.MSTORE(0).Return(32, 0).Done);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
            Assert.That(Word(result, 0).IsZero, Is.EqualTo(!succeeds), "call result");
            AssertCode(Helper, succeeds ? Delegation(EcdsaDisabled, NewDelegate) : delegation);
            AssertCode(Wallet, walletCode);
        }
    }

    public enum Creation { Create, Create2, Transaction }

    [Test]
    public void SetSelfDelegate_InInitcode_DepositsTheIndicatorAsTheCreatedCode([Values] Creation creation)
    {
        byte[] initCode = Prepare.EvmCode.PushData(0xaa).PushData(0).Op(Instruction.SSTORE).SETSELFDELEGATE(NewDelegate)
            .PushData(0xbb).PushData(0).Op(Instruction.SSTORE).Done;
        byte[] indicator = Delegation(EcdsaDisabled, NewDelegate);
        Address created;

        if (creation == Creation.Transaction)
        {
            (Block block, Transaction tx) = PrepareInitTx(Activation, 1_000_000, initCode);
            TestAllTracerWithOutput tracer = CreateTracer();
            _processor.Execute(tx, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);
            created = ContractAddress.From(tx.SenderAddress!, 0);
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success), tracer.Error);
        }
        else
        {
            Prepare factory = creation == Creation.Create
                ? Prepare.EvmCode.Create(initCode, UInt256.Zero)
                : Prepare.EvmCode.Create2(initCode, new byte[32], UInt256.Zero);
            TestAllTracerWithOutput result = Execute(Activation, 1_000_000UL, factory
                .Op(Instruction.DUP1).MSTORE(0)
                .Op(Instruction.EXTCODEHASH).MSTORE(32)
                .Return(64, 0).Done);
            created = new Address(result.ReturnValue.AsSpan(12, Address.Size));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
                Assert.That(created, Is.Not.EqualTo(Address.Zero), "created address");
                Assert.That(result.ReturnValue.AsSpan(32, 32).ToArray(), Is.EqualTo(Keccak.Compute(indicator).BytesToArray()), "code hash inside the transaction");
            }
        }

        using (Assert.EnterMultipleScope())
        {
            AssertCode(created, indicator);
            AssertStorage(new StorageCell(created, UInt256.Zero), 0xaa);
        }
    }

    [Test]
    public void SetSelfDelegate_FromALibraryInInitcode_DepositsTheIndicatorUnlessTheInitcodeReturnsCode([Values] Creation creation, [Values] bool returnsCode)
    {
        Deploy(Helper, Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).Done);
        Prepare initCode = Prepare.EvmCode.DelegateCall(Helper, 50_000).MSTORE(0);
        initCode = returnsCode ? initCode.Return(1, 31) : initCode.STOP();
        Address created;

        if (creation == Creation.Transaction)
        {
            (Block block, Transaction tx) = PrepareInitTx(Activation, 1_000_000, initCode.Done);
            TestAllTracerWithOutput tracer = CreateTracer();
            _processor.Execute(tx, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);
            created = ContractAddress.From(tx.SenderAddress!, 0);
            Assert.That(tracer.StatusCode, Is.EqualTo(returnsCode ? StatusCode.Failure : StatusCode.Success), tracer.Error);
            if (returnsCode) Assert.That(tracer.Error, Is.EqualTo(nameof(EvmExceptionType.InvalidCode)));
        }
        else
        {
            Prepare factory = creation == Creation.Create
                ? Prepare.EvmCode.Create(initCode.Done, UInt256.Zero)
                : Prepare.EvmCode.Create2(initCode.Done, new byte[32], UInt256.Zero);
            TestAllTracerWithOutput result = Execute(Activation, 1_000_000UL, factory
                .Op(Instruction.DUP1).MSTORE(0)
                .Op(Instruction.EXTCODEHASH).MSTORE(32)
                .Return(64, 0).Done);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
            Address returned = new(result.ReturnValue.AsSpan(12, Address.Size));
            Assert.That(returned, returnsCode ? Is.EqualTo(Address.Zero) : Is.Not.EqualTo(Address.Zero), "created address");
            if (!returnsCode)
                Assert.That(result.ReturnValue.AsSpan(32, 32).ToArray(), Is.EqualTo(Keccak.Compute(Delegation(EcdsaDisabled, NewDelegate)).BytesToArray()), "code hash inside the transaction");
            created = creation == Creation.Create
                ? ContractAddress.From(Recipient, 0)
                : ContractAddress.From(Recipient, new byte[32], initCode.Done);
        }

        AssertCode(created, returnsCode ? [] : Delegation(EcdsaDisabled, NewDelegate));
    }

    [Test]
    public void SetSelfDelegate_FromLibrariesInInitcode_DepositsTheLastIndicatorNotReverted([Values] bool lastReverts)
    {
        Address first = TestItem.AddressD;
        Address reverting = new("0x00000000000000000000000000000000000c0de2");
        Deploy(Helper, Prepare.EvmCode.SETSELFDELEGATE(first).Done);
        Deploy(Wallet, Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).Done);
        Deploy(reverting, Prepare.EvmCode.DelegateCall(Wallet, 50_000).Op(Instruction.POP).Revert(0, 0).Done);
        byte[] initCode = Prepare.EvmCode
            .DelegateCall(Helper, 50_000).Op(Instruction.POP)
            .DelegateCall(lastReverts ? reverting : Wallet, 100_000).Op(Instruction.POP)
            .STOP().Done;

        TestAllTracerWithOutput result = Execute(Activation, 1_000_000UL, Prepare.EvmCode
            .Create(initCode, UInt256.Zero)
            .Op(Instruction.DUP1).MSTORE(0)
            .Op(Instruction.EXTCODEHASH).MSTORE(32)
            .Return(64, 0).Done);
        Address created = new(result.ReturnValue.AsSpan(12, Address.Size));
        byte[] indicator = Delegation(EcdsaDisabled, lastReverts ? first : NewDelegate);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
            Assert.That(created, Is.Not.EqualTo(Address.Zero), "created address");
            Assert.That(result.ReturnValue.AsSpan(32, 32).ToArray(), Is.EqualTo(Keccak.Compute(indicator).BytesToArray()), "code hash inside the transaction");
            AssertCode(created, indicator);
        }
    }

    [Test]
    public void SetSelfDelegate_InAContractCreatedEarlierInTheTransaction_Halts([Values] bool fromALibrary)
    {
        Deploy(Helper, Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).Done);
        byte[] runtime = fromALibrary
            ? Prepare.EvmCode.DelegateCall(Helper, 50_000).MSTORE(0).Return(32, 0).Done
            : Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).Done;
        byte[] initCode = Prepare.EvmCode.ForInitOf(runtime).Done;
        byte[] salt = new byte[32];
        Address created = ContractAddress.From(Recipient, salt, initCode);

        Prepare caller = Prepare.EvmCode
            .Create2(initCode, salt, UInt256.Zero).POP()
            .Call(created, 200_000).MSTORE(0);
        if (fromALibrary) caller = caller.PushData(32).PushData(0).PushData(32).Op(Instruction.RETURNDATACOPY);

        TestAllTracerWithOutput result = Execute(Activation, 1_000_000UL, caller.Return(64, 0).Done);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
            Assert.That(Word(result, 0), Is.EqualTo(fromALibrary ? UInt256.One : UInt256.Zero), "call result");
            if (fromALibrary)
                Assert.That(Word(result, 1), Is.EqualTo(UInt256.Zero), "library call result");
            AssertCode(created, runtime);
        }
    }

    [Test]
    public void SetSelfDelegate_InAccountCreatedAndSelfDestructedInTheTransaction_DoesNotKeepTheAccount([Values] bool selfDestructs)
    {
        Deploy(Helper, Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).Done);
        Prepare walletCode = Prepare.EvmCode.DelegateCall(Helper, 50_000).POP();
        Deploy(Wallet, selfDestructs ? walletCode.PushData(Recipient).Op(Instruction.SELFDESTRUCT).Done : walletCode.STOP().Done);
        byte[] initCode = Prepare.EvmCode.SETSELFDELEGATE(Wallet).Done;
        byte[] salt = new byte[32];
        Address created = ContractAddress.From(Recipient, salt, initCode);

        TestAllTracerWithOutput result = Execute(Activation, 1_000_000UL, Prepare.EvmCode
            .Create2(initCode, salt, UInt256.Zero).POP()
            .Call(created, 200_000).POP()
            .STOP().Done);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
            Assert.That(TestState.AccountExists(created), Is.EqualTo(!selfDestructs), "account exists");
            AssertCode(created, selfDestructs ? [] : Delegation(EcdsaDisabled, NewDelegate));
        }
    }

    private static void AssertDepositGas(ParityTraceResult result, IReleaseSpec spec)
    {
        CodeDepositHandler.CalculateCost(spec, result.Code!.Length, out ulong executionCost, out long stateCost);
        Assert.That((result.GasUsed, result.StateGasUsed),
            Is.EqualTo((Eip7851Constants.SetSelfDelegateAccessGas + GasCostOf.VeryLow + executionCost, (long?)stateCost)), "gas and state gas used");
    }

    [Test]
    public void SetSelfDelegate_InInitcode_TracesTheDepositedIndicatorAndItsGas()
    {
        byte[] initCode = Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).Done;
        (Block block, Transaction tx) = PrepareInitTx(Activation, 1_000_000, initCode);
        IReleaseSpec spec = SpecProvider.GetSpec(block.Header);
        ParityLikeTxTracer parityTracer = new(block, tx, ParityTraceTypes.Trace);
        TestAllTracerWithOutput receiptTracer = CreateTracer();

        _processor.Execute(tx, new BlockExecutionContext(block.Header, spec), new CompositeTxTracer(parityTracer, receiptTracer));

        ParityTraceAction creation = parityTracer.BuildResult().Action!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(receiptTracer.StatusCode, Is.EqualTo(StatusCode.Success), receiptTracer.Error);
            Assert.That(creation.Error, Is.Null, "error");
            Assert.That(creation.Result!.Code, Is.EqualTo(Delegation(EcdsaDisabled, NewDelegate)), "created code");
            Assert.That(receiptTracer.ReturnValue, Is.EqualTo(Delegation(EcdsaDisabled, NewDelegate)), "receipt return value");
            AssertDepositGas(creation.Result, spec);
        }
    }

    [Test]
    public void SetSelfDelegate_InNestedInitcode_TracesTheDepositedIndicator([Values] bool create2)
    {
        Deploy(Helper, Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).Done);
        byte[] initCode = Prepare.EvmCode.DelegateCall(Helper, 50_000).Op(Instruction.POP).Return(0, 0).Done;
        Prepare factory = create2 ? Prepare.EvmCode.Create2(initCode, new byte[32], UInt256.Zero)
            : Prepare.EvmCode.Create(initCode, UInt256.Zero);
        (Block block, Transaction tx) = PrepareTx(Activation, 1_000_000, factory.STOP().Done);
        IReleaseSpec spec = SpecProvider.GetSpec(block.Header);
        using GethLikeBlockJavaScriptTracer tracer = new(TestState, spec, new GethTraceOptions
        {
            Tracer = """
                {enter:function(){},exit:function(frame){this.output=toHex(frame.getOutput());},
                 fault:function(){},result:function(){return this.output;}}
                """
        });
        tracer.StartNewBlockTrace(block);
        using (ITxTracer transactionTracer = ((IBlockTracer)tracer).StartNewTxTrace(tx))
        {
            _processor.Execute(tx, new BlockExecutionContext(block.Header, spec), transactionTracer);
            tracer.EndTxTrace();
        }
        tracer.EndBlockTrace();

        using GethLikeTxTrace trace = tracer.BuildResult().Single();
        JsonElement output = JsonSerializer.SerializeToElement(trace.CustomTracerResult, EthereumJsonSerializer.JsonOptions);
        Assert.That(output.GetString(), Is.EqualTo(Delegation(EcdsaDisabled, NewDelegate).ToHexString(true)));
    }

    [Test]
    public void SetSelfDelegate_FromALibraryInInitcodeThatReturnsCode_TracesTheFailedDeposit()
    {
        Deploy(Helper, Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).Done);
        byte[] initCode = Prepare.EvmCode.DelegateCall(Helper, 50_000).MSTORE(0).Return(1, 31).Done;
        (Block block, Transaction tx) = PrepareInitTx(Activation, 1_000_000, initCode);
        ParityLikeTxTracer parityTracer = new(block, tx, ParityTraceTypes.Trace);

        _processor.Execute(tx, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), parityTracer);

        ParityTraceAction creation = parityTracer.BuildResult().Action!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(creation.Error, Is.Not.Null, "error");
            Assert.That(creation.Result, Is.Null, "result");
        }
    }

    [Test]
    public void SetSelfDelegate_InInitcodeOfACreationTransactionWithEip8298_ChargesTheDepositAndTracesTheIndicator()
    {
        _eip8298Enabled = true;
        byte[] indicator = Delegation(EcdsaDisabled, NewDelegate);
        (Block baselineBlock, Transaction baselineTx) = PrepareInitTx(Activation, 1_000_000, Prepare.EvmCode.PushData(NewDelegate).STOP().Done);
        TestAllTracerWithOutput baseline = CreateTracer();
        _processor.Execute(baselineTx, new BlockExecutionContext(baselineBlock.Header, SpecProvider.GetSpec(baselineBlock.Header)), baseline);
        Setup();
        _eip8298Enabled = true;

        (Block block, Transaction tx) = PrepareInitTx(Activation, 1_000_000, Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).Done);
        IReleaseSpec spec = SpecProvider.GetSpec(block.Header);
        ParityLikeTxTracer parityTracer = new(block, tx, ParityTraceTypes.Trace);
        TestAllTracerWithOutput receiptTracer = CreateTracer();

        _processor.Execute(tx, new BlockExecutionContext(block.Header, spec), new CompositeTxTracer(parityTracer, receiptTracer));

        ParityTraceAction creation = parityTracer.BuildResult().Action!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(baseline.StatusCode, Is.EqualTo(StatusCode.Success), baseline.Error);
            Assert.That(receiptTracer.StatusCode, Is.EqualTo(StatusCode.Success), receiptTracer.Error);
            Assert.That(receiptTracer.GasSpent - baseline.GasSpent,
                Is.EqualTo(Eip7851Constants.SetSelfDelegateAccessGas + CodeDepositHandler.CalculateCost(spec, indicator.Length) + GasCostOf.TxDataNonZeroEip2028 - GasCostOf.TxDataZero), "gas spent");
            AssertCode(ContractAddress.From(tx.SenderAddress!, 0), indicator);
            Assert.That(creation.Error, Is.Null, "error");
            Assert.That(creation.Result!.Code, Is.EqualTo(indicator), "created code");
            AssertDepositGas(creation.Result, spec);
        }
    }

    [Test]
    public void SetSelfDelegate_FromALibraryInInitcodeThatReturnsCodeWithEip8298_FailsTheCreationTransaction()
    {
        _eip8298Enabled = true;
        Deploy(Helper, Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).Done);
        byte[] initCode = Prepare.EvmCode.DelegateCall(Helper, 50_000).MSTORE(0).Return(1, 31).Done;
        (Block block, Transaction tx) = PrepareInitTx(Activation, 1_000_000, initCode);
        ParityLikeTxTracer parityTracer = new(block, tx, ParityTraceTypes.Trace);
        TestAllTracerWithOutput receiptTracer = CreateTracer();

        _processor.Execute(tx, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), new CompositeTxTracer(parityTracer, receiptTracer));

        ParityTraceAction creation = parityTracer.BuildResult().Action!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(receiptTracer.StatusCode, Is.EqualTo(StatusCode.Failure), receiptTracer.Error);
            Assert.That(receiptTracer.Error, Is.EqualTo(nameof(EvmExceptionType.InvalidCode)), "receipt error");
            AssertCode(ContractAddress.From(tx.SenderAddress!, 0), []);
            Assert.That(creation.Error, Is.Not.Null, "error");
            Assert.That(creation.Result, Is.Null, "result");
        }
    }

    [Test]
    public void SetSelfDelegate_InInitcode_ChargesTheDepositInPlaceOfTheWrite()
    {
        TestAllTracerWithOutput baseline = Execute(Activation, 1_000_000UL, Prepare.EvmCode
            .Create(Prepare.EvmCode.PushData(NewDelegate).STOP().Done, UInt256.Zero).Done);
        TestAllTracerWithOutput result = Execute(Activation, 1_000_000UL, Prepare.EvmCode
            .Create(Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).Done, UInt256.Zero).Done);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(baseline.StatusCode, Is.EqualTo(StatusCode.Success), baseline.Error);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
            Assert.That(result.GasSpent - baseline.GasSpent,
                Is.EqualTo(Eip7851Constants.SetSelfDelegateAccessGas + CodeDepositHandler.CalculateCost(Spec, Delegation(EcdsaDisabled, NewDelegate).Length)));
        }
    }

    // Only the low 160 bits of the stack word name the delegate: dirty high bytes neither change it nor make a zero
    // delegate non-zero.
    [TestCase(false, TestName = "SetSelfDelegate_DirtyHighBytes_NameTheLowAddress")]
    [TestCase(true, TestName = "SetSelfDelegate_DirtyHighBytesOverZero_Halt")]
    public void SetSelfDelegate_IgnoresTheHighBytesOfTheWord(bool zeroDelegate)
    {
        byte[] delegation = Delegation(EcdsaEnabled, Wallet);
        Deploy(Wallet, Prepare.EvmCode.PushData(0).Op(Instruction.CALLDATALOAD).Op(Instruction.SETSELFDELEGATE).Done);
        Deploy(Helper, delegation);
        byte[] word = [.. Enumerable.Repeat((byte)0xff, 32 - Address.Size), .. (zeroDelegate ? Address.Zero : NewDelegate).Bytes];

        TestAllTracerWithOutput result = Execute(Prepare.EvmCode.CallWithInput(Helper, 50_000, word).MSTORE(0).Return(32, 0).Done);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
            Assert.That(Word(result, 0).IsZero, Is.EqualTo(zeroDelegate), "call result");
            AssertCode(Helper, zeroDelegate ? delegation : Delegation(EcdsaDisabled, NewDelegate));
        }
    }

    [TestCase(Address.Size - 1)]
    [TestCase(Address.Size + 1)]
    public void CreateEcdsaDisabledDelegation_RejectsADelegateThatIsNotAnAddress(int length) =>
        Assert.Throws<ArgumentException>(() => Eip7851Constants.CreateEcdsaDisabledDelegation(new byte[length]));

    [TestCase(false, TestName = "SetSelfDelegate_EnclosingFrameReverts_RevertsTheWrite")]
    [TestCase(true, TestName = "SetSelfDelegate_TopLevelFrameReverts_RevertsTheWrite")]
    public void SetSelfDelegate_RevertedEnclosingFrame_RevertsTheWrite(bool topLevelReverts)
    {
        byte[] delegation = Delegation(EcdsaEnabled, Wallet);
        Deploy(Wallet, Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).Done);
        Deploy(Helper, delegation);
        Deploy(Enclosing, Prepare.EvmCode.Call(Helper, 50_000).POP().REVERT(0, 0).Done);

        TestAllTracerWithOutput result = Execute(topLevelReverts
            ? Prepare.EvmCode.Call(Helper, 50_000).POP().REVERT(0, 0).Done
            : Prepare.EvmCode.Call(Enclosing, 80_000).POP().STOP().Done);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(topLevelReverts ? StatusCode.Failure : StatusCode.Success), result.Error);
            AssertCode(Helper, delegation);
        }
    }

    // A frame entered after the account recorded one indicator records another and reverts, which restores the
    // earlier recording rather than dropping the account's pending indicator.
    [Test]
    public void SetSelfDelegate_RevertedLaterRecording_RestoresTheEarlierOne()
    {
        Address first = TestItem.AddressD;
        Deploy(Wallet, Prepare.EvmCode.PushData(0).Op(Instruction.CALLDATALOAD).Op(Instruction.SETSELFDELEGATE).Done);
        Deploy(Helper, Delegation(EcdsaEnabled, Wallet));
        Deploy(Enclosing, Prepare.EvmCode.CallWithInput(Helper, 50_000, Word(NewDelegate)).POP().REVERT(0, 0).Done);

        TestAllTracerWithOutput result = Execute(Prepare.EvmCode
            .CallWithInput(Helper, 50_000, Word(first)).POP()
            .Call(Enclosing, 100_000).POP()
            .STOP().Done);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
            AssertCode(Helper, Delegation(EcdsaDisabled, first));
        }

        static byte[] Word(Address address) => [.. new byte[32 - Address.Size], .. address.Bytes];
    }

    // The second re-entrant call still runs the old delegate, which again ends with SETSELFDELEGATE and returns nothing,
    // where the new delegate would return a word. Recording the pending indicator again charges no write.
    [Test]
    public void SetSelfDelegate_FromReentrantCall_LaterCallsInTheTransactionRunTheOldDelegate()
    {
        Deploy(NewDelegate, Prepare.EvmCode.PushData(0xbb).MSTORE(0).Return(32, 0).Done);
        byte[] body = Prepare.EvmCode
            .CallWithInput(Recipient, 50_000, [1]).POP()
            .Op(Instruction.GAS)
            .CallWithInput(Recipient, 50_000, [1]).POP()
            .Op(Instruction.GAS).Op(Instruction.SWAP1).Op(Instruction.SUB).MSTORE(64)
            .Op(Instruction.RETURNDATASIZE).MSTORE(0)
            .EXTCODEHASH(Recipient).MSTORE(32)
            .Return(96, 0).Done;
        const int headLength = 4;
        byte[] head = Prepare.EvmCode.CALLDATASIZE().PushData((byte)(headLength + body.Length)).Op(Instruction.JUMPI).Done;
        Assert.That(head.Length, Is.EqualTo(headLength));
        byte[] walletCode = [.. head, .. body, (byte)Instruction.JUMPDEST, .. Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).Done];
        Deploy(Wallet, walletCode);
        byte[] delegation = Delegation(EcdsaEnabled, Wallet);

        TestAllTracerWithOutput result = Execute(Activation, 1_000_000UL, delegation);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
            Assert.That(Word(result, 0), Is.EqualTo(UInt256.Zero), "later call ran the old delegate");
            Assert.That(result.ReturnValue.AsSpan(32, 32).ToArray(), Is.EqualTo(Keccak.Compute(delegation).BytesToArray()), "code hash inside the transaction");
            Assert.That(Word(result, 2), Is.LessThan((UInt256)Eip7851Constants.SetSelfDelegateWriteGas), "second call charged no write");
            AssertCode(Recipient, Delegation(EcdsaDisabled, NewDelegate));
        }
    }

    // SETSELFDELEGATE_WRITE_GAS only when the indicator changes the account's code: an ECDSA-disabled account naming
    // its current delegate pays only SETSELFDELEGATE_ACCESS_GAS.
    [TestCase(EcdsaEnabled, Eip7851Constants.SetSelfDelegateAccessGas + Eip7851Constants.SetSelfDelegateWriteGas)]
    [TestCase(EcdsaDisabled, Eip7851Constants.SetSelfDelegateAccessGas)]
    public void SetSelfDelegate_ChargesTheWriteOnlyWhenTheIndicatorChanges(byte form, ulong expectedGas)
    {
        // Same pushes either way; the baseline's STOP costs nothing where the instruction costs its charge.
        Deploy(Helper, Prepare.EvmCode.PushData(NewDelegate).STOP().Done);
        Deploy(NewDelegate, Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).Done);

        TestAllTracerWithOutput baseline = Execute(Delegation(form, Helper));
        TestAllTracerWithOutput result = Execute(Delegation(form, NewDelegate));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(baseline.StatusCode, Is.EqualTo(StatusCode.Success), baseline.Error);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
            Assert.That(result.GasSpent - baseline.GasSpent, Is.EqualTo(expectedGas));
        }
    }

    [Test]
    public void EcdsaDisabledDelegation_IsFollowedOnlyUnderEip7851([Values] bool enabled)
    {
        _eip7851Enabled = enabled;
        Deploy(Wallet, Prepare.EvmCode.PushData(0xaa).MSTORE(0).Return(32, 0).Done);

        TestAllTracerWithOutput result = Execute(Delegation(EcdsaDisabled, Wallet));

        // Without EIP-7851 the account holds ordinary code whose first byte, 0xEF, is undefined.
        Assert.That(result.StatusCode, Is.EqualTo(enabled ? StatusCode.Success : StatusCode.Failure), result.Error);
        if (enabled) Assert.That(Word(result, 0), Is.EqualTo((UInt256)0xaa));
    }

    [TestCase(EcdsaEnabled, true, true)]
    [TestCase(EcdsaDisabled, true, true)]
    [TestCase(EcdsaEnabled, false, false)]
    [TestCase(EcdsaDisabled, false, false)]
    public void TryGetDelegatedAddress_AcceptsEcdsaDisabledFormOnlyUnderEip7851(byte form, bool enabled, bool accepted)
    {
        IReleaseSpec spec = new OverridableReleaseSpec(Bogota.Instance) { IsEip7851Enabled = enabled };

        bool parsed = ICodeInfoRepository.TryGetDelegatedAddress(Delegation(form, Wallet), spec, out Address? delegated);

        Assert.That(parsed ? delegated : null, Is.EqualTo(form == EcdsaEnabled || accepted ? Wallet : null));
    }

    [Test]
    public void Opcode_WhenDisabled_Fails()
    {
        _eip7851Enabled = false;
        byte[] delegation = Delegation(EcdsaEnabled, Wallet);
        Deploy(Wallet, Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).Done);

        TestAllTracerWithOutput result = Execute(delegation);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Failure));
            AssertCode(Recipient, delegation);
        }
    }

    // An EIP-7851 authority may not sign an EIP-7702 authorization; without EIP-7851 its code is regular code, which
    // EIP-7702 refuses as well.
    [Test]
    public void Authorization_FromEcdsaDisabledAuthority_IsSkipped([Values(EcdsaEnabled, EcdsaDisabled)] byte form, [Values] bool enabled)
    {
        _eip7851Enabled = enabled;
        byte[] delegation = Delegation(form, Wallet);
        Deploy(AuthorityKey.Address, delegation);
        AuthorizationTuple authorization = new EthereumEcdsa(SpecProvider.ChainId).Sign(AuthorityKey, SpecProvider.ChainId, NewDelegate, TestState.GetNonce(AuthorityKey.Address));
        Transaction tx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .To(TestItem.AddressB)
            .WithAuthorizationCode([authorization])
            .WithMaxFeePerGas(1.GWei)
            .WithMaxPriorityFeePerGas(1.GWei)
            .WithGasLimit(200_000)
            .WithNonce(TestState.GetNonce(Sender))
            .SignedAndResolved(new EthereumEcdsa(SpecProvider.ChainId), TestItem.PrivateKeyA)
            .TestObject;

        TestAllTracerWithOutput result = Execute(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
            AssertCode(AuthorityKey.Address, form == EcdsaEnabled ? Delegation(EcdsaEnabled, NewDelegate) : delegation);
        }
    }

    // EIP-7851 invalidates an ECDSA-authenticated transaction from an ECDSA-disabled sender; without it, EIP-3607 already
    // refuses the sender, whose code is then regular code.
    [Test]
    public void Transaction_FromEcdsaDisabledSender_IsInvalid([Values(EcdsaEnabled, EcdsaDisabled)] byte form, [Values] bool enabled)
    {
        _eip7851Enabled = enabled;
        Deploy(AuthorityKey.Address, Delegation(form, Wallet));
        TestState.AddToBalance(AuthorityKey.Address, 1.Ether, Spec);
        (Block block, _) = PrepareTx(Activation, 100_000);
        Transaction tx = Build.A.Transaction
            .To(TestItem.AddressB)
            .WithGasLimit(100_000)
            .WithNonce(TestState.GetNonce(AuthorityKey.Address))
            .SignedAndResolved(new EthereumEcdsa(SpecProvider.ChainId), AuthorityKey)
            .TestObject;

        TransactionResult result = _processor.Execute(tx, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), NullTxTracer.Instance);

        Assert.That(result.Error, Is.EqualTo(form == EcdsaEnabled ? TransactionResult.ErrorType.None : TransactionResult.ErrorType.SenderHasDeployedCode));
    }

    [Test]
    public void BlockAccessList_RecordsTheWrittenDelegation([Values] bool parallel)
    {
        Deploy(Wallet, Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).Done);
        (Block block, Transaction tx) = PrepareTx(Activation, 1_000_000, Delegation(EcdsaEnabled, Wallet));

        BlockAccessListAtIndex accessList = ExecuteRecordingBlockAccessList(block, tx, parallel);

        Assert.That(accessList.GetAccountChanges(Recipient)?.CodeChange, Is.EqualTo(new CodeChange(accessList.Index, Delegation(EcdsaDisabled, NewDelegate))));
    }

    [Test]
    public void PrestateTracer_FollowsEcdsaDisabledDelegationAndReportsTheWrittenOne([Values] bool diffMode)
    {
        Deploy(Wallet, Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).Done);
        (Block block, Transaction tx) = PrepareTx(Activation, 1_000_000, Delegation(EcdsaDisabled, Wallet));
        IReleaseSpec spec = SpecProvider.GetSpec(block.Header);
        GethTraceOptions options = GethTraceOptions.Default with
        {
            Tracer = NativePrestateTracer.PrestateTracer,
            TracerConfig = JsonSerializer.Deserialize<JsonElement>(diffMode ? """{"diffMode":true}""" : "{}")
        };
        GethLikeNativeTxTracer tracer = GethLikeNativeTracerFactory.CreateTracer(options, block, tx, TestState, spec);

        _processor.Execute(tx, new BlockExecutionContext(block.Header, spec), tracer);

        using GethLikeTxTrace trace = tracer.BuildResult();
        if (diffMode)
        {
            Dictionary<AddressAsKey, NativePrestateTracerAccount> post = ((NativePrestateTracerDiffMode)trace.CustomTracerResult!.Value).post!;
            Assert.That(post[Recipient].Code.ToArray(), Is.EqualTo(Delegation(EcdsaDisabled, NewDelegate)), "written delegation in post state");
            return;
        }

        Dictionary<AddressAsKey, NativePrestateTracerAccount> prestate = (Dictionary<AddressAsKey, NativePrestateTracerAccount>)trace.CustomTracerResult!.Value;
        Assert.That(prestate.ContainsKey(Wallet), Is.True, "delegate of the ECDSA-disabled account in prestate");
    }
}
