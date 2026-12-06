// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Text.Json;
using Autofac;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Call;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Prestate;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>
/// Tests for EIP-8298: SETCODEFROM code reuse instruction.
/// </summary>
public class Eip8298Tests : VirtualMachineTestsBase
{
    private static readonly Address Source = TestItem.AddressC;
    private static readonly byte[] SourceCode = Prepare.EvmCode.PushData(1).PushData(2).Op(Instruction.ADD).STOP().Done;
    private static readonly Hash256 SourceCodeHash = Keccak.Compute(SourceCode);
    private bool _eip8298Enabled = true;

    protected override ulong BlockNumber => MainnetSpecProvider.ParisBlockNumber;
    protected override ulong Timestamp => MainnetSpecProvider.BogotaBlockTimestamp;
    protected override ISpecProvider SpecProvider => new TestSpecProvider(new OverridableReleaseSpec(Bogota.Instance) { IsEip8298Enabled = _eip8298Enabled });

    // Disable access tracing so cold/warm account access is charged per EIP-2929
    // (the default tracer pre-warms accesses, masking the cold cost in gas assertions).
    protected override TestAllTracerWithOutput CreateTracer() => new() { IsTracingAccess = false };

    // NUnit reuses the fixture instance, so a test that disables the EIP must not leak into the next one.
    public override void Setup()
    {
        _eip8298Enabled = true;
        base.Setup();
    }

    private void DeploySource(byte[]? code = null)
    {
        TestState.CreateAccount(Source, 1.Ether);
        TestState.InsertCode(Source, code ?? SourceCode, Spec);
    }

    [Test]
    public void ValidSource_AdoptsCodeHash_AndPushesOne()
    {
        DeploySource();
        byte[] code = Prepare.EvmCode.SETCODEFROM(Source).MSTORE(0).Return(32, 0).Done;

        TestAllTracerWithOutput result = Execute(code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(new UInt256(result.ReturnValue, true), Is.EqualTo(UInt256.One));
            // Running frame keeps its loaded code, but the stored code hash now matches the source.
            AssertCodeHash(Recipient, Keccak.Compute(SourceCode));
        }
    }

    private static object[] InvalidSourceCases =
    {
        new object[] { "empty", null!, false },
        new object[] { "eip7702-delegation", Bytes.Concat(Eip7702Constants.DelegationHeader, TestItem.AddressF.Bytes), true },
        new object[] { "eip3541-ef", new byte[] { 0xef, 0x00 }, true },
    };

