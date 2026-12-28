// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Tracing;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Call;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Prestate;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>
/// EIP-8360: TCREATE creates a contract whose code, nonce and storage exist only for the current transaction.
/// </summary>
public class Eip8360Tests : VirtualMachineTestsBase
{
    private static readonly IReleaseSpec EnabledSpec = new OverridableReleaseSpec(Bogota.Instance) { IsEip8360Enabled = true };
    private static readonly ISpecProvider EnabledSpecProvider = new TestSpecProvider(EnabledSpec);
    private static readonly IReleaseSpec SetSelfDelegateSpec = new OverridableReleaseSpec(Bogota.Instance) { IsEip8360Enabled = true, IsEip7851Enabled = true };
    private static readonly IReleaseSpec DefaultCodeSpec = new OverridableReleaseSpec(Bogota.Instance) { IsEip8360Enabled = true, IsEip7851Enabled = true, IsEip8141Enabled = true };
    private static readonly IReleaseSpec SetCodeFromSpec = new OverridableReleaseSpec(Bogota.Instance) { IsEip8360Enabled = true, IsEip8298Enabled = true };

    private static readonly Address Factory = TestItem.AddressC;
    private static readonly Address Library = TestItem.AddressD;
    private static readonly Address Sink = TestItem.AddressE;
    private static readonly Address IdentityPrecompile = Address.FromNumber(4);
    private static readonly byte[] Salt = new UInt256(8360).ToBigEndian();
    private const ulong GasLimit = 5_000_000;
    private const long CallGas = 1_000_000;

    private static readonly byte[] EmptyInit = [(byte)Instruction.STOP];

    private EthereumEcdsa _ecdsa = null!;

    protected override ulong BlockNumber => MainnetSpecProvider.ParisBlockNumber;
    protected override ulong Timestamp => MainnetSpecProvider.BogotaBlockTimestamp;
    protected override ISpecProvider SpecProvider => EnabledSpecProvider;

    public enum StorageWriter { Direct, DelegateCall, Call }

    [SetUp]
    public override void Setup()
    {
        base.Setup();
        _ecdsa = new EthereumEcdsa(SpecProvider.ChainId);
        TestState.CreateAccount(Sender, 1000.Ether);
        // Pre-funded so value sent to it never pays EIP-8037 new-account state gas.
        TestState.CreateAccount(Sink, 1);
        TestState.CreateAccount(IdentityPrecompile, 1);
        TestState.Commit(Spec);
        TestState.CommitTree(0);
    }

    [TestCase("0x0000000000000000000000000000000000000000", 0, "00")]
    [TestCase("0xdeadbeef00000000000000000000000000000000", 8360, "6001600055")]
    public void Address_is_keccak_of_0xfe_prefixed_preimage(string deployerHex, int salt, string initCodeHex)
    {
        Address deployer = new(deployerHex);
        byte[] saltBytes = new UInt256((ulong)salt).ToBigEndian();
        byte[] initCode = Bytes.FromHexString(initCodeHex);
        Address expected = new(Keccak.Compute(Bytes.Concat([0xfe], deployer.Bytes, saltBytes, Keccak.Compute(initCode).Bytes)));

        Address actual = ContractAddress.FromTransientCreate(deployer, saltBytes, initCode);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Is.EqualTo(expected));
            Assert.That(actual, Is.Not.EqualTo(ContractAddress.From(deployer, saltBytes, initCode)), "0xfe separates it from CREATE2");
        }
    }

    [Test]
    public void Tcreate_is_undefined_until_the_eip_is_enabled([Values] bool enabled)
    {
        InstallCode(Factory, TCreateAndStore(EmptyInit, 0));

        TestAllTracerWithOutput tracer = Run(spec: enabled ? EnabledSpec : Bogota.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.StatusCode, Is.EqualTo(enabled ? StatusCode.Success : StatusCode.Failure));
            Assert.That(FactorySlot(0), Is.EqualTo(enabled ? ToWord(TCreateAddress(Factory, EmptyInit)) : UInt256.Zero));
        }
    }

    [Test]
    public void Finalizes_without_eip_161()
    {
        // EIP-8360 sets the TCREATE account's nonce to 1 on its own; finalization keys on that nonce.
        IReleaseSpec noEip161 = new OverridableReleaseSpec(Bogota.Instance) { IsEip8360Enabled = true, IsEip158Enabled = false };
        byte[] init = Prepare.EvmCode.ForInitOf([(byte)Instruction.PUSH0]).Done;
        Address tcreated = TCreateAddress(Factory, init);
        InstallCode(Factory, TCreateAndStore(init, 3), 10);

        Assert.That(Run(spec: noEip161).StatusCode, Is.EqualTo(StatusCode.Success));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FactorySlot(0), Is.EqualTo(ToWord(tcreated)));
            AssertFinalized(tcreated, 3);
        }
    }

    [Test]
    public void A_later_transaction_starts_with_no_tcreate_accounts()
    {
        using (StackAccessTracker tracker = new())
        {
            tracker.WasTransientlyCreated(TestItem.AddressA, 5);
        }

        // The tracking state is pooled per thread, so this rents the one released above.
        using StackAccessTracker next = new();
        Assert.That(next.TransientCreates, Is.Null);
    }

    [Test]
    public void Deploys_and_runs_within_the_transaction_then_keeps_only_the_balance([Values(0, 5)] int endowment)
    {
        byte[] runtime = ReturnWord(Prepare.EvmCode.PushData(42));
        byte[] init = Prepare.EvmCode.ForInitOf(runtime).Done;
        Address tcreated = TCreateAddress(Factory, init);
        InstallCode(Factory, Prepare.EvmCode
            .Data(TCreateAndStore(init, (UInt256)endowment))
            .Data(CallAndStoreWord(tcreated, UInt256.Zero, slot: 1))
            .STOP()
            .Done, 100);

        Assert.That(Run().StatusCode, Is.EqualTo(StatusCode.Success));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FactorySlot(0), Is.EqualTo(ToWord(tcreated)), "TCREATE returned its address");
            Assert.That(FactorySlot(1), Is.EqualTo((UInt256)42), "code ran within the transaction");
            Assert.That(TestState.GetNonce(Factory), Is.EqualTo(1UL), "deployer nonce is not incremented");
            AssertFinalized(tcreated, (UInt256)endowment);
        }

        // The finalized account is a valid target again in the next transaction.
        ClearFactorySlot(0);
        Assert.That(Run().StatusCode, Is.EqualTo(StatusCode.Success));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FactorySlot(0), Is.EqualTo(ToWord(tcreated)));
            AssertFinalized(tcreated, (UInt256)(2 * endowment));
        }
    }

    [TestCase(StorageWriter.Direct, Instruction.SLOAD, 7, 0)]
    [TestCase(StorageWriter.Direct, Instruction.TLOAD, 7, 0)]
    [TestCase(StorageWriter.DelegateCall, Instruction.SLOAD, 7, 0)]
    [TestCase(StorageWriter.Call, Instruction.SLOAD, 0, 7)]
    public void Storage_in_a_tcreate_account_is_transient(StorageWriter writer, Instruction readBack, int expectedRead, int expectedLibraryStorage)
    {
        InstallCode(Library, Prepare.EvmCode.SSTORE(0, [7]).STOP().Done);
        byte[] write = writer switch
        {
            StorageWriter.Direct => Prepare.EvmCode.SSTORE(0, [7]).Done,
            StorageWriter.DelegateCall => Prepare.EvmCode.DelegateCall(Library, CallGas).Op(Instruction.POP).Done,
            _ => Prepare.EvmCode.Call(Library, CallGas).Op(Instruction.POP).Done,
        };
        byte[] runtime = ReturnWord(Prepare.EvmCode.PushData(0).Op(readBack));
        byte[] init = Prepare.EvmCode.Data(write).ForInitOf(runtime).Done;
        Address tcreated = TCreateAddress(Factory, init);
        InstallCode(Factory, Prepare.EvmCode
            .Data(TCreateAndStore(init, UInt256.Zero))
            .Data(CallAndStoreWord(tcreated, UInt256.Zero, slot: 1))
            .STOP()
            .Done);

        TestAllTracerWithOutput tracer = Run();

        // Two new persistent slots in every case: the factory's address and read-back slots, or, when the read-back
        // is zero, the factory's address slot and the called library's slot.
        const long expectedStateGas = 2 * GasCostOf.SSetState;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(tracer.GasConsumedResult.BlockStateGas, Is.EqualTo((ulong)expectedStateGas), "no persistent slot is created");
            Assert.That(FactorySlot(1), Is.EqualTo((UInt256)expectedRead), "value read back within the transaction");
            Assert.That(Storage(tcreated, 0), Is.EqualTo(UInt256.Zero), "nothing reaches persistent storage");
            Assert.That(Storage(Library, 0), Is.EqualTo((UInt256)expectedLibraryStorage), "called accounts keep persistent storage");
        }
    }

    [Test]
    public void Storage_is_transient_without_net_gas_metering()
    {
        IReleaseSpec unmetered = new OverridableReleaseSpec(Bogota.Instance) { IsEip8360Enabled = true, IsEip1283Enabled = false, IsEip2200Enabled = false };
        byte[] init = Prepare.EvmCode.SSTORE(0, [7]).ForInitOf(ReturnWord(Prepare.EvmCode.PushData(0).Op(Instruction.SLOAD))).Done;
        InstallCode(Factory, Prepare.EvmCode
            .Data(TCreateAndStore(init, UInt256.Zero))
            .Data(CallAndStoreWord(TCreateAddress(Factory, init), UInt256.Zero, slot: 1))
            .STOP()
            .Done);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Run(spec: unmetered).StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(FactorySlot(1), Is.EqualTo((UInt256)7), "the legacy SSTORE handler writes the same transient slot SLOAD reads");
        }
    }

    [Test]
    public void Sstore_and_sload_are_priced_as_tstore_and_tload()
    {
        InstallCode(Factory, TCreateStorageRoundTrip(Instruction.SSTORE, Instruction.SLOAD));
        TestAllTracerWithOutput persistentOpcodes = Run();
        InstallCode(Factory, TCreateStorageRoundTrip(Instruction.TSTORE, Instruction.TLOAD));
        TestAllTracerWithOutput transientOpcodes = Run();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistentOpcodes.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(persistentOpcodes.GasConsumedResult, Is.EqualTo(transientOpcodes.GasConsumedResult));
        }
    }

    [Test]
    public void Storage_and_code_of_a_tcreate_account_stay_out_of_the_block_access_list()
    {
        byte[] runtime = ReturnWord(Prepare.EvmCode.PushData(0).Op(Instruction.SLOAD));
        byte[] init = Prepare.EvmCode.SSTORE(0, [7]).PushData(1).Op(Instruction.SLOAD).Op(Instruction.POP).ForInitOf(runtime).Done;
        Address tcreated = TCreateAddress(Factory, init);
        InstallCode(Factory, Prepare.EvmCode
            .TCreate(init, Salt, 3)
            .Op(Instruction.POP)
            .Call(tcreated, CallGas)
            .Op(Instruction.POP)
            .STOP()
            .Done, 10);

        TracedAccessWorldState tracedState = new(TestState, parallel: false);
        tracedState.SetGeneratingBlockAccessList(new BlockAccessListAtIndex());
        EthereumTransactionProcessor processor = new(BlobBaseFeeCalculator.Instance, SpecProvider, tracedState,
            new EthereumVirtualMachine(new TestBlockhashProvider(SpecProvider), SpecProvider, LimboLogs.Instance),
            new EthereumCodeInfoRepository(tracedState), LimboLogs.Instance);

        Assert.That(Run(processor: processor).StatusCode, Is.EqualTo(StatusCode.Success));

        BlockAccessListAtIndex bal = tracedState.GetGeneratingBlockAccessList()!;
        AccountChangesAtIndex? tcreatedChanges = bal.GetAccountChanges(tcreated);
        AccountChangesAtIndex? factoryChanges = bal.GetAccountChanges(Factory);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tcreatedChanges, Is.Not.Null, "the address is still accessed");
            Assert.That(tcreatedChanges!.StorageChanges, Is.Empty);
            Assert.That(tcreatedChanges.StorageReads, Is.Empty);
            Assert.That(tcreatedChanges.NonceChange, Is.Null, "finalization discards the nonce");
            Assert.That(tcreatedChanges.CodeChange, Is.Null, "finalization discards the code");
            Assert.That(tcreatedChanges.BalanceChange?.Value, Is.EqualTo((UInt256)3));
            Assert.That(factoryChanges!.NonceChange, Is.Null, "the deployer nonce is unchanged");
        }
    }

    [TestCase(null, 0, TestName = "CREATE2 in initcode halts")]
    [TestCase(Instruction.DELEGATECALL, 0, TestName = "CREATE2 reached through DELEGATECALL halts")]
    [TestCase(Instruction.CALLCODE, 0, TestName = "CREATE2 reached through CALLCODE halts")]
    [TestCase(Instruction.CALL, 1, TestName = "CREATE2 in a called account succeeds")]
    public void Create2_halts_in_a_tcreate_account_context(Instruction? via, int expectedCreate2Deployments)
    {
        byte[] create2 = Prepare.EvmCode.Create2(EmptyInit, Salt, 0).Op(Instruction.POP).STOP().Done;
        InstallCode(Library, create2);
        byte[] init = via switch
        {
            null => create2,
            Instruction.DELEGATECALL => HaltIfZero(Prepare.EvmCode.DelegateCall(Library, CallGas).Done),
            Instruction.CALLCODE => HaltIfZero(Prepare.EvmCode.CallCode(Library, CallGas).Done),
            _ => HaltIfZero(Prepare.EvmCode.Call(Library, CallGas).Done),
        };
        Address tcreated = TCreateAddress(Factory, init);
        Address create2Target = ContractAddress.From(via is null or Instruction.DELEGATECALL or Instruction.CALLCODE ? tcreated : Library, Salt, EmptyInit);
        InstallCode(Factory, TCreateAndStore(init, UInt256.Zero));

        Assert.That(Run().StatusCode, Is.EqualTo(StatusCode.Success));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FactorySlot(0), Is.EqualTo(expectedCreate2Deployments == 0 ? UInt256.Zero : ToWord(tcreated)));
            Assert.That(TestState.AccountExists(create2Target), Is.EqualTo(expectedCreate2Deployments == 1));
        }
    }

    [Test]
    public void Create_from_a_tcreate_account_deploys_a_persistent_contract_once()
    {
        byte[] childRuntime = [(byte)Instruction.PUSH0];
        byte[] init = HaltIfZero(Prepare.EvmCode.Create(Prepare.EvmCode.ForInitOf(childRuntime).Done, 0).Done);
        Address tcreated = TCreateAddress(Factory, init);
        // The TCREATE account's nonce is 1 when its initcode starts.
        Address child = ContractAddress.From(tcreated, 1);
        InstallCode(Factory, TCreateAndStore(init, UInt256.Zero));

        Assert.That(Run().StatusCode, Is.EqualTo(StatusCode.Success));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FactorySlot(0), Is.EqualTo(ToWord(tcreated)));
            Assert.That(TestState.GetCode(child), Is.SequenceEqualTo(childRuntime), "the CREATE child persists");
            Assert.That(TestState.GetNonce(child), Is.EqualTo(1UL));
            AssertFinalized(tcreated, UInt256.Zero);
        }

        // Recreated, the account derives the same CREATE address and collides (EIP-684).
        ClearFactorySlot(0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Run().StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(FactorySlot(0), Is.EqualTo(UInt256.Zero));
        }
    }

    [Test]
    public void Reverted_tcreate_is_no_longer_a_tcreate_account([Values] bool traced)
    {
        // The helper's TCREATE succeeds, then the helper reverts; a later value transfer to the address
        // must be priced as an ordinary new account, not through the TCREATE balance tables.
        byte[] helper = Prepare.EvmCode.TCreate(EmptyInit, Salt, 0).Op(Instruction.POP).Revert(0, 0).Done;
        InstallCode(Library, helper);
        Address reverted = TCreateAddress(Library, EmptyInit);
        InstallCode(Factory, Prepare.EvmCode
            .Call(Library, CallGas)
            .Op(Instruction.POP)
            .CallWithValue(reverted, CallGas, 1)
            .Op(Instruction.POP)
            .STOP()
            .Done, 10);

        GasConsumed gas = RunForGas(traced);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(gas.BlockStateGas, Is.EqualTo((ulong)GasCostOf.NewAccountState));
            Assert.That(TestState.GetBalance(reverted), Is.EqualTo(UInt256.One));
            Assert.That(TestState.IsContract(reverted), Is.False);
        }
    }

    [Test]
    public void A_later_transaction_ignores_the_tcreate_context_of_a_reused_frame([Values] bool laterSpecEnables)
    {
        // The TCREATE initcode frame is pooled at depth 1 still marked as a TCREATE context; the library frame
        // reusing it must neither redirect storage nor halt CREATE2, whether or not the later spec enables EIP-8360.
        InstallCode(Factory, TCreateAndStore(EmptyInit, 0));
        Assert.That(Run().StatusCode, Is.EqualTo(StatusCode.Success));
        InstallCode(Library, Prepare.EvmCode.SSTORE(0, [7]).Create2(EmptyInit, Salt, 0).Op(Instruction.POP).STOP().Done);
        InstallCode(Factory, Prepare.EvmCode.Call(Library, CallGas).Op(Instruction.POP).STOP().Done);

        TestAllTracerWithOutput tracer = Run(spec: laterSpecEnables ? EnabledSpec : Bogota.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(Storage(Library, 0), Is.EqualTo((UInt256)7), "SSTORE reaches persistent storage");
            Assert.That(TestState.AccountExists(ContractAddress.From(Library, Salt, EmptyInit)), Is.True, "CREATE2 deploys");
        }
    }

    public static IEnumerable<TestCaseData> BalanceTableCases()
    {
        long newAccount = GasCostOf.NewAccountState;
        long accountWrite = (long)Eip8038Constants.AccountWrite;
        yield return new TestCaseData(0, 5, 0, 0, newAccount, 0L, 5, Sink).SetName("First balance from zero charges state gas");
        yield return new TestCaseData(0, 5, 5, 0, 0L, accountWrite, 0, Sink).SetName("Returning to a zero original refills state gas and refunds ACCOUNT_WRITE");
        yield return new TestCaseData(0, 5, 5, 0, 0L, accountWrite, 0, IdentityPrecompile).SetName("Draining into a precompile refills state gas");
        yield return new TestCaseData(0, 5, 2, 0, newAccount, 0L, 3, Sink).SetName("Partial drain keeps the state charge");
        yield return new TestCaseData(3, 5, 0, 0, 0L, 0L, 8, Sink).SetName("Non-zero original balance pays no state gas");
        yield return new TestCaseData(3, 5, 5, 0, 0L, accountWrite, 3, Sink).SetName("Restoring a non-zero original balance refunds ACCOUNT_WRITE");
        yield return new TestCaseData(0, 0, 0, 4, newAccount, 0L, 4, Sink).SetName("Value CALLed into a TCREATE account charges state gas");
    }

    [TestCaseSource(nameof(BalanceTableCases))]
    public void Balance_changes_follow_the_eip_tables(int preFund, int endowment, int sentOut, int calledIn,
        long expectedStateGas, long expectedRefund, int expectedFinalBalance, Address sentTo)
    {
        byte[] init = sentOut == 0
            ? EmptyInit
            : Prepare.EvmCode.CallWithValue(sentTo, CallGas, (UInt256)sentOut).Op(Instruction.POP).STOP().Done;
        Address tcreated = TCreateAddress(Factory, init);
        if (preFund != 0)
        {
            TestState.CreateAccount(tcreated, (UInt256)preFund);
        }

        Prepare factory = Prepare.EvmCode.TCreate(init, Salt, (UInt256)endowment).Op(Instruction.POP);
        if (calledIn != 0)
        {
            factory.CallWithValue(tcreated, CallGas, (UInt256)calledIn).Op(Instruction.POP);
        }

        InstallCode(Factory, factory.STOP().Done, 100);

        TestAllTracerWithOutput tracer = Run();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(tracer.GasConsumedResult.BlockStateGas, Is.EqualTo((ulong)expectedStateGas), "state gas");
            Assert.That(tracer.Refund, Is.EqualTo(expectedRefund), "ACCOUNT_WRITE refund");
            AssertFinalized(tcreated, (UInt256)expectedFinalBalance);
        }
    }

    public static IEnumerable<TestCaseData> DefaultCodeTransferCases()
    {
        long newAccount = GasCostOf.NewAccountState;
        long accountWrite = (long)Eip8038Constants.AccountWrite;
        yield return new TestCaseData(0, 5, 5, CallGas, false, 0L, accountWrite, 5).SetName("Draining into the default code refills state gas and refunds ACCOUNT_WRITE");
        yield return new TestCaseData(0, 5, 2, CallGas, false, newAccount, 0L, 2).SetName("Partial drain into the default code keeps the state charge");
        yield return new TestCaseData(3, 5, 5, CallGas, false, 0L, accountWrite, 5).SetName("Restoring a non-zero original balance through the default code refunds ACCOUNT_WRITE");
        yield return new TestCaseData(0, 5, 5, CallGas, true, newAccount, 0L, 0).SetName("Reverted default code undoes the balance-change charges");
        yield return new TestCaseData(3, 0, 1, 0L, false, 0L, 0L, 0).SetName("Default code call runs out of gas on ACCOUNT_WRITE");
    }

    [TestCaseSource(nameof(DefaultCodeTransferCases))]
    public void Value_call_to_the_default_code_follows_the_eip_tables(int preFund, int endowment, int sent, long callGas, bool vouch,
        long expectedStateGas, long expectedRefund, int expectedSent)
    {
        Address defaultCodeAccount = TestItem.AddressF;
        InstallCode(defaultCodeAccount, Eip7851Constants.CreateEcdsaDisabledDelegation(Eip8141Constants.DefaultAccountAddress.Bytes));
        (TestAllTracerWithOutput tracer, Address tcreated) = RunValueCallFromTcreate(defaultCodeAccount, preFund, endowment, sent, callGas, vouch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(tracer.GasConsumedResult.BlockStateGas, Is.EqualTo((ulong)expectedStateGas), "state gas");
            Assert.That(tracer.Refund, Is.EqualTo(vouch ? (long)Eip8038Constants.AccountWrite : expectedRefund), "reported ACCOUNT_WRITE refund");
            Assert.That(tracer.GasConsumedResult.GasRefund, Is.EqualTo((ulong)expectedRefund), "applied ACCOUNT_WRITE refund");
            Assert.That(TestState.GetBalance(defaultCodeAccount), Is.EqualTo((UInt256)expectedSent), "sent value");
            AssertFinalized(tcreated, (UInt256)(preFund + endowment - expectedSent));
        }

        if (vouch)
        {
            return;
        }

        Address frameAccount = TestItem.AddressB;
        InstallCode(frameAccount, [(byte)Instruction.STOP]);
        (TestAllTracerWithOutput frameTracer, _) = RunValueCallFromTcreate(frameAccount, preFund, endowment, sent, callGas, vouch);

        Assert.That(tracer.GasConsumedResult.SpentGas - frameTracer.GasConsumedResult.SpentGas, Is.EqualTo(Eip8038Constants.ColdAccountAccess), "cold delegate access");
    }

    private (TestAllTracerWithOutput Tracer, Address TCreated) RunValueCallFromTcreate(Address target, int preFund, int endowment, int sent, long callGas, bool vouch)
    {
        Prepare call = Prepare.EvmCode;
        if (vouch)
        {
            call.PushData((int)Eip8141Constants.VouchSelector).PushData(0).Op(Instruction.MSTORE8)
                .PushData(0).PushData(0).PushData(1).PushData(0).PushData((UInt256)sent).PushData(target).PushData(callGas).Op(Instruction.CALL);
        }
        else
        {
            call.CallWithValue(target, callGas, (UInt256)sent);
        }

        byte[] init = call.Op(Instruction.POP).STOP().Done;
        Address tcreated = TCreateAddress(Factory, init);
        if (preFund != 0)
        {
            TestState.CreateAccount(tcreated, (UInt256)preFund);
        }

        InstallCode(Factory, Prepare.EvmCode.TCreate(init, Salt, (UInt256)endowment).Op(Instruction.POP).STOP().Done, 100);
        return (Run(spec: DefaultCodeSpec), tcreated);
    }

    [Test]
    public void Value_call_to_the_default_code_returns_erc1271_output_with_a_tcreate_account([Values] bool fromTransientCreate)
    {
        Address defaultCodeAccount = TestItem.AddressF;
        InstallCode(defaultCodeAccount, Eip7851Constants.CreateEcdsaDisabledDelegation(Eip8141Constants.DefaultAccountAddress.Bytes));
        byte[] input = new byte[4 + 4 * 32];
        BinaryPrimitives.WriteUInt32BigEndian(input, Eip8141Constants.Erc1271Selector);
        input[4 + 32 + 31] = 64;
        input[4 + 64 + 31] = 32;
        byte[] call = Prepare.EvmCode.StoreDataInMemory(0, input)
            .PushData(32).PushData(input.Length).PushData(input.Length).PushData(0).PushData(5).PushData(defaultCodeAccount).PushData(CallGas)
            .Op(Instruction.CALL).Op(Instruction.POP).Return(32, input.Length).Done;
        byte[] init = fromTransientCreate ? call : EmptyInit;
        Address tcreated = TCreateAddress(Factory, init);
        Prepare factory = Prepare.EvmCode.Data(TCreateAndStore(init, (UInt256)(fromTransientCreate ? 5 : 0)));
        if (fromTransientCreate)
        {
            factory.PushData(32).PushData(0).PushData(0).PushData(tcreated).Op(Instruction.EXTCODECOPY);
        }
        else
        {
            InstallCode(Library, call, 5);
            factory.PushData(32).PushData(0).PushData(0).PushData(0).PushData(0).PushData(Library).PushData(CallGas).Op(Instruction.CALL).Op(Instruction.POP);
        }
        InstallCode(Factory, factory.Return(32, 0).Done, 5);

        TestAllTracerWithOutput tracer = Run(DefaultCodeSpec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(FactorySlot(0), Is.EqualTo(ToWord(tcreated)));
            Assert.That(tracer.ReturnValue, Is.EqualTo(Eip8141DefaultCode.Erc1271Output(false)));
            Assert.That(TestState.GetBalance(defaultCodeAccount), Is.EqualTo((UInt256)5), "sent value");
        }
    }

    [Test]
    public void Original_balance_is_the_one_at_transaction_start()
    {
        // Funding the empty target before the TCREATE leaves its original balance at zero, so draining it
        // returns to the original: the funding call's state gas is refilled and ACCOUNT_WRITE refunded.
        byte[] init = Prepare.EvmCode.CallWithValue(Sink, CallGas, 5).Op(Instruction.POP).STOP().Done;
        Address tcreated = TCreateAddress(Factory, init);
        InstallCode(Factory, Prepare.EvmCode
            .CallWithValue(tcreated, CallGas, 5).Op(Instruction.POP)
            .TCreate(init, Salt, 0).Op(Instruction.POP)
            .STOP()
            .Done, 100);

        TestAllTracerWithOutput tracer = Run();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(tracer.GasConsumedResult.BlockStateGas, Is.Zero, "state gas");
            Assert.That(tracer.Refund, Is.EqualTo((long)Eip8038Constants.AccountWrite), "ACCOUNT_WRITE refund");
            Assert.That(TestState.GetBalance(Sink), Is.EqualTo((UInt256)6));
            AssertFinalized(tcreated, UInt256.Zero);
        }
    }

    [TestCase(true, TestName = "SELFDESTRUCT draining a TCREATE account refills state gas")]
    [TestCase(false, TestName = "SELFDESTRUCT crediting a TCREATE account charges state gas")]
    public void Self_destruct_follows_the_eip_tables(bool fromTransientCreate)
    {
        byte[] init = fromTransientCreate ? Prepare.EvmCode.SELFDESTRUCT(Sink).Done : EmptyInit;
        Address tcreated = TCreateAddress(Factory, init);
        // A pre-existing library, so EIP-6780 only moves its balance.
        InstallCode(Library, Prepare.EvmCode.SELFDESTRUCT(tcreated).Done, 4);
        Prepare factory = Prepare.EvmCode.TCreate(init, Salt, (UInt256)(fromTransientCreate ? 5 : 0)).Op(Instruction.POP);
        if (!fromTransientCreate)
        {
            factory.Call(Library, CallGas).Op(Instruction.POP);
        }

        InstallCode(Factory, factory.STOP().Done, 100);

        TestAllTracerWithOutput tracer = Run();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(tracer.GasConsumedResult.BlockStateGas, Is.EqualTo(fromTransientCreate ? 0UL : (ulong)GasCostOf.NewAccountState), "state gas");
            Assert.That(tracer.Refund, Is.EqualTo(fromTransientCreate ? (long)Eip8038Constants.AccountWrite : 0L), "ACCOUNT_WRITE refund");
            Assert.That(TestState.GetBalance(Sink), Is.EqualTo((UInt256)(fromTransientCreate ? 6 : 1)));
            AssertFinalized(tcreated, (UInt256)(fromTransientCreate ? 0 : 4));
        }
    }

    [TestCase(true, CallGas, """["step:14000:","post:14000"]""", TestName = "SELFDESTRUCT step cost counts a TCREATE beneficiary's ACCOUNT_WRITE")]
    [TestCase(true, 10_000L, """["step:14000:out of gas","post:14000"]""", TestName = "SELFDESTRUCT runs out of gas from the step on a TCREATE beneficiary's ACCOUNT_WRITE")]
    [TestCase(false, 0L, """["step:14000:","post:14000"]""", TestName = "SELFDESTRUCT step cost counts a TCREATE sender's ACCOUNT_WRITE")]
    public void Self_destruct_step_cost_counts_account_write(bool toTransientCreate, long libraryGas, string expected)
    {
        byte[] init = toTransientCreate ? EmptyInit : Prepare.EvmCode.SELFDESTRUCT(Factory).Done;
        Address tcreated = TCreateAddress(Factory, init);
        // Funded before the transaction, so its balance starts at its original balance and changing it charges no state gas.
        TestState.CreateAccount(tcreated, 1);
        TestState.Commit(Spec);
        Prepare factory = Prepare.EvmCode.TCreate(init, Salt, 0).Op(Instruction.POP);
        if (toTransientCreate)
        {
            // A pre-existing library, so EIP-6780 only moves its balance to the warm TCREATE account.
            InstallCode(Library, Prepare.EvmCode.SELFDESTRUCT(tcreated).Done, 4);
            factory.Call(Library, libraryGas).Op(Instruction.POP);
        }

        InstallCode(Factory, factory.STOP().Done, 100);
        (Block block, Transaction tx) = BuildFactoryCall();
        const string script = """
            {
                events: [],
                step: function(log) { if (log.op.toNumber() === 0xff) this.events.push('step:' + log.getCost() + ':' + (log.getError() || '')); },
                postStep: function(log) { if (log.op.toNumber() === 0xff) this.events.push('post:' + log.getCost()); },
                fault: function(log) { if (log.op.toNumber() === 0xff) this.events.push('fault:' + log.getError()); },
                result: function() { return this.events; }
            }
            """;
        using GethLikeBlockJavaScriptTracer tracer = new(TestState, EnabledSpec, GethTraceOptions.Default with { Tracer = script });
        tracer.StartNewBlockTrace(block);
        ITxTracer txTracer = ((IBlockTracer)tracer).StartNewTxTrace(tx);

        ExecuteFactoryCall(block, tx, txTracer);
        tracer.EndTxTrace();
        tracer.EndBlockTrace();
        using GethLikeTxTrace trace = tracer.BuildResult().Single();

        Assert.That(JsonSerializer.Serialize(trace.CustomTracerResult, EthereumJsonSerializer.JsonOptions), Is.EqualTo(expected));
    }

    [TestCase(true, TestName = "PAY draining a TCREATE account refills state gas")]
    [TestCase(false, TestName = "PAY crediting a TCREATE account charges state gas")]
    public void Pay_follows_the_eip_tables(bool fromTransientCreate)
    {
        IReleaseSpec spec = new OverridableReleaseSpec(EnabledSpec) { IsEip5920Enabled = true };
        byte[] init = fromTransientCreate ? Eip5920Tests.Pay(Prepare.EvmCode, Sink, 5).STOP().Done : EmptyInit;
        Address tcreated = TCreateAddress(Factory, init);
        Prepare factory = Prepare.EvmCode.TCreate(init, Salt, (UInt256)(fromTransientCreate ? 5 : 0)).Op(Instruction.POP);
        if (!fromTransientCreate)
        {
            Eip5920Tests.Pay(factory, tcreated, 4).Op(Instruction.POP);
        }

        InstallCode(Factory, factory.STOP().Done, 100);

        TestAllTracerWithOutput tracer = Run(spec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(tracer.GasConsumedResult.BlockStateGas, Is.EqualTo(fromTransientCreate ? 0UL : (ulong)GasCostOf.NewAccountState), "state gas");
            Assert.That(tracer.Refund, Is.EqualTo(fromTransientCreate ? (long)Eip8038Constants.AccountWrite : 0L), "ACCOUNT_WRITE refund");
            Assert.That(TestState.GetBalance(Sink), Is.EqualTo((UInt256)(fromTransientCreate ? 6 : 1)));
            AssertFinalized(tcreated, (UInt256)(fromTransientCreate ? 0 : 4));
        }
    }

    [Test]
    public void Draining_into_default_code_account_refills_state_gas()
    {
        byte[] init = Prepare.EvmCode.CallWithValue(Library, CallGas, 5).Op(Instruction.POP).STOP().Done;
        Address tcreated = TCreateAddress(Factory, init);
        InstallCode(Library, [.. Eip7851Constants.DelegationHeader, .. Eip8141Constants.DefaultAccountAddress.Bytes], 1);
        InstallCode(Factory, Prepare.EvmCode.TCreate(init, Salt, 5).Op(Instruction.POP).STOP().Done, 100);

        TestAllTracerWithOutput tracer = Run(DefaultCodeSpec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(tracer.GasConsumedResult.BlockStateGas, Is.Zero);
            AssertFinalized(tcreated, UInt256.Zero);
        }
    }

    [Test]
    public void Balance_tables_apply_without_instruction_tracing([Values] bool traced)
    {
        // Untraced value calls to code-less accounts take a frame-less fast path; draining through it must still refill.
        byte[] init = Prepare.EvmCode.CallWithValue(Sink, CallGas, 5).Op(Instruction.POP).STOP().Done;
        Address tcreated = TCreateAddress(Factory, init);
        InstallCode(Factory, Prepare.EvmCode.TCreate(init, Salt, 5).Op(Instruction.POP).STOP().Done, 100);

        GasConsumed gas = RunForGas(traced);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(gas.BlockStateGas, Is.Zero);
            AssertFinalized(tcreated, UInt256.Zero);
        }
    }

    [Test]
    public void Endowment_pays_account_write_once()
    {
        InstallCode(Factory, Prepare.EvmCode.TCreate(EmptyInit, Salt, 0).Op(Instruction.POP).STOP().Done, 100);
        ulong withoutValue = Run().GasConsumedResult.BlockGas;
        InstallCode(Factory, Prepare.EvmCode.TCreate(EmptyInit, Salt, 5).Op(Instruction.POP).STOP().Done, 100);
        ulong withValue = Run().GasConsumedResult.BlockGas;

        Assert.That(withValue - withoutValue, Is.EqualTo(Eip8038Constants.AccountWrite));
    }

    [Test]
    public void Charges_base_cost_and_target_access_instead_of_create_costs([Values(0, 33)] int deployedLength)
    {
        byte[] init = Prepare.EvmCode.Return(deployedLength, 0).Done;
        InstallCode(Factory, Prepare.EvmCode.Create2(init, Salt, 0).Op(Instruction.POP).STOP().Done);
        GasConsumed create2 = Run().GasConsumedResult;
        InstallCode(Factory, Prepare.EvmCode.TCreate(init, Salt, 0).Op(Instruction.POP).STOP().Done);
        GasConsumed tcreate = Run().GasConsumedResult;

        ulong codeDepositExecution = GasCostOf.CodeDepositExecutionPerWord * (ulong)((deployedLength + 31) / 32);
        long codeDepositState = GasCostOf.CodeDepositState * deployedLength;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(create2.BlockGas - tcreate.BlockGas,
                Is.EqualTo(Eip8038Constants.CreateAccess - (GasCostOf.TCreate + Eip8038Constants.ColdAccountAccess) + codeDepositExecution));
            Assert.That(tcreate.BlockStateGas, Is.Zero);
            Assert.That(create2.BlockStateGas, Is.EqualTo((ulong)(GasCostOf.CreateState + codeDepositState)));
        }
    }

    [Test]
    public void Trace_module_reports_a_tcreate_action_and_a_balance_only_state_diff([Values(0, 5)] int endowment)
    {
        Address tcreated = InstallTracedFactory(endowment);
        (Block block, Transaction tx) = BuildFactoryCall();
        ParityLikeTxTracer tracer = new(block, tx, ParityTraceTypes.Trace | ParityTraceTypes.StateDiff);

        ExecuteFactoryCall(block, tx, tracer);

        ParityLikeTxTrace trace = tracer.BuildResult();
        ParityTraceAction create = trace.Action!.Subtraces[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(create.CallType, Is.EqualTo("create"));
            Assert.That(create.CreationMethod, Is.EqualTo("tcreate"));
            Assert.That(create.To, Is.EqualTo(tcreated));
            Assert.That(create.Result!.Address, Is.EqualTo(tcreated));
            if (endowment == 0)
            {
                Assert.That(trace.StateChanges!.ContainsKey(tcreated), Is.False, "the wiped account leaves no state");
            }
            else
            {
                Assert.That(JsonSerializer.Serialize(trace.StateChanges![tcreated], EthereumJsonSerializer.JsonOptions),
                    Is.EqualTo($$$"""{"balance":{"+":"0x{{{endowment:x}}}"},"code":{"+":"0x"},"nonce":{"+":"0x0"},"storage":{}}"""),
                    "born with the balance only");
            }
        }
    }

    [Test]
    public void Call_tracer_reports_a_tcreate_frame([Values(0, 5)] int endowment)
    {
        Address tcreated = InstallTracedFactory(endowment);
        (Block block, Transaction tx) = BuildFactoryCall();
        using NativeCallTracer tracer = new(tx, EnabledSpec, GethTraceOptions.Default with { Tracer = NativeCallTracer.CallTracer });

        ExecuteFactoryCall(block, tx, tracer);

        using GethLikeTxTrace trace = tracer.BuildResult();
        string json = JsonSerializer.Serialize(trace.CustomTracerResult!.Value, EthereumJsonSerializer.JsonOptions);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement create = document.RootElement.GetProperty("calls")[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(create.GetProperty("type").GetString(), Is.EqualTo("TCREATE"));
            Assert.That(create.GetProperty("to").GetString(), Is.EqualTo(tcreated.ToString()));
            Assert.That(create.GetProperty("value").GetString(), Is.EqualTo($"0x{endowment:x}"));
        }
    }

    [Test(Description = "A frame that cannot pay its balance-change charges on entry halts, so the callTracer reports all its gas as used")]
    public void Call_tracer_reports_a_frame_halted_on_entry_as_using_all_its_gas()
    {
        byte[] init = Prepare.EvmCode.ForInitOf(ReturnWord(Prepare.EvmCode.PushData(42))).Done;
        Address tcreated = TCreateAddress(Factory, init);
        // The value call passes only the stipend, short of the ACCOUNT_WRITE the TCREATE account's first balance change costs.
        InstallCode(Factory, Prepare.EvmCode
            .TCreate(init, Salt, 0).Op(Instruction.POP)
            .CallWithValue(tcreated, 0, 4).Op(Instruction.POP)
            .STOP()
            .Done, 100);
        (Block block, Transaction tx) = BuildFactoryCall();
        using NativeCallTracer tracer = new(tx, EnabledSpec, GethTraceOptions.Default with { Tracer = NativeCallTracer.CallTracer });

        ExecuteFactoryCall(block, tx, tracer);

        using GethLikeTxTrace trace = tracer.BuildResult();
        NativeCallTracerCallFrame call = ((NativeCallTracerCallFrame)trace.CustomTracerResult!.Value!).Calls[1];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(call.Type, Is.EqualTo(Instruction.CALL), "type");
            Assert.That(call.To, Is.EqualTo(tcreated), "to");
            Assert.That(call.Gas, Is.EqualTo(GasCostOf.CallStipend), "gas");
            Assert.That(call.GasUsed, Is.EqualTo(call.Gas), "gasUsed");
            Assert.That(call.Error, Is.EqualTo("out of gas"), "error");
        }
    }

    [Test]
    public void Transient_storage_and_call_succeed_with_or_without_instruction_tracing([Values] bool traced)
    {
        Address tcreated = InstallTracedFactory(0);

        RunForGas(traced);

        Assert.That(FactorySlot(1), Is.EqualTo((UInt256)42));
        AssertFinalized(tcreated, UInt256.Zero);
    }

    [Test]
    public void JavaScript_tracer_observes_transient_create_storage_before_and_after_execution()
    {
        InstallTracedFactory(0);
        (Block block, Transaction tx) = BuildFactoryCall();
        const string script = """
            {
                events: [],
                record: function(stage, log) {
                    var op = log.op.toString();
                    if (log.getDepth() === 2 && (op === 'SLOAD' || op === 'SSTORE'))
                        this.events.push(stage + ':' + op + ':' + log.getCost() + ':' + log.stack.length());
                },
                step: function(log) { this.record('step', log); },
                postStep: function(log) { this.record('post', log); },
                fault: function() {},
                result: function() { return this.events; }
            }
            """;
        using GethLikeBlockJavaScriptTracer tracer = new(TestState, EnabledSpec, GethTraceOptions.Default with { Tracer = script });
        tracer.StartNewBlockTrace(block);
        ITxTracer txTracer = ((IBlockTracer)tracer).StartNewTxTrace(tx);

        ExecuteFactoryCall(block, tx, txTracer);
        tracer.EndTxTrace();
        tracer.EndBlockTrace();
        using GethLikeTxTrace trace = tracer.BuildResult().Single();

        Assert.That(JsonSerializer.Serialize(trace.CustomTracerResult, EthereumJsonSerializer.JsonOptions),
            Is.EqualTo("""["step:SSTORE:100:2","post:SSTORE:100:2","step:SLOAD:100:1","post:SLOAD:100:1"]"""));
    }

    [TestCase(false, TestName = "JavaScript tracer reads the pushed TCREATE salt")]
    [TestCase(true, TestName = "JavaScript tracer reads the pushed TCREATE salt in a fault after the pop")]
    public void JavaScript_tracer_reads_the_pushed_transient_create_salt(bool faultAfterThePop)
    {
        const string salt = "a1a2a3a4a5a6a7a8a9aaabacadaeafb0b1b2b3b4b5b6b7b8b9babbbcbdbebfc0";
        // The fault: the init code's memory range lies beyond the cap, which TCREATE finds after popping the salt.
        InstallCode(Factory, faultAfterThePop
            ? Bytes.FromHexString("7f" + salt + "600163ffffffff5ff65000")
            : Prepare.EvmCode.TCreate(EmptyInit, Bytes.FromHexString(salt), 0).Op(Instruction.POP).STOP().Done);
        (Block block, Transaction tx) = BuildFactoryCall();
        const string script = """
            {
                events: [],
                record: function(stage, log) {
                    if (log.op.toNumber() !== 0xf6) return;
                    var stack = [];
                    for (var i = 0; i < log.stack.length(); i++) stack.push(log.stack.peek(i).toString(16));
                    this.events.push(stage + ':' + (log.getError() || '') + ':' + stack.join(','));
                },
                step: function(log) { this.record('step', log); },
                postStep: function(log) { this.record('post', log); },
                fault: function(log) { this.record('fault', log); },
                result: function() { return this.events; }
            }
            """;
        using GethLikeBlockJavaScriptTracer tracer = new(TestState, EnabledSpec, GethTraceOptions.Default with { Tracer = script });
        tracer.StartNewBlockTrace(block);
        ITxTracer txTracer = ((IBlockTracer)tracer).StartNewTxTrace(tx);

        ExecuteFactoryCall(block, tx, txTracer);
        tracer.EndTxTrace();
        tracer.EndBlockTrace();
        using GethLikeTxTrace trace = tracer.BuildResult().Single();

        Assert.That(JsonSerializer.Serialize(trace.CustomTracerResult, EthereumJsonSerializer.JsonOptions), Is.EqualTo(faultAfterThePop
            ? $"""["step::0,ffffffff,1,{salt}","post::0,ffffffff,1,{salt}","fault:out of gas:0,ffffffff,1,{salt}"]"""
            : $"""["step::0,0,1,{salt}","post::0,0,1,{salt}"]"""));
    }

    [Test]
    public void Prestate_tracer_shows_the_wipe_and_no_transient_storage([Values(0, 5)] int endowment, [Values] bool diffMode)
    {
        Address tcreated = InstallTracedFactory(endowment);
        (Block block, Transaction tx) = BuildFactoryCall();
        GethTraceOptions options = GethTraceOptions.Default with
        {
            Tracer = NativePrestateTracer.PrestateTracer,
            TracerConfig = JsonSerializer.Deserialize<JsonElement>(diffMode ? """{"diffMode":true}""" : """{"diffMode":false,"includeEmpty":true}""")
        };
        using NativePrestateTracer tracer = new(TestState, options, tx.Hash, Sender, Factory, block.Beneficiary, tx);

        ExecuteFactoryCall(block, tx, tracer);

        using GethLikeTxTrace trace = tracer.BuildResult();
        using (Assert.EnterMultipleScope())
        {
            if (diffMode)
            {
                NativePrestateTracerDiffMode diff = (NativePrestateTracerDiffMode)trace.CustomTracerResult!.Value;
                Assert.That(diff.pre!.ContainsKey(tcreated), Is.False, "the account was created by the transaction");
                Assert.That(TestState.AccountExists(tcreated), Is.EqualTo(endowment != 0), "empty accounts are removed after the wipe");
                Assert.That(diff.post!.TryGetValue(tcreated, out NativePrestateTracerAccount? post), Is.True);
                if (endowment == 0)
                {
                    Assert.That(JsonSerializer.Serialize(post, EthereumJsonSerializer.JsonOptions),
                        Is.EqualTo($"{{\"codeHash\":\"{Hash256.Zero}\"}}"));
                }
                else
                {
                    Assert.That(post!.Balance, Is.EqualTo((UInt256?)(UInt256)endowment));
                    Assert.That(post.Nonce, Is.Null, "the nonce is reset");
                    Assert.That(post.Code.IsEmpty, Is.True, "the code is removed");
                    Assert.That(post.Storage, Is.Null);
                    Assert.That(post.CodeHash, Is.Null, "the empty-code hash is unchanged");
                }
            }
            else
            {
                Dictionary<AddressAsKey, NativePrestateTracerAccount> prestate = (Dictionary<AddressAsKey, NativePrestateTracerAccount>)trace.CustomTracerResult!.Value;
                Assert.That(prestate[tcreated].Storage, Is.Null, "SSTORE and SLOAD of a TCREATE account read no state");
                Assert.That(prestate[Factory].Storage, Is.Not.Null, "the factory's own slots are still captured");
            }
        }
    }

    [TestCase(0, 0)]
    [TestCase(5, 0)]
    [TestCase(5, 5)]
    public void Estimated_gas_covers_the_balance_tables(int endowment, int sentOut)
    {
        // Draining the endowment refills its state gas, so the peak exceeds the gas used.
        byte[] init = sentOut == 0 ? EmptyInit : Prepare.EvmCode.CallWithValue(Sink, CallGas, (UInt256)sentOut).Op(Instruction.POP).STOP().Done;
        Address tcreated = TCreateAddress(Factory, init);
        InstallCode(Factory, HaltIfZero(Prepare.EvmCode.TCreate(init, Salt, (UInt256)endowment).Done), 100);
        (Block block, Transaction tx) = BuildFactoryCall();
        BlockExecutionContext context = new(block.Header, Spec);

        GasEstimation estimation = new GasEstimator(_processor, TestState).Estimate(tx, context, errorMargin: 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(estimation.Error, Is.Null);
            Assert.That(CallWithGasLimit(estimation.Gas, context), Is.EqualTo(StatusCode.Success));
            Assert.That(CallWithGasLimit(estimation.Gas - 1, context), Is.EqualTo(StatusCode.Failure));
            Assert.That(TestState.AccountExists(tcreated), Is.False, "estimation leaves no state behind");
        }
    }

    private Address InstallTracedFactory(int endowment)
    {
        byte[] init = Prepare.EvmCode.SSTORE(0, [7]).PushData(0).Op(Instruction.SLOAD).Op(Instruction.POP)
            .ForInitOf(ReturnWord(Prepare.EvmCode.PushData(42))).Done;
        Address tcreated = TCreateAddress(Factory, init);
        InstallCode(Factory, Prepare.EvmCode
            .Data(TCreateAndStore(init, (UInt256)endowment))
            .Data(CallAndStoreWord(tcreated, UInt256.Zero, slot: 1))
            .STOP()
            .Done, 100);
        return tcreated;
    }

    [Test]
    public void Code_is_readable_within_the_transaction_but_never_reaches_the_code_db([Values] bool buildUp, [Values] bool eip7851Enabled)
    {
        byte[] runtime = PaddedRuntime(42);
        byte[] init = Prepare.EvmCode.ForInitOf(runtime).Done;
        Address tcreated = TCreateAddress(Factory, init);
        InstallCode(Factory, Prepare.EvmCode
            .Data(TCreateAndStore(init, UInt256.Zero))
            .Data(CallAndStoreWord(tcreated, UInt256.Zero, slot: 1))
            .PushData(tcreated).Op(Instruction.EXTCODESIZE).PushData(2).Op(Instruction.SSTORE)
            .STOP()
            .Done, 100);

        RunBlock(buildUp, eip7851Enabled ? SetSelfDelegateSpec : Spec, Factory);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FactorySlot(0), Is.EqualTo(ToWord(tcreated)));
            Assert.That(FactorySlot(1), Is.EqualTo((UInt256)42), "the code runs within the transaction");
            Assert.That(FactorySlot(2), Is.EqualTo((UInt256)runtime.Length), "EXTCODESIZE sees the code");
            Assert.That(PersistedCode(runtime), Is.Null, "TCREATE code pays no deposit, so it must not be persisted");
            AssertFinalized(tcreated, UInt256.Zero);
        }
    }

    [Test]
    public void Setselfdelegate_in_tcreate_initcode_halts_so_no_indicator_reaches_the_code_db([Values] bool buildUp)
    {
        Address delegateAddress = TestItem.AddressF;
        byte[] init = Prepare.EvmCode.SETSELFDELEGATE(delegateAddress).Done;
        Address tcreated = TCreateAddress(Sink, init);
        InstallCode(Sink, Prepare.EvmCode.TCreate(init, Salt, UInt256.Zero).PushData(0).Op(Instruction.SSTORE).STOP().Done);
        InstallCode(Factory, Prepare.EvmCode
            .Call(Sink, CallGas)
            .Call(tcreated, CallGas)
            .PushData(1).Op(Instruction.SSTORE)
            .STOP()
            .Done, 100);

        RunBlock(buildUp, SetSelfDelegateSpec, Factory);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Storage(Sink, 0), Is.EqualTo(UInt256.Zero), "a TCREATE account is not being created in the EIP-7851 sense");
            Assert.That(FactorySlot(1), Is.EqualTo(UInt256.One), "the call reaches an account with no code");
            Assert.That(PersistedCode([0xef, 0x01, 0x01, .. delegateAddress.Bytes]), Is.Null);
            Assert.That(TestState.GetCode(tcreated), Is.SequenceEqualTo(Array.Empty<byte>()));
        }
    }

    [Test]
    public void Setselfdelegate_in_a_library_delegatecalled_by_tcreate_initcode_deposits_no_indicator([Values] bool buildUp)
    {
        Address delegateAddress = TestItem.AddressF;
        InstallCode(Library, Prepare.EvmCode.SETSELFDELEGATE(delegateAddress).Done);
        byte[] init = Prepare.EvmCode.DelegateCall(Library, 100_000).STOP().Done;
        Address tcreated = TCreateAddress(Sink, init);
        InstallCode(Sink, Prepare.EvmCode.TCreate(init, Salt, UInt256.Zero).PushData(0).Op(Instruction.SSTORE).STOP().Done);
        InstallCode(Factory, Prepare.EvmCode
            .Call(Sink, CallGas)
            .PushData(tcreated).Op(Instruction.EXTCODESIZE).PushData(1).Op(Instruction.SSTORE)
            .STOP()
            .Done, 100);

        RunBlock(buildUp, SetSelfDelegateSpec, Factory);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Storage(Sink, 0), Is.EqualTo(ToWord(tcreated)), "only the library frame fails");
            Assert.That(FactorySlot(1), Is.EqualTo(UInt256.Zero), "no indicator is deposited as transient code");
            Assert.That(PersistedCode([0xef, 0x01, 0x01, .. delegateAddress.Bytes]), Is.Null);
            Assert.That(TestState.GetCode(tcreated), Is.SequenceEqualTo(Array.Empty<byte>()));
        }
    }

    [Test]
    public void A_failed_transaction_leaves_no_code_behind_in_block_production()
    {
        // Block production commits once per block, so the transaction's end must drop the code itself.
        byte[] runtime = PaddedRuntime(44);
        byte[] init = Prepare.EvmCode.ForInitOf(runtime).Done;
        InstallCode(Factory, Prepare.EvmCode.Data(TCreateAndStore(init, UInt256.Zero)).Revert(0, 0).Done);
        Transaction tx = Build.A.Transaction.WithTo(Factory).WithGasLimit(GasLimit).WithNonce(TestState.GetNonce(Sender))
            .SignedAndResolved(_ecdsa, SenderKey).TestObject;
        Block block = Build.A.Block.WithNumber(BlockNumber).WithTimestamp(Timestamp).WithGasLimit(GasLimit).WithTransactions(tx).TestObject;
        TestAllTracerWithOutput tracer = CreateTracer();

        _processor.BuildUp(tx, new BlockExecutionContext(block.Header, Spec), tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Failure));
            Assert.That(() => TestState.GetCode(ValueKeccak.Compute(runtime)), Throws.InstanceOf<InvalidOperationException>(),
                "the reverted transaction's TCREATE code is still served");
        }
    }

    [Test]
    public void Code_shared_with_a_persistent_deployment_reaches_the_code_db([Values] bool tcreateFirst, [Values] bool sameTransaction, [Values] bool buildUp)
    {
        byte[] runtime = PaddedRuntime(43);
        byte[] init = Prepare.EvmCode.ForInitOf(runtime).Done;
        byte[] tcreate = TCreateAndStore(init, UInt256.Zero);
        byte[] create = Prepare.EvmCode.Create(init, 0).PushData(1).Op(Instruction.SSTORE).Done;
        Address tcreated = TCreateAddress(Factory, init);
        Address created;
        if (sameTransaction)
        {
            created = ContractAddress.From(Factory, 1);
            InstallCode(Factory, Prepare.EvmCode.Data(tcreateFirst ? tcreate : create).Data(tcreateFirst ? create : tcreate).STOP().Done);
            RunBlock(buildUp, Factory);
        }
        else
        {
            created = ContractAddress.From(Library, 1);
            InstallCode(Factory, Prepare.EvmCode.Data(tcreate).STOP().Done);
            InstallCode(Library, Prepare.EvmCode.Data(create).STOP().Done);
            RunBlock(buildUp, tcreateFirst ? [Factory, Library] : [Library, Factory]);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FactorySlot(0), Is.EqualTo(ToWord(tcreated)), "the TCREATE succeeded");
            Assert.That(Storage(sameTransaction ? Factory : Library, 1), Is.EqualTo(ToWord(created)), "the CREATE succeeded");
            Assert.That(PersistedCode(runtime), Is.SequenceEqualTo(runtime), "the persistent account needs the code");
            Assert.That(TestState.GetCode(created), Is.SequenceEqualTo(runtime));
            AssertFinalized(tcreated, UInt256.Zero);
        }
    }

    [Test]
    [Ignore("EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE")]
    public void Setcodefrom_rejects_a_tcreate_account_as_its_source()
    {
        byte[] init = Prepare.EvmCode.ForInitOf(ReturnWord(Prepare.EvmCode.PushData(42))).Done;
        Address tcreated = TCreateAddress(Factory, init);
        byte[] factoryCode = Prepare.EvmCode
            .Data(TCreateAndStore(init, UInt256.Zero))
            .SETCODEFROM(tcreated).PushData(1).Op(Instruction.SSTORE)
            .STOP()
            .Done;
        InstallCode(Factory, factoryCode);

        Assert.That(Run(SetCodeFromSpec).StatusCode, Is.EqualTo(StatusCode.Success));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FactorySlot(0), Is.EqualTo(ToWord(tcreated)));
            Assert.That(FactorySlot(1), Is.EqualTo(UInt256.Zero), "a TCREATE account is created in the transaction, so it is no valid source");
            Assert.That(TestState.GetCode(Factory), Is.SequenceEqualTo(factoryCode));
        }
    }

    [Test]
    [Ignore("EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE")]
    public void Setcodefrom_in_tcreate_initcode_lasts_until_finalization()
    {
        InstallCode(Library, ReturnWord(Prepare.EvmCode.PushData(42)));
        byte[] init = Prepare.EvmCode.SETCODEFROM(Library).Op(Instruction.POP).STOP().Done;
        Address tcreated = TCreateAddress(Factory, init);
        InstallCode(Factory, Prepare.EvmCode
            .Data(TCreateAndStore(init, UInt256.Zero))
            .Data(CallAndStoreWord(tcreated, UInt256.Zero, slot: 1))
            .STOP()
            .Done, 10);

        TracedAccessWorldState tracedState = new(TestState, parallel: false);
        tracedState.SetGeneratingBlockAccessList(new BlockAccessListAtIndex());
        EthereumTransactionProcessor processor = new(BlobBaseFeeCalculator.Instance, SpecProvider, tracedState,
            new EthereumVirtualMachine(new TestBlockhashProvider(SpecProvider), SpecProvider, LimboLogs.Instance),
            new EthereumCodeInfoRepository(tracedState), LimboLogs.Instance);

        Assert.That(Run(SetCodeFromSpec, processor).StatusCode, Is.EqualTo(StatusCode.Success));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FactorySlot(0), Is.EqualTo(ToWord(tcreated)));
            Assert.That(FactorySlot(1), Is.EqualTo((UInt256)42), "the adopted code runs within the transaction");
            Assert.That(tracedState.GetGeneratingBlockAccessList()!.GetAccountChanges(tcreated)!.CodeChange, Is.Null,
                "finalization discards the adopted code");
            AssertFinalized(tcreated, UInt256.Zero);
        }
    }

    private byte CallWithGasLimit(ulong gasLimit, in BlockExecutionContext context)
    {
        Transaction tx = Build.A.Transaction.WithTo(Factory).WithGasLimit(gasLimit).WithNonce(TestState.GetNonce(Sender))
            .SignedAndResolved(_ecdsa, SenderKey).TestObject;
        TestAllTracerWithOutput tracer = CreateTracer();
        _processor.CallAndRestore(tx, context, tracer);
        return tracer.StatusCode;
    }

    /// <summary>Returns a word, followed by a kilobyte of unreachable padding so the code is not trivially small.</summary>
    private static byte[] PaddedRuntime(int word)
    {
        byte[] head = ReturnWord(Prepare.EvmCode.PushData(word));
        byte[] runtime = new byte[head.Length + 1024];
        head.CopyTo(runtime, 0);
        runtime.AsSpan(head.Length).Fill((byte)Instruction.JUMPDEST);
        return runtime;
    }

    private byte[]? PersistedCode(byte[] code) => DbProvider.CodeDb.Get(ValueKeccak.Compute(code).ToByteArray());

    /// <summary>Runs a transaction to each target as one block, committed per transaction or built up, then commits the block.</summary>
    private void RunBlock(bool buildUp, params Address[] targets) => RunBlock(buildUp, Spec, targets);

    /// <summary>Runs a transaction to each target as one block under <paramref name="spec"/>, committed per transaction or built up, then commits the block.</summary>
    private void RunBlock(bool buildUp, IReleaseSpec spec, params Address[] targets)
    {
        ulong nonce = TestState.GetNonce(Sender);
        Transaction[] txs = new Transaction[targets.Length];
        for (int i = 0; i < targets.Length; i++)
        {
            txs[i] = Build.A.Transaction.WithTo(targets[i]).WithGasLimit(GasLimit).WithNonce(nonce + (ulong)i)
                .SignedAndResolved(_ecdsa, SenderKey).TestObject;
        }

        Block block = Build.A.Block.WithNumber(BlockNumber).WithTimestamp(Timestamp).WithGasLimit((ulong)targets.Length * GasLimit)
            .WithTransactions(txs).TestObject;
        BlockExecutionContext context = new(block.Header, spec);
        foreach (Transaction tx in txs)
        {
            TestAllTracerWithOutput tracer = CreateTracer();
            if (buildUp) _processor.BuildUp(tx, in context, tracer);
            else _processor.Execute(tx, in context, tracer);
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
        }

        TestState.Commit(spec);
    }

    private static Address TCreateAddress(Address deployer, byte[] init) => ContractAddress.FromTransientCreate(deployer, Salt, init);

    private static UInt256 ToWord(Address address) => new(address.Bytes, isBigEndian: true);

    private static byte[] TCreateAndStore(byte[] init, in UInt256 value) =>
        Prepare.EvmCode.TCreate(init, Salt, value).PushData(0).Op(Instruction.SSTORE).Done;

    private static byte[] TCreateStorageRoundTrip(Instruction store, Instruction load) =>
        Prepare.EvmCode
            .TCreate(Prepare.EvmCode.PushData(7).PushData(0).Op(store).PushData(0).Op(load).Op(Instruction.POP).STOP().Done, Salt, 0)
            .Op(Instruction.POP)
            .STOP()
            .Done;

    private static byte[] ReturnWord(Prepare pushWord) =>
        pushWord.PushData(0).Op(Instruction.MSTORE).Return(32, 0).Done;

    private static byte[] CallAndStoreWord(Address target, in UInt256 value, int slot) =>
        Prepare.EvmCode
            .PushData(32).PushData(0).PushData(0).PushData(0).PushData(value).PushData(target).PushData(CallGas)
            .Op(Instruction.CALL)
            .Op(Instruction.POP)
            .PushData(0).Op(Instruction.MLOAD)
            .PushData(slot).Op(Instruction.SSTORE)
            .Done;

    /// <summary>Runs <paramref name="prefix"/>, which leaves a success flag, and halts when the flag is zero.</summary>
    private static byte[] HaltIfZero(byte[] prefix)
    {
        byte[] head = Prepare.EvmCode.Data(prefix).Op(Instruction.ISZERO).Done;
        byte jumpDest = (byte)(head.Length + 4);
        return Prepare.EvmCode
            .Data(head)
            .Op(Instruction.PUSH1).Data(jumpDest)
            .Op(Instruction.JUMPI)
            .STOP()
            .JUMPDEST()
            .Op(Instruction.INVALID)
            .Done;
    }

    private void InstallCode(Address address, byte[] code, int balance = 0)
    {
        if (TestState.AccountExists(address))
        {
            TestState.DeleteAccount(address);
        }

        TestState.CreateAccount(address, (UInt256)balance, 1);
        TestState.InsertCode(address, code, Spec);
        TestState.Commit(Spec);
    }

    private TestAllTracerWithOutput Run(IReleaseSpec? spec = null, ITransactionProcessor? processor = null)
    {
        // Access tracing warms every touched account, which would hide the cold TCREATE target access.
        TestAllTracerWithOutput tracer = CreateTracer();
        tracer.IsTracingAccess = false;
        ExecuteFactoryCall(tracer, spec, processor);
        return tracer;
    }

    private GasConsumed RunForGas(bool traced)
    {
        if (traced)
        {
            TestAllTracerWithOutput tracer = Run();
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
            return tracer.GasConsumedResult;
        }

        ReceiptTracer receipt = new();
        ExecuteFactoryCall(receipt, spec: null, processor: null);
        Assert.That(receipt.StatusCode, Is.EqualTo(StatusCode.Success));
        return receipt.GasConsumed;
    }

    private void ExecuteFactoryCall(ITxTracer tracer, IReleaseSpec? spec, ITransactionProcessor? processor)
    {
        (Block block, Transaction tx) = BuildFactoryCall();
        ExecuteFactoryCall(block, tx, tracer, spec, processor);
    }

    private void ExecuteFactoryCall(Block block, Transaction tx, ITxTracer tracer, IReleaseSpec? spec = null, ITransactionProcessor? processor = null)
    {
        spec ??= Spec;
        (processor ?? _processor).Execute(tx, new BlockExecutionContext(block.Header, spec), tracer);
        TestState.Commit(spec);
    }

    private (Block Block, Transaction Tx) BuildFactoryCall()
    {
        Transaction tx = Build.A.Transaction.WithTo(Factory).WithGasLimit(GasLimit).WithNonce(TestState.GetNonce(Sender))
            .SignedAndResolved(_ecdsa, SenderKey).TestObject;
        Block block = Build.A.Block.WithNumber(BlockNumber).WithTimestamp(Timestamp).WithGasLimit(2 * GasLimit)
            .WithTransactions(tx).TestObject;
        return (block, tx);
    }

    private UInt256 FactorySlot(int slot) => Storage(Factory, slot);

    private UInt256 Storage(Address address, int slot)
    {
        TestState.Get(new StorageCell(address, (UInt256)slot), out UInt256 value);
        return value;
    }

    private void ClearFactorySlot(int slot)
    {
        TestState.Set(new StorageCell(Factory, (UInt256)slot), UInt256.Zero);
        TestState.Commit(Spec);
    }

    private void AssertFinalized(Address address, in UInt256 expectedBalance)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(TestState.AccountExists(address), Is.EqualTo(!expectedBalance.IsZero), "empty accounts are removed (EIP-161)");
            Assert.That(TestState.GetBalance(address), Is.EqualTo(expectedBalance), "balance is preserved");
            Assert.That(TestState.GetNonce(address), Is.EqualTo(0UL), "nonce is reset");
            Assert.That(TestState.IsContract(address), Is.False, "code is removed");
        }
    }

    private sealed class ReceiptTracer : TxTracer
    {
        public override bool IsTracingReceipt => true;
        public byte StatusCode { get; private set; }
        public GasConsumed GasConsumed { get; private set; }

        public override void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null)
        {
            GasConsumed = gasSpent;
            StatusCode = Evm.StatusCode.Success;
        }

        public override void MarkAsFailed(Address recipient, in GasConsumed gasSpent, byte[] output, string? error, Hash256? stateRoot = null)
        {
            GasConsumed = gasSpent;
            StatusCode = Evm.StatusCode.Failure;
        }
    }
}