    [TestCaseSource(nameof(InvalidSourceCases))]
    public void InvalidSource_PushesZero_AndLeavesCodeUnchanged(string name, byte[]? sourceCode, bool deploy)
    {
        if (deploy) DeploySource(sourceCode);
        byte[] code = Prepare.EvmCode.SETCODEFROM(Source).MSTORE(0).Return(32, 0).Done;

        TestAllTracerWithOutput result = Execute(code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), name);
            Assert.That(new UInt256(result.ReturnValue, true), Is.EqualTo(UInt256.Zero), name);
            AssertCodeHash(Recipient, Keccak.Compute(code));
        }
    }

    [Test]
    public void PrecompileSource_PushesZero()
    {
        byte[] code = Prepare.EvmCode.SETCODEFROM(Sha256Precompile.Address).MSTORE(0).Return(32, 0).Done;

        TestAllTracerWithOutput result = Execute(code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(new UInt256(result.ReturnValue, true), Is.EqualTo(UInt256.Zero));
        }
    }

    // Validity is decided by the precompile address's state, not by it being a precompile.
    [TestCase(false, 1)]
    [TestCase(true, 0)]
    public void PrecompileSourceWithCodeInState_ValidatedByThatCode(bool efPrefixed, int expected)
    {
        byte[] precompileCode = efPrefixed ? [0xef, .. SourceCode] : SourceCode;
        TestState.CreateAccount(Sha256Precompile.Address, 1.Ether);
        TestState.InsertCode(Sha256Precompile.Address, precompileCode, Spec);
        byte[] code = Prepare.EvmCode.SETCODEFROM(Sha256Precompile.Address).MSTORE(0).Return(32, 0).Done;

        TestAllTracerWithOutput result = Execute(code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(new UInt256(result.ReturnValue, true), Is.EqualTo((UInt256)expected));
            AssertCodeHash(Recipient, Keccak.Compute(expected == 1 ? precompileCode : code));
        }
    }

    [Test]
    public void RevertAfterSetCodeFrom_RestoresCodeHash()
    {
        DeploySource();
        Address child = TestItem.AddressE;
        byte[] childCode = Prepare.EvmCode.SETCODEFROM(Source).POP().Revert(0, 0).Done;
        TestState.CreateAccount(child, 1.Ether);
        TestState.InsertCode(child, childCode, Spec);

        TestAllTracerWithOutput result = Execute(Prepare.EvmCode.Call(child, 100_000).MSTORE(0).Return(32, 0).Done);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(new UInt256(result.ReturnValue, true), Is.EqualTo(UInt256.Zero), "child call reverted");
            AssertCodeHash(child, Keccak.Compute(childCode));
        }
    }

    [Test]
    public void DelegateCallIntoOtherCode_ExceptionalHalt()
    {
        DeploySource();
        Address library = TestItem.AddressE;
        byte[] libraryCode = Prepare.EvmCode.SETCODEFROM(Source).STOP().Done;
        TestState.CreateAccount(library, 1.Ether);
        TestState.InsertCode(library, libraryCode, Spec);
        byte[] code = Prepare.EvmCode.DelegateCall(library, 100_000).MSTORE(0).Return(32, 0).Done;

        TestAllTracerWithOutput result = Execute(code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(new UInt256(result.ReturnValue, true), Is.EqualTo(UInt256.Zero), "delegatecall success");
            AssertCodeHash(Recipient, Keccak.Compute(code));
            AssertCodeHash(library, Keccak.Compute(libraryCode));
        }
    }

    [Test]
    public void DelegateCallIntoIdenticalCode_AdoptsForExecutingAccount()
    {
        DeploySource();
        Address twin = TestItem.AddressE;
        byte[] code = SecondRunAdopts(twin);
        TestState.CreateAccount(twin, 1.Ether);
        TestState.InsertCode(twin, code, Spec);

        TestAllTracerWithOutput result = Execute(Activation, 1_000_000, code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            AssertStorage(0, UInt256.One);
            AssertCodeHash(Recipient, SourceCodeHash);
            AssertCodeHash(twin, Keccak.Compute(code));
        }
    }

    [Test]
    public void PendingCodeHash_WrittenWhenTopLevelFrameEnds()
    {
        DeploySource(Prepare.EvmCode.PushData(42).MSTORE(0).Return(32, 0).Done);
        byte[] code = Prepare.EvmCode.SETCODEFROM(Source).POP()
            .ADDRESS().Op(Instruction.EXTCODEHASH).PushData(1).Op(Instruction.SSTORE)
            .Call(Recipient, 100_000).PushData(2).Op(Instruction.SSTORE)
            .STOP().Done;

        TestAllTracerWithOutput result = Execute(Activation, 1_000_000, code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            AssertStorage(1, new UInt256(Keccak.Compute(code).Bytes, true));
            AssertCodeHash(Recipient, Keccak.Compute(Prepare.EvmCode.PushData(42).MSTORE(0).Return(32, 0).Done));
        }
    }

    [Test]
    public void PendingCodeHash_ReplacedByOwnCodeHash_WritesNothing()
    {
        DeploySource();
        byte[] code = Prepare.EvmCode.SETCODEFROM(Source).POP()
            .GAS().SETCODEFROM(Recipient).POP().GAS().SWAPx(1).SUB().MSTORE(0).Return(32, 0).Done;

        TestAllTracerWithOutput result = Execute(code);

        const ulong measurementOverhead = GasCostOf.VeryLow + GasCostOf.Base + GasCostOf.Base;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(new UInt256(result.ReturnValue, true), Is.EqualTo((UInt256)(9300UL + measurementOverhead)), "write charged against the pending hash");
            AssertCodeHash(Recipient, Keccak.Compute(code));
        }
    }

    [Test]
    public void PendingCodeHash_DiscardedWhenTopLevelFrameReverts()
    {
        DeploySource();
        byte[] code = Prepare.EvmCode.SETCODEFROM(Source).POP().Revert(0, 0).Done;

        TestAllTracerWithOutput result = Execute(code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Failure));
            AssertCodeHash(Recipient, Keccak.Compute(code));
        }
    }

    [Test]
    public void NestedFrameRecording_DiscardedWhenCallerReverts()
    {
        DeploySource();
        Address child = TestItem.AddressE;
        byte[] childCode = Prepare.EvmCode.SETCODEFROM(Source).STOP().Done;
        TestState.CreateAccount(child, 1.Ether);
        TestState.InsertCode(child, childCode, Spec);
        Address middle = TestItem.AddressD;
        TestState.CreateAccount(middle, 1.Ether);
        TestState.InsertCode(middle, Prepare.EvmCode.Call(child, 100_000).POP().Revert(0, 0).Done, Spec);

        TestAllTracerWithOutput result = Execute(Prepare.EvmCode.Call(middle, 200_000).STOP().Done);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            AssertCodeHash(child, Keccak.Compute(childCode));
        }
    }

    public enum InnerRunEnd { Revert, Invalid }

    [Test]
    public void NestedSelfCall_InnerAdoptionDiscarded_OuterAdoptionWritten([Values] InnerRunEnd innerEnd)
    {
        DeploySource();
        Address other = TestItem.AddressD;
        TestState.CreateAccount(other, 1.Ether);
        TestState.InsertCode(other, Prepare.EvmCode.PushData(3).PushData(4).Op(Instruction.ADD).STOP().Done, Spec);
        byte[] outerRun = Prepare.EvmCode
            .PushData(1).PushData(1).Op(Instruction.SSTORE)
            .SETCODEFROM(Source).POP()
            .Call(Recipient, 200_000).POP()
            .STOP().Done;
        int innerAt = 6 + outerRun.Length;
        Prepare innerRun = Prepare.EvmCode.Op(Instruction.JUMPDEST).SETCODEFROM(other).POP();
        byte[] code =
        [
            .. Prepare.EvmCode.PushData(1).Op(Instruction.SLOAD).PushData(innerAt).Op(Instruction.JUMPI).Done,
            .. outerRun,
            .. (innerEnd == InnerRunEnd.Revert ? innerRun.Revert(0, 0) : innerRun.Op(Instruction.INVALID)).Done,
        ];

        TestAllTracerWithOutput result = Execute(Activation, 1_000_000, code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            AssertCodeHash(Recipient, SourceCodeHash);
        }
    }

    public enum DelegatedRun { DelegatedCode, DelegatedCodeCallingItself, Module }

    [Test]
    public void Eip7702Account_AdoptsOnlyFromItsDelegatedCode([Values] DelegatedRun run)
    {
        DeploySource();
        Address eoa = TestItem.AddressD;
        Address wallet = TestItem.AddressE;
        Address module = TestItem.AddressF;
        byte[] moduleCode = Prepare.EvmCode.SETCODEFROM(Source).STOP().Done;
        byte[] walletCode = run switch
        {
            DelegatedRun.DelegatedCode => moduleCode,
            DelegatedRun.Module => Prepare.EvmCode.DelegateCall(module, 100_000).STOP().Done,
            _ => SecondRunAdopts(wallet),
        };
        TestState.CreateAccount(module, 0);
        TestState.InsertCode(module, moduleCode, Spec);
        TestState.CreateAccount(wallet, 0);
        TestState.InsertCode(wallet, walletCode, Spec);
        TestState.CreateAccount(eoa, 1.Ether);
        byte[] delegation = Bytes.Concat(Eip7702Constants.DelegationHeader, wallet.Bytes);
        TestState.InsertCode(eoa, delegation, Spec);

        TestAllTracerWithOutput result = Execute(Activation, 1_000_000,
            Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.MSTORE8).Call(eoa, 300_000).STOP().Done);

        bool adopts = run != DelegatedRun.Module;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            AssertCodeHash(eoa, adopts ? SourceCodeHash : Keccak.Compute(delegation));
            AssertCodeHash(wallet, Keccak.Compute(walletCode));
        }
    }

    [Test]
    public void StaticContext_ExceptionalHalt()
    {
        DeploySource();
        TestState.CreateAccount(TestItem.AddressD, 1.Ether);
        TestState.InsertCode(TestItem.AddressD, Prepare.EvmCode.SETCODEFROM(Source).STOP().Done, Spec);

        byte[] code = Prepare.EvmCode.StaticCall(TestItem.AddressD, 50000).MSTORE(0).Return(32, 0).Done;

        TestAllTracerWithOutput result = Execute(code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            // The static inner frame halts exceptionally, so STATICCALL reports failure.
            Assert.That(new UInt256(result.ReturnValue, true), Is.EqualTo(UInt256.Zero));
        }
    }

    private static IEnumerable<TestCaseData> SystemContractCases()
    {
        yield return new TestCaseData(Eip4788Constants.BeaconRootsAddress, true).SetName("BeaconRoots_Halts");
        yield return new TestCaseData(Eip2935Constants.BlockHashHistoryAddress, true).SetName("BlockHashHistory_Halts");
        yield return new TestCaseData(Eip7002Constants.WithdrawalRequestPredeployAddress, true).SetName("WithdrawalRequests_Halts");
        yield return new TestCaseData(Eip7251Constants.ConsolidationRequestPredeployAddress, true).SetName("ConsolidationRequests_Halts");
        yield return new TestCaseData(Eip8282Constants.BuilderDepositRequestPredeployAddress, true).SetName("BuilderDeposits_Halts");
        yield return new TestCaseData(Eip8282Constants.BuilderExitRequestPredeployAddress, true).SetName("BuilderExits_Halts");
        yield return new TestCaseData(Eip6110Constants.MainnetDepositContractAddress, false).SetName("DepositContract_Adopts");
        yield return new TestCaseData(Eip8272Constants.RecentRootAddress, false).SetName("RecentRoot_Adopts");
    }

    /// <summary>EIP-8298: "If the current account is a system contract, SETCODEFROM causes an exceptional halt."</summary>
    [TestCaseSource(nameof(SystemContractCases))]
    public void SystemContractCurrentAccount_ExceptionalHalt(Address account, bool halts)
    {
        DeploySource();
        byte[] accountCode = Prepare.EvmCode.SETCODEFROM(Source).STOP().Done;
        TestState.CreateAccount(account, 0);
        TestState.InsertCode(account, accountCode, Spec);

        TestAllTracerWithOutput result = Execute(Prepare.EvmCode.Call(account, 100_000).MSTORE(0).Return(32, 0).Done);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(new UInt256(result.ReturnValue, true), Is.EqualTo(halts ? UInt256.Zero : UInt256.One), "call success");
            AssertCodeHash(account, halts ? Keccak.Compute(accountCode) : SourceCodeHash);
        }
    }

    public enum CreationKind { Transaction, Create, Create2 }

    public enum ReturnKind { ValidCode, EfPrefixed, Empty }

    [Test]
    public void Initcode_AdoptsCode_WhenCreationCompletes([Values] CreationKind kind)
    {
        DeploySource();

        (TestAllTracerWithOutput result, Address created) = RunCreation(kind, AdoptingInitCode(), 0);

        TestState.Get(new StorageCell(created, 0), out UInt256 observedHash);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            AssertCodeHash(created, SourceCodeHash);
            Assert.That(observedHash, Is.EqualTo(new UInt256(Keccak.OfAnEmptyString.Bytes, true)), "EXTCODEHASH seen by the initcode");
        }
    }

    [Test]
    public void Initcode_AdoptsCode_AndReturnsData_Fails([Values] CreationKind kind, [Values(1, 32)] int returnSize)
    {
        DeploySource();

        (TestAllTracerWithOutput result, Address created) = RunCreation(kind, AdoptingInitCode(returnSize), 0);

        using (Assert.EnterMultipleScope())
        {
            if (kind == CreationKind.Transaction) Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Failure));
            Assert.That(TestState.GetCodeHash(created), Is.Not.EqualTo(SourceCodeHash.ValueHash256));
            Assert.That(TestState.AccountExists(created) ? TestState.GetNonce(created) : UInt256.Zero, Is.EqualTo(UInt256.Zero), "creation discarded");
        }
    }

    [Test]
    public void Initcode_AdoptsCode_AndReturnsData_BurnsTheCreationGas([Values] CreationKind kind)
    {
        DeploySource();
        byte[] adopting = AdoptingInitCode(32);
        byte[] halting = [.. adopting[..^1], (byte)Instruction.INVALID];

        (TestAllTracerWithOutput adopted, _) = RunCreation(kind, adopting, 0);
        (TestAllTracerWithOutput halted, _) = RunCreation(kind, halting, 1);

        Assert.That(adopted.GasSpent, Is.EqualTo(halted.GasSpent));
    }

    [Test]
    public void Initcode_AdoptedCode_ChargesNoCodeDeposit([Values] CreationKind kind)
    {
        DeploySource();
        Address longSource = TestItem.AddressE;
        TestState.CreateAccount(longSource, 1.Ether);
        byte[] longSourceCode = [.. SourceCode, .. new byte[1000]];
        TestState.InsertCode(longSource, longSourceCode, Spec);

        (TestAllTracerWithOutput shortAdoption, Address shortCreated) = RunCreation(kind, AdoptingInitCode(source: Source), 0);
        (TestAllTracerWithOutput longAdoption, Address longCreated) = RunCreation(kind, AdoptingInitCode(source: longSource), 1);

        using (Assert.EnterMultipleScope())
        {
            AssertCodeHash(shortCreated, SourceCodeHash);
            Assert.That(TestState.GetCodeHash(longCreated), Is.EqualTo(TestState.GetCodeHash(longSource)));
            Assert.That(longAdoption.GasSpent, Is.EqualTo(shortAdoption.GasSpent));
        }
    }

    [Test]
    public void Initcode_DelegateCallToSetCodeFrom_ExceptionalHalt([Values] CreationKind kind)
    {
        DeploySource();
        Address library = TestItem.AddressE;
        TestState.CreateAccount(library, 1.Ether);
        TestState.InsertCode(library, Prepare.EvmCode.SETCODEFROM(Source).STOP().Done, Spec);
        byte[] initCode = Prepare.EvmCode.DelegateCall(library, 100_000).PushData(0).Op(Instruction.SSTORE)
            .PushData(1).PushData(1).Op(Instruction.SSTORE).STOP().Done;

        (TestAllTracerWithOutput result, Address created) = RunCreation(kind, initCode, 0);

        TestState.Get(new StorageCell(created, 0), out UInt256 delegateCallSuccess);
        TestState.Get(new StorageCell(created, 1), out UInt256 completed);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(completed, Is.EqualTo(UInt256.One), "creation completed");
            Assert.That(delegateCallSuccess, Is.EqualTo(UInt256.Zero), "delegatecall success");
            AssertCodeHash(created, Keccak.OfAnEmptyString);
        }
    }

    [Test]
    public void Initcode_RevertAfterSetCodeFrom_LeavesNoCode([Values] CreationKind kind)
    {
        DeploySource();
        byte[] initCode = Prepare.EvmCode.SETCODEFROM(Source).POP().Revert(0, 0).Done;

        (_, Address created) = RunCreation(kind, initCode, 0);

        AssertCodeHash(created, Keccak.OfAnEmptyString);
    }

    [Test]
    public void Initcode_AdoptedCode_TracedAsSuccessfulCreation([Values] CreationKind kind)
    {
        DeploySource();

        ParityTraceAction creation = TraceCreation(kind, AdoptingInitCode(), 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(creation.Error, Is.Null);
            Assert.That(creation.Result!.Code, Is.EqualTo(SourceCode));
        }
    }

    [Test]
    public void Creation_WithoutSetCodeFrom_TracedTheSameWithEip8298Off([Values] CreationKind kind)
    {
        byte[] initCode = Prepare.EvmCode.ForInitOf(SourceCode).Done;

        ParityTraceAction enabled = TraceCreation(kind, initCode, 0);
        _eip8298Enabled = false;
        ParityTraceAction disabled = TraceCreation(kind, initCode, 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(enabled.Result!.Code, Is.EqualTo(SourceCode), "enabled code");
            Assert.That(disabled.Result!.Code, Is.EqualTo(SourceCode), "disabled code");
            Assert.That(enabled.Result.GasUsed, Is.EqualTo(disabled.Result.GasUsed), "gas");
        }
    }

    private ParityTraceAction TraceCreation(CreationKind kind, byte[] initCode, int run)
    {
        (Block block, Transaction tx, _) = PrepareCreation(kind, initCode, run);
        ParityLikeTxTracer tracer = new(block, tx, ParityTraceTypes.Trace);

        _processor.Execute(tx, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);

        ParityTraceAction action = tracer.BuildResult().Action!;
        return kind == CreationKind.Transaction ? action : action.Subtraces[0];
    }

    [Test]
    public void CallTracer_ReportsAdoptedCodeAsCreationOutput([Values(CreationKind.Create, CreationKind.Create2)] CreationKind kind)
    {
        DeploySource();
        (Block block, Transaction tx, _) = PrepareCreation(kind, AdoptingInitCode(), 0);
        using NativeCallTracer tracer = new(tx, SpecProvider.GetSpec(block.Header), GethTraceOptions.Default with { Tracer = NativeCallTracer.CallTracer });

        _processor.Execute(tx, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);

        using GethLikeTxTrace trace = tracer.BuildResult();
        NativeCallTracerCallFrame frame = (NativeCallTracerCallFrame)trace.CustomTracerResult!.Value;
        NativeCallTracerCallFrame creation = frame.Calls[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(creation.Error, Is.Null, "error");
            Assert.That(creation.Output.ToArray(), Is.EqualTo(SourceCode), "output");
        }
    }

    // A creation transaction reports the code it deploys: the callTracer root, the receipt output eth_call
    // returns, and the trace_* create result all agree. With EIP-8298 off, a plain creation, as on master.
    [Test]
    public void CreationTransaction_ReportsDeployedCodeAsOutput_InEveryTracer([Values] bool eip8298Enabled)
    {
        _eip8298Enabled = eip8298Enabled;
        DeploySource();
        byte[] initCode = eip8298Enabled ? AdoptingInitCode() : Prepare.EvmCode.ForInitOf(SourceCode).Done;
        (Block block, Transaction tx, Address created) = PrepareCreation(CreationKind.Transaction, initCode, 0);
        IReleaseSpec spec = SpecProvider.GetSpec(block.Header);
        using NativeCallTracer callTracer = new(tx, spec, GethTraceOptions.Default with { Tracer = NativeCallTracer.CallTracer });
        ParityLikeTxTracer parityTracer = new(block, tx, ParityTraceTypes.Trace);
        TestAllTracerWithOutput receiptTracer = CreateTracer();

        _processor.Execute(tx, new BlockExecutionContext(block.Header, spec), new CompositeTxTracer(callTracer, parityTracer, receiptTracer));

        using GethLikeTxTrace trace = callTracer.BuildResult();
        NativeCallTracerCallFrame root = (NativeCallTracerCallFrame)trace.CustomTracerResult!.Value;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(TestState.GetCode(created).ToArray(), Is.EqualTo(SourceCode), "deployed code");
            Assert.That(root.Output.ToArray(), Is.EqualTo(SourceCode), "callTracer root output");
            Assert.That(receiptTracer.ReturnValue, Is.EqualTo(SourceCode), "eth_call output");
            Assert.That(parityTracer.BuildResult().Action!.Result!.Code, Is.EqualTo(SourceCode), "trace_* created code");
        }
    }

    [Test]
    public void PrestateTracer_IncludesSourceAndAdoptedCode([Values] bool eip8298Enabled, [Values] bool diffMode)
    {
        _eip8298Enabled = eip8298Enabled;
        DeploySource();
        (Block block, Transaction tx) = PrepareTx(Activation, 1_000_000, Prepare.EvmCode.SETCODEFROM(Source).STOP().Done);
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
            Dictionary<AddressAsKey, NativePrestateTracerAccount> post = ((NativePrestateTracerDiffMode)trace.CustomTracerResult!.Value).post;
            Assert.That(post.TryGetValue(Recipient, out NativePrestateTracerAccount? recipient) ? recipient.Code.ToArray() : null,
                eip8298Enabled ? Is.EqualTo(SourceCode) : Is.Null.Or.Empty, "adopted code in post state");
            return;
        }

        Dictionary<AddressAsKey, NativePrestateTracerAccount> prestate = (Dictionary<AddressAsKey, NativePrestateTracerAccount>)trace.CustomTracerResult!.Value;
        Assert.That(prestate.TryGetValue(Source, out NativePrestateTracerAccount? source), Is.EqualTo(eip8298Enabled), "source in prestate");
        if (eip8298Enabled) Assert.That(source!.Code.ToArray(), Is.EqualTo(SourceCode), "source code");
    }

    [Test]
    public void ParityStateDiff_ReportsAdoptedCode([Values] bool eip8298Enabled)
    {
        _eip8298Enabled = eip8298Enabled;
        DeploySource();
        (Block block, Transaction tx) = PrepareTx(Activation, 1_000_000, Prepare.EvmCode.SETCODEFROM(Source).STOP().Done);
        ParityLikeTxTracer tracer = new(block, tx, ParityTraceTypes.StateDiff);

        _processor.Execute(tx, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);

        Dictionary<Address, ParityAccountStateChange> changes = tracer.BuildResult().StateChanges!;
        Assert.That(changes.TryGetValue(Recipient, out ParityAccountStateChange? recipient) ? recipient.Code?.After : null,
            eip8298Enabled ? Is.EqualTo(SourceCode) : Is.Null);
    }

    // EIP-8298: adopted code enters the block access list as [index, b"", new_code_hash], never as bytecode.
    [Test]
    public void BlockAccessList_RecordsSourceReadAndAdoptedCodeHash([Values] bool eip8298Enabled, [Values] bool parallel)
    {
        _eip8298Enabled = eip8298Enabled;
        DeploySource();
        (Block block, Transaction tx) = PrepareTx(Activation, 1_000_000, Prepare.EvmCode.SETCODEFROM(Source).STOP().Done);

        BlockAccessListAtIndex accessList = ExecuteRecordingBlockAccessList(block, tx, parallel);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(accessList.GetAccountChanges(Source), eip8298Enabled ? Is.Not.Null : Is.Null, "source read");
            Assert.That(accessList.GetAccountChanges(Recipient)?.CodeChange,
                eip8298Enabled ? Is.EqualTo(CodeChange.Adopted(accessList.Index, SourceCodeHash.ValueHash256)) : Is.Null, "code change");
        }
    }

    [Test]
    public void BlockAccessList_AdoptionReplacedByOwnCodeHash_RecordsNoCodeChange()
    {
        DeploySource();
        (Block block, Transaction tx) = PrepareTx(Activation, 1_000_000, Prepare.EvmCode.SETCODEFROM(Source).POP().SETCODEFROM(Recipient).STOP().Done);

        BlockAccessListAtIndex accessList = ExecuteRecordingBlockAccessList(block, tx, parallel: false);

        Assert.That(accessList.GetAccountChanges(Recipient)?.CodeChange, Is.Null);
    }

    // Adopted code stands in for the deposit, so the created account's change is hash-only as well.
    [Test]
    public void BlockAccessList_InitcodeAdoption_RecordsAdoptedCodeHash([Values] CreationKind kind)
    {
        DeploySource();
        (Block block, Transaction tx, Address created) = PrepareCreation(kind, AdoptingInitCode(), 0);

        BlockAccessListAtIndex accessList = ExecuteRecordingBlockAccessList(block, tx, parallel: false);

        Assert.That(accessList.GetAccountChanges(created)?.CodeChange, Is.EqualTo(CodeChange.Adopted(accessList.Index, SourceCodeHash.ValueHash256)));
    }

    /// <summary>Executes <paramref name="tx"/> with the production transaction processor, recording a block access list over <see cref="VirtualMachineTestsBase.TestState"/>.</summary>
    private BlockAccessListAtIndex ExecuteRecordingBlockAccessList(Block block, Transaction tx, bool parallel)
    {
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton<ISpecProvider>(SpecProvider)
            .Build();
        using ILifetimeScope scope = container.BeginLifetimeScope(builder => builder
            .AddSingleton<IWorldState>(TestState)
            .AddDecorator<IWorldState>((_, inner) => new TracedAccessWorldState(inner, parallel)));
        TracedAccessWorldState tracedState = (TracedAccessWorldState)scope.Resolve<IWorldState>();
        tracedState.SetGeneratingBlockAccessList(new BlockAccessListAtIndex());

        scope.Resolve<ITransactionProcessor>().Execute(tx, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), NullTxTracer.Instance);

        return tracedState.GetGeneratingBlockAccessList()!;
    }

    // Creation completion only consults EIP-8298 once SETCODEFROM has run, so plain creations must not change.
    [Test]
    public void Creation_WithoutSetCodeFrom_IsUnaffectedByEip8298([Values] CreationKind kind, [Values] ReturnKind returnKind)
    {
        byte[] initCode = returnKind switch
        {
            ReturnKind.ValidCode => Prepare.EvmCode.ForInitOf(SourceCode).Done,
            ReturnKind.EfPrefixed => Prepare.EvmCode.ForInitOf([0xef, .. SourceCode]).Done,
            _ => Prepare.EvmCode.STOP().Done,
        };

        (TestAllTracerWithOutput enabled, Address enabledCreated) = RunCreation(kind, initCode, 0);
        _eip8298Enabled = false;
        (TestAllTracerWithOutput disabled, Address disabledCreated) = RunCreation(kind, initCode, 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(TestState.GetCodeHash(enabledCreated), Is.EqualTo(TestState.GetCodeHash(disabledCreated)), "code hash");
            Assert.That(enabled.StatusCode, Is.EqualTo(disabled.StatusCode), "status");
            Assert.That(enabled.GasSpent, Is.EqualTo(disabled.GasSpent), "gas");
            AssertCodeHash(enabledCreated, returnKind == ReturnKind.ValidCode ? SourceCodeHash : Keccak.OfAnEmptyString);
        }
    }

    private static byte[] SecondRunAdopts(Address delegateCallTarget)
    {
        byte[] firstRun = Prepare.EvmCode
            .PushData(1).PushData(1).Op(Instruction.SSTORE)
            .DelegateCall(delegateCallTarget, 100_000).PushData(0).Op(Instruction.SSTORE).STOP().Done;
        int adoptAt = 6 + firstRun.Length;
        return [.. Prepare.EvmCode.PushData(1).Op(Instruction.SLOAD).PushData(adoptAt).Op(Instruction.JUMPI).Done,
            .. firstRun, .. Prepare.EvmCode.Op(Instruction.JUMPDEST).SETCODEFROM(Source).STOP().Done];
    }

    // Adopts the source's code, stores the EXTCODEHASH it then observes for itself, and returns returnSize bytes
    // starting with 0xef that creation would otherwise validate, install and charge code deposit for.
    private static byte[] AdoptingInitCode(int returnSize = 0, Address? source = null) => Prepare.EvmCode
        .SETCODEFROM(source ?? Source).POP()
        .ADDRESS().Op(Instruction.EXTCODEHASH).PushData(0).Op(Instruction.SSTORE)
        .PushData(0).PushData(32).Op(Instruction.MSTORE)
        .PushData(0xef).PushData(0).Op(Instruction.MSTORE8)
        .Return(returnSize, 0).Done;

    private (TestAllTracerWithOutput Result, Address Created) RunCreation(CreationKind kind, byte[] initCode, int run)
    {
        (Block block, Transaction tx, Address created) = PrepareCreation(kind, initCode, run);
        TestAllTracerWithOutput tracer = CreateTracer();
        _processor.Execute(tx, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);
        return (tracer, created);
    }

    /// <summary>Prepares a run of <paramref name="initCode"/> through <paramref name="kind"/>; distinct runs create distinct accounts.</summary>
    private (Block Block, Transaction Tx, Address Created) PrepareCreation(CreationKind kind, byte[] initCode, int run)
    {
        if (kind == CreationKind.Transaction)
        {
            SenderRecipientAndMiner accounts = new() { SenderKey = run == 0 ? TestItem.PrivateKeyA : TestItem.PrivateKeyF };
            (Block block, Transaction tx) = PrepareInitTx(Activation, 1_000_000, initCode, accounts);
            return (block, tx, ContractAddress.From(accounts.Sender, 0));
        }

        byte[] salt = new byte[32];
        salt[^1] = (byte)(run + 1);
        UInt256 nonce = TestState.AccountExists(Recipient) ? TestState.GetNonce(Recipient) : UInt256.Zero;
        Address created = kind == CreationKind.Create
            ? ContractAddress.From(Recipient, nonce)
            : ContractAddress.From(Recipient, salt, initCode);
        byte[] factory = kind == CreationKind.Create
            ? Prepare.EvmCode.Create(initCode, 0).STOP().Done
            : Prepare.EvmCode.Create2(initCode, salt, 0).STOP().Done;
        (Block factoryBlock, Transaction factoryTx) = PrepareTx(Activation, 1_000_000, factory);
        return (factoryBlock, factoryTx, created);
    }

    public enum SourceOrigin { EarlierTransaction, SameTransaction, SameTransactionByAdoption }

    // A source created in the adopting transaction is invalid, whether its code was deposited or itself adopted.
    [Test]
    public void SourceCreatedInSameTx_IsInvalid([Values] SourceOrigin origin)
    {
        DeploySource();
        byte[] initCode = origin == SourceOrigin.SameTransactionByAdoption
            ? Prepare.EvmCode.SETCODEFROM(Source).STOP().Done
            : Prepare.EvmCode.ForInitOf(SourceCode).Done;
        byte[] salt = new byte[32];
        Address created = ContractAddress.From(Recipient, salt, initCode);
        Address adopter = TestItem.AddressE;
        byte[] adopterCode = Prepare.EvmCode.SETCODEFROM(created).PushData(0).Op(Instruction.SSTORE).STOP().Done;
        TestState.CreateAccount(adopter, 1.Ether);
        TestState.InsertCode(adopter, adopterCode, Spec);

        Prepare code = Prepare.EvmCode.Create2(initCode, salt, 0).POP();
        if (origin == SourceOrigin.EarlierTransaction)
        {
            Execute(Activation, 1_000_000, code.STOP().Done);
            code = Prepare.EvmCode;
        }

        TestAllTracerWithOutput result = Execute(Activation, 1_000_000, code.Call(adopter, 500_000).POP().STOP().Done);

        bool adopted = origin == SourceOrigin.EarlierTransaction;
        TestState.Get(new StorageCell(adopter, 0), out UInt256 success);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), "status");
            Assert.That(TestState.GetCodeHash(created), Is.EqualTo(SourceCodeHash.ValueHash256), "source code hash");
            Assert.That(success, Is.EqualTo(adopted ? UInt256.One : UInt256.Zero), "SETCODEFROM result");
            AssertCodeHash(adopter, adopted ? SourceCodeHash : Keccak.Compute(adopterCode));
        }
    }

    // The system calls at one block access index count as one transaction.
    // A source created by an earlier one is invalid.
    // A system call at the next index sees an ordinary account.
    [Test]
    public void SourceCreatedByEarlierSystemCall_IsInvalidAtTheSameIndex([Values] bool sameIndex)
    {
        // Fixture state:
        //
        //     factory : CREATE2 deploys the source code at a fixed address
        //     adopter : SETCODEFROM(that address), then stores the pushed result in slot 0
        byte[] initCode = Prepare.EvmCode.ForInitOf(SourceCode).Done;
        byte[] salt = new byte[32];
        Address factory = TestItem.AddressD;
        Address created = ContractAddress.From(factory, salt, initCode);
        Address adopter = TestItem.AddressE;
        byte[] adopterCode = Prepare.EvmCode.SETCODEFROM(created).PushData(0).Op(Instruction.SSTORE).STOP().Done;
        TestState.CreateAccount(factory, 0);
        TestState.InsertCode(factory, Prepare.EvmCode.Create2(initCode, salt, 0).STOP().Done, Spec);
        TestState.CreateAccount(adopter, 0);
        TestState.InsertCode(adopter, adopterCode, Spec);
        TestState.Commit(Spec);

        // The production processor over a state that records a block access list, starting at index 0.
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton<ISpecProvider>(SpecProvider)
            .Build();
        using ILifetimeScope scope = container.BeginLifetimeScope(builder => builder
            .AddSingleton<IWorldState>(TestState)
            .AddDecorator<IWorldState>((_, inner) => new TracedAccessWorldState(inner, parallel: false)));
        TracedAccessWorldState tracedState = (TracedAccessWorldState)scope.Resolve<IWorldState>();
        tracedState.SetGeneratingBlockAccessList(new BlockAccessListAtIndex());
        // The block context is set once, as block processing does before its system calls.
        ITransactionProcessor processor = scope.Resolve<ITransactionProcessor>();
        Block block = Build.A.Block.WithNumber(BlockNumber).WithTimestamp(Timestamp).TestObject;
        processor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)));

        // Two system calls:
        //
        //     same index : [create source, adopt source] at index 0 -> source counts as created -> push 0
        //     next index : [create source] at 0, [adopt source] at 1 -> source is deployed code -> push 1
        TransactionResult create = processor.Execute(SystemCallTo(factory), NullTxTracer.Instance);
        if (!sameIndex) tracedState.IncrementIndex();
        TransactionResult adopt = processor.Execute(SystemCallTo(adopter), NullTxTracer.Instance);

        // Slot 0 holds what SETCODEFROM pushed.
        TestState.Get(new StorageCell(adopter, 0), out UInt256 success);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(create.TransactionExecuted && adopt.TransactionExecuted, Is.True, "executed");
            Assert.That(TestState.GetCodeHash(created), Is.EqualTo(SourceCodeHash.ValueHash256), "source code hash");
            Assert.That(success, Is.EqualTo(sameIndex ? UInt256.Zero : UInt256.One), "SETCODEFROM result");
            AssertCodeHash(adopter, sameIndex ? Keccak.Compute(adopterCode) : SourceCodeHash);
        }

        // A protocol call from the system address with the system call gas budget.
        static Transaction SystemCallTo(Address target) =>
            new SystemCall { GasLimit = Eip8037Constants.SystemCallGasLimit, To = target, SenderAddress = Address.SystemUser };
    }

    public enum SourceKind { Missing, SameCode, OtherCode }

    // Expected values are the EIP-8298 execution-gas table under the EIP-8038 access costs.
    [TestCase(SourceKind.Missing, false, 3100UL)]
    [TestCase(SourceKind.Missing, true, 200UL)]
    [TestCase(SourceKind.SameCode, false, 3200UL)]
    [TestCase(SourceKind.SameCode, true, 300UL)]
    [TestCase(SourceKind.OtherCode, false, 12200UL)]
    [TestCase(SourceKind.OtherCode, true, 9300UL)]
    public void Gas_MatchesSpecSchedule(SourceKind kind, bool warmSource, ulong expectedGas)
    {
        Prepare prefix = warmSource ? Prepare.EvmCode.EXTCODEHASH(Source).POP() : Prepare.EvmCode;
        // GAS; PUSH20 source; SETCODEFROM; POP; GAS; then return the difference between the two GAS readings.
        byte[] code = prefix.GAS().SETCODEFROM(Source).POP().GAS().SWAPx(1).SUB().MSTORE(0).Return(32, 0).Done;
        if (kind == SourceKind.SameCode) DeploySource(code);
        else if (kind == SourceKind.OtherCode) DeploySource();

        TestAllTracerWithOutput result = Execute(code);

        const ulong measurementOverhead = GasCostOf.VeryLow + GasCostOf.Base + GasCostOf.Base;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(new UInt256(result.ReturnValue, true), Is.EqualTo((UInt256)(expectedGas + measurementOverhead)));
            AssertCodeHash(Recipient, Keccak.Compute(kind == SourceKind.OtherCode ? SourceCode : code));
        }
    }

    public class Eip8298DisabledTests : VirtualMachineTestsBase
    {
        protected override ulong BlockNumber => MainnetSpecProvider.ParisBlockNumber;
        protected override ulong Timestamp => MainnetSpecProvider.BogotaBlockTimestamp;
        protected override ISpecProvider SpecProvider => new TestSpecProvider(Bogota.Instance);

        [Test]
        public void Opcode_WhenDisabled_Fails()
        {
            byte[] code = Prepare.EvmCode.SETCODEFROM(TestItem.AddressC).STOP().Done;
            TestAllTracerWithOutput result = Execute(code);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Failure));
        }
    }
}
