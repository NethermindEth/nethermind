// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Tracing;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Precompiles;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>
/// Tests for EIP-8279: block access list byte floor.
/// </summary>
/// <remarks>
/// Each transaction carries enough calldata for the floor to bind, so the gas it spends is exactly the static floor
/// plus 64 gas per block access list byte metered during execution.
/// </remarks>
public class Eip8279Tests : VirtualMachineTestsBase
{
    private const int FloorBindingCalldataBytes = 20_000;
    private const ulong GasLimit = 2_000_000;

    // EIP-8298 is on in both so the SETCODEFROM cases run with and without EIP-8279; likewise EIP-5920 for PAY.
    private static readonly IReleaseSpec Spec8279 = new OverridableReleaseSpec(Bogota.Instance) { IsEip8131Enabled = true, IsEip8279Enabled = true, IsEip8298Enabled = true, IsEip8151Enabled = true, IsEip5920Enabled = true };
    private static readonly IReleaseSpec Spec7851 = new OverridableReleaseSpec(Bogota.Instance) { IsEip8131Enabled = true, IsEip8279Enabled = true, IsEip7851Enabled = true };
    private static readonly IReleaseSpec Spec8131Only = new OverridableReleaseSpec(Bogota.Instance) { IsEip8131Enabled = true, IsEip8298Enabled = true, IsEip5920Enabled = true };
    private static readonly Address Executing = TestItem.AddressB;
    private static readonly Address ColdAccount = TestItem.AddressC;
    private static readonly Address Callee = TestItem.AddressE;
    private static readonly Address RevertingWriter = TestItem.AddressF;
    private static readonly Address RevertingRestorer = new("0x00000000000000000000000000000000000c0de5");
    private static readonly Address StarvedWriter = new("0x00000000000000000000000000000000000c0de6");
    private static readonly Address StarvedCopier = new("0x00000000000000000000000000000000000c0de7");
    private static readonly Address Precompile = new("0x0000000000000000000000000000000000000004");
    private static readonly PrivateKey EcRecoverSigner = TestItem.PrivateKeys[9];
    private static readonly Address CodeSource = new("0x00000000000000000000000000000000000c0de8");
    private static readonly Address SelfDelegatingWallet = new("0x00000000000000000000000000000000000c0de9");
    private static readonly byte[] AdoptedCode = [1, 2, 3, 4, 5, 6, 7];

    protected override ulong BlockNumber => MainnetSpecProvider.ParisBlockNumber;
    protected override ulong Timestamp => MainnetSpecProvider.AmsterdamBlockTimestamp;
    protected override ISpecProvider SpecProvider { get; } = new TestSpecProvider(Spec8279);

    private static Prepare SStore(int key, int value) => Prepare.EvmCode.PushData(value).PushData(key).Op(Instruction.SSTORE);

    private static Prepare EcRecover() => Prepare.EvmCode
        .DynamicCallWithInput(Instruction.STATICCALL, PrecompiledAddresses.ECRecover, 50_000, Eip8151Tests.CreateInput(EcRecoverSigner));

    [Test]
    public void Address_meter_preserves_charges_across_hint_collisions_and_resets()
    {
        BalDataMeter meter = new();
        Address first = Address.FromNumber(1);
        Address collision = Address.FromNumber(17);
        Address alias = new(first.Bytes);
        ulong cost = Eip8279Constants.AddressBytes * Eip8131Constants.FloorGasPerByte;
        meter.Reset(0, 2 * cost);
        foreach (Address address in new[] { first, first, collision, collision, alias, first })
            Assert.That(meter.TryMeterAddress(address), Is.True);
        Assert.That(meter.BalDataBytes, Is.EqualTo(2 * Eip8279Constants.AddressBytes));

        meter.Reset(0, cost);
        foreach ((Address address, bool expected) in new[] { (collision, true), (first, false), (alias, false) })
            Assert.That(meter.TryMeterAddress(address), Is.EqualTo(expected));
        Assert.That(meter.BalDataBytes, Is.EqualTo(Eip8279Constants.AddressBytes));
    }

    [Test]
    public void Slot_meter_charges_each_account_and_full_index_once([Range(1, 3)] int mappingCount)
    {
        BalDataMeter meter = new();
        Address alias = new(Executing.Bytes);
        Address collision = Address.FromNumber((uint)(Callee.Bytes[^1] + 4));
        Address calleeAlias = new(Callee.Bytes);
        List<StorageCell> cells = [new(Executing, 63), new(alias, 63), new(Callee, 63), new(Callee, 64),
            new(collision, 63), new(calleeAlias, 63), new(collision, 63)];
        for (int i = 0; i < mappingCount; i++)
        {
            UInt256 index = i == 0 ? 64 : new UInt256(63, 0, 0, (ulong)i);
            cells.Add(new StorageCell(Executing, index));
            cells.Add(new StorageCell(alias, index));
        }

        ulong expected = (ulong)(4 + mappingCount) * Eip8279Constants.StorageKeyBytes;
        for (int transaction = 0; transaction < 2; transaction++)
        {
            meter.Reset(0, expected * Eip8131Constants.FloorGasPerByte);
            foreach (StorageCell cell in cells)
                Assert.That(meter.TryMeterStorageKey(in cell), Is.True);

            foreach (StorageCell unaffordable in new StorageCell[] { new(Executing, 0), new(Executing, 65), new(Callee, 0), new(collision, 0) })
            {
                Assert.That(meter.TryMeterStorageKey(in unaffordable), Is.False);
                Assert.That(meter.TryMeterStorageKey(in unaffordable), Is.False);
            }
            foreach (StorageCell cell in cells)
                Assert.That(meter.TryMeterStorageKey(in cell), Is.True);
            Assert.That(meter.BalDataBytes, Is.EqualTo(expected));
        }
    }

    private static IEnumerable<TestCaseData> MeteredBytesCases()
    {
        yield return Case("Cold BALANCE", Prepare.EvmCode.PushData(ColdAccount).Op(Instruction.BALANCE), 20);
        yield return Case("Repeated BALANCE meters once", Prepare.EvmCode.PushData(ColdAccount).Op(Instruction.BALANCE).PushData(ColdAccount).Op(Instruction.BALANCE), 20);
        // First touch is tracked per transaction, not by warmth: pre-warmed accounts still meter.
        yield return Case("BALANCE of a precompile", Prepare.EvmCode.PushData(Precompile).Op(Instruction.BALANCE), 20);
        yield return Case("BALANCE of the executing account", Prepare.EvmCode.PushData(Executing).Op(Instruction.BALANCE), 20);
        yield return Case("Cold EXTCODESIZE", Prepare.EvmCode.PushData(ColdAccount).Op(Instruction.EXTCODESIZE), 20);
        yield return Case("Cold EXTCODEHASH", Prepare.EvmCode.PushData(ColdAccount).Op(Instruction.EXTCODEHASH), 20);
        yield return Case("Cold EXTCODECOPY", Prepare.EvmCode.PushData(32).PushData(0).PushData(0).PushData(ColdAccount).Op(Instruction.EXTCODECOPY), 20);
        yield return Case("Empty EXTCODECOPY", Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(ColdAccount).Op(Instruction.EXTCODECOPY), 20);
        yield return Case("Cold SLOAD", Prepare.EvmCode.PushData(1).Op(Instruction.SLOAD), 32);
        yield return Case("Repeated SLOAD meters once", Prepare.EvmCode.PushData(1).Op(Instruction.SLOAD).PushData(1).Op(Instruction.SLOAD), 32);
        yield return Case("Cold SSTORE zero to non-zero", SStore(2, 1), 64);
        yield return Case("SSTORE of the original value", SStore(1, 5), 32);
        yield return Case("Net-zero SSTORE round trip gives nothing back", SStore(1, 7).PushData(5).PushData(1).Op(Instruction.SSTORE), 64);
        yield return Case("Repeated distinct writes meter the value once", SStore(1, 7).PushData(8).PushData(1).Op(Instruction.SSTORE).PushData(9).PushData(1).Op(Instruction.SSTORE), 64);
        yield return Case("Leaving the original value again re-meters the value", SStore(1, 7).PushData(5).PushData(1).Op(Instruction.SSTORE).PushData(8).PushData(1).Op(Instruction.SSTORE), 96);
        yield return Case("Clearing a slot keeps its value bytes", SStore(1, 0), 64);
        yield return Case("CALL without value", Prepare.EvmCode.Call(ColdAccount, 50_000), 20);
        yield return Case("CALL with value", Prepare.EvmCode.CallWithValue(ColdAccount, 50_000, 1), 20 + 64);
        yield return Case("CALL with value to a precompile", Prepare.EvmCode.CallWithValue(Precompile, 50_000, 1), 20 + 64);
        yield return Case("CALLCODE with value adds no balance bytes", Prepare.EvmCode.CallCode(ColdAccount, 50_000, 1), 20);
        yield return Case("DELEGATECALL", Prepare.EvmCode.DelegateCall(ColdAccount, 50_000), 20);
        yield return Case("STATICCALL", Prepare.EvmCode.StaticCall(ColdAccount, 50_000), 20);
        // EIP-8151: ecRecover touches the recovered account as well as the precompile.
        yield return Case("ecRecover meters the recovered address", EcRecover(), 20 + 20);
        yield return Case("Reverted CALL with value is not rewound", Prepare.EvmCode.CallWithValue(Callee, 50_000, 1), 20 + 64 + 32);
        yield return Case("SLOAD in a reverted frame is not rewound", Prepare.EvmCode.Call(Callee, 50_000), 20 + 32);
        // The reverted frame's slot turns cold again, but its key was already metered for the transaction.
        yield return Case("Accesses after a reverted frame are not re-metered", Prepare.EvmCode.Call(Callee, 50_000).Call(Callee, 50_000), 20 + 32);
        // The reverted write's key and value bytes stay counted; the committed write of the original value adds none.
        yield return Case("Write in a reverted frame stays metered",
            Prepare.EvmCode.DelegateCall(RevertingWriter, 50_000).PushData(5).PushData(1).Op(Instruction.SSTORE), 20 + 32 + 32);
        yield return Case("Restoring write in a reverted frame meters nothing",
            SStore(1, 7).DelegateCall(RevertingRestorer, 50_000), 32 + 32 + 20);
        // Bytes are metered only once the operation's execution gas is paid: a frame too short for the charge counts none.
        yield return Case("SSTORE out of gas on the write charge meters no value bytes", Prepare.EvmCode.Call(StarvedWriter, 8_000), 20 + 32);
        yield return Case("EXTCODECOPY out of gas on its charge meters no address bytes", Prepare.EvmCode.Call(StarvedCopier, 50_000), 20);
        yield return Case("SELFDESTRUCT sweeping to another account", Prepare.EvmCode.PushData(ColdAccount).Op(Instruction.SELFDESTRUCT), 20 + 64);
        yield return Case("SELFDESTRUCT to itself", Prepare.EvmCode.PushData(Executing).Op(Instruction.SELFDESTRUCT), 20);
        yield return Case("PAY without value", Eip5920Tests.Pay(Prepare.EvmCode, ColdAccount, 0), 20);
        yield return Case("PAY with value", Eip5920Tests.Pay(Prepare.EvmCode, ColdAccount, 1), 20 + 64);
        yield return Case("PAY with value to itself adds no balance bytes", Eip5920Tests.Pay(Prepare.EvmCode, Executing, 1), 20);
        // The new address, the creator's nonce and the new contract's nonce.
        yield return Case("CREATE", Prepare.EvmCode.Create([], 0), 20 + 8 + 8);
        yield return Case("CREATE with endowment", Prepare.EvmCode.Create([], 1), 20 + 8 + 8 + 64);
        yield return Case("CREATE deploying code", Prepare.EvmCode.Create(Prepare.EvmCode.ForInitOf([1, 2, 3, 4, 5]).Done, 0), 20 + 8 + 8 + 5);
        // SETCODEFROM meters the source on first touch and, per EIP-8298, the adopted code hash as the executing account's code change.
        yield return Case("SETCODEFROM adopting code", Prepare.EvmCode.SETCODEFROM(CodeSource), 20 + 32).Ignore("EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE");
        yield return Case("SETCODEFROM of an already touched source", Prepare.EvmCode.PushData(CodeSource).Op(Instruction.BALANCE).SETCODEFROM(CodeSource), 20 + 32).Ignore("EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE");
        yield return Case("Repeated SETCODEFROM meters the source and code once", Prepare.EvmCode.SETCODEFROM(CodeSource).SETCODEFROM(CodeSource), 20 + 32).Ignore("EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE");
        yield return Case("SETCODEFROM of its own code writes no code bytes", Prepare.EvmCode.SETCODEFROM(Executing), 20).Ignore("EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE");
        yield return Case("SETCODEFROM of a source without code", Prepare.EvmCode.SETCODEFROM(ColdAccount), 20).Ignore("EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE");
        // An adopted creation skips the code deposit, so the adopted code is metered only by SETCODEFROM.
        yield return Case("CREATE adopting code", Prepare.EvmCode.Create(Prepare.EvmCode.SETCODEFROM(CodeSource).STOP().Done, 0), 20 + 8 + 8 + 20 + 32).Ignore("EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE");

        static TestCaseData Case(string name, Prepare code, int bytes) => new TestCaseData(code.STOP().Done, (ulong)bytes).SetName(name);
    }

    [TestCaseSource(nameof(MeteredBytesCases))]
    public void Floor_is_extended_by_metered_block_access_list_bytes(byte[] code, ulong expectedBytes)
    {
        (ulong gasSpent, ulong staticFloor, _, _) = Run(code, GasLimit);
        Assert.That(gasSpent, Is.EqualTo(staticFloor + expectedBytes * Eip8131Constants.FloorGasPerByte));
    }

    [TestCaseSource(nameof(MeteredBytesCases))]
    public void Floor_is_not_extended_when_eip8279_is_disabled(byte[] code, ulong meteredBytesWhenEnabled)
    {
        (Block block, Transaction tx) = PrepareFloorBindingTx(code, GasLimit);
        (ulong gasSpent, _, _, EthereumVirtualMachine vm) = Execute(block, tx, Spec8131Only);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(gasSpent, Is.EqualTo(IntrinsicGasCalculator.Calculate(tx, Spec8131Only).FloorGas));
            Assert.That(vm.TxExecutionContext.BalDataMeter, Is.Null);
        }
    }

    [TestCase(false, TestName = "Meter out of gas aborts before the block access list entry")]
    [TestCase(true, TestName = "Meter within the gas limit records the block access list entry")]
    public void Meter_out_of_gas_leaves_no_block_access_list_entry(bool affordable)
    {
        byte[] code = Prepare.EvmCode.PushData(ColdAccount).Op(Instruction.BALANCE).STOP().Done;
        ulong staticFloor = IntrinsicGasCalculator.Calculate(Build.A.Transaction
            .WithSenderAddress(TestItem.AddressA)
            .WithTo(Executing)
            .WithValue(1)
            .WithData(new byte[FloorBindingCalldataBytes])
            .TestObject, Spec8279).FloorGas;
        ulong gasLimit = staticFloor + Eip8279Constants.AddressBytes * Eip8131Constants.FloorGasPerByte - (affordable ? 0UL : 1UL);

        (ulong gasSpent, _, CallOutputTracer tracer, BlockAccessListAtIndex bal) = Run(code, gasLimit);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.StatusCode, Is.EqualTo(affordable ? StatusCode.Success : StatusCode.Failure));
            Assert.That(gasSpent, Is.EqualTo(gasLimit));
            Assert.That(bal.GetAccountChanges(ColdAccount), affordable ? Is.Not.Null : Is.Null);
        }
    }

    // EIP-8279's static per-auth term covers only authorization-list delegations, so the SETSELFDELEGATE write is metered at runtime.
    [TestCase(true, TestName = "SETSELFDELEGATE meters the delegation indicator bytes")]
    [TestCase(false, TestName = "SETSELFDELEGATE meter out of gas halts before the code write")]
    public void SetSelfDelegate_meters_the_delegation_indicator(bool affordable)
    {
        ulong baseline = RunSelfDelegatingWallet(Prepare.EvmCode.STOP().Done, GasLimit).GasSpent;
        ulong delegationCost = Eip8279Constants.DelegationCodeBytes * Eip8131Constants.FloorGasPerByte;
        ulong gasLimit = affordable ? GasLimit : baseline + delegationCost - 1;

        (ulong gasSpent, CallOutputTracer tracer) = RunSelfDelegatingWallet(Prepare.EvmCode.SETSELFDELEGATE(CodeSource).Done, gasLimit);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.StatusCode, Is.EqualTo(affordable ? StatusCode.Success : StatusCode.Failure));
            Assert.That(gasSpent, Is.EqualTo(affordable ? baseline + delegationCost : gasLimit));
            Assert.That(TestState.GetCode(Executing).ToArray(),
                Is.EqualTo(affordable ? Eip7851Constants.CreateEcdsaDisabledDelegation(CodeSource) : [.. Eip7702Constants.DelegationHeader, .. SelfDelegatingWallet.Bytes]));
        }
    }

    [TestCase(false, TestName = "ecRecover meter out of gas fails the precompile before the block access list entry")]
    [TestCase(true, TestName = "ecRecover meter within the gas limit records the block access list entry")]
    public void Ecrecover_meter_out_of_gas_leaves_no_block_access_list_entry(bool affordable)
    {
        byte[] code = EcRecover().PushData(0).Op(Instruction.MSTORE).Return(32, 0).Done;
        (Block block, Transaction tx) = PrepareFloorBindingTx(code, GasLimit);
        // The precompile's and the recovered account's address bytes, short by one gas when unaffordable.
        tx.GasLimit = IntrinsicGasCalculator.Calculate(tx, Spec8279).FloorGas + 2 * Eip8279Constants.AddressBytes * Eip8131Constants.FloorGasPerByte - (affordable ? 0UL : 1UL);

        (_, CallOutputTracer tracer, BlockAccessListAtIndex bal, _) = Execute(block, tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(tracer.ReturnValue, Is.EqualTo((affordable ? UInt256.One : UInt256.Zero).ToBigEndian()), "ecRecover call success");
            Assert.That(bal.GetAccountChanges(EcRecoverSigner.Address), affordable ? Is.Not.Null : Is.Null);
        }
    }

    [TestCase(Eip8279Constants.AddressBytes + Eip8279Constants.AdoptedCodeHashBytes, true, TestName = "SETCODEFROM within the floor limit adopts the code")]
    [TestCase(Eip8279Constants.AddressBytes + Eip8279Constants.AdoptedCodeHashBytes - 1, false, TestName = "SETCODEFROM code meter out of gas aborts before the code write")]
    [TestCase(Eip8279Constants.AddressBytes - 1, false, TestName = "SETCODEFROM source meter out of gas aborts before the source access")]
    [Ignore("EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE")]
    public void Setcodefrom_meter_out_of_gas_leaves_no_code_change(ulong affordableBytes, bool affordable)
    {
        byte[] code = Prepare.EvmCode.SETCODEFROM(CodeSource).STOP().Done;
        (Block block, Transaction tx) = PrepareFloorBindingTx(code, GasLimit);
        tx.GasLimit = IntrinsicGasCalculator.Calculate(tx, Spec8279).FloorGas + affordableBytes * Eip8131Constants.FloorGasPerByte;

        (ulong gasSpent, CallOutputTracer tracer, BlockAccessListAtIndex bal, _) = Execute(block, tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.StatusCode, Is.EqualTo(affordable ? StatusCode.Success : StatusCode.Failure));
            Assert.That(gasSpent, Is.EqualTo((ulong)tx.GasLimit));
            Assert.That(bal.GetAccountChanges(Executing)?.CodeChange, affordable ? Is.Not.Null : Is.Null);
            Assert.That(bal.GetAccountChanges(CodeSource), affordableBytes >= Eip8279Constants.AddressBytes ? Is.Not.Null : Is.Null);
        }
    }

    [Test]
    [Ignore("EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE")]
    public void Contract_creation_transaction_meters_adopted_code()
    {
        byte[] initCode = Bytes.Concat(Prepare.EvmCode.SETCODEFROM(CodeSource).STOP().Done, new byte[FloorBindingCalldataBytes]);
        TestState.CreateAccount(CodeSource, 0);
        TestState.InsertCode(CodeSource, AdoptedCode, Spec8279);
        (Block block, Transaction tx) = PrepareInitTx(Activation, GasLimit, initCode);

        (ulong gasSpent, _, _, _) = Execute(block, tx);

        Assert.That(gasSpent, Is.EqualTo(IntrinsicGasCalculator.Calculate(tx, Spec8279).FloorGas
            + (Eip8279Constants.AddressBytes + Eip8279Constants.AdoptedCodeHashBytes) * Eip8131Constants.FloorGasPerByte));
    }

    [Test]
    public void Call_meters_the_delegation_target_once([Values] bool touchedTarget)
    {
        Address authority = new("0x0000000000000000000000000000000000000042");
        TestState.CreateAccount(authority, 0);
        CodeInfoRepository.SetDelegation(TestState, ColdAccount, authority, Spec8279);
        Prepare code = Prepare.EvmCode;
        if (touchedTarget) code.PushData(ColdAccount).Op(Instruction.BALANCE).Op(Instruction.POP);
        code.Call(authority, 50_000).STOP();

        (ulong gasSpent, ulong staticFloor, _, _) = Run(code.Done, GasLimit);

        Assert.That(gasSpent, Is.EqualTo(staticFloor + 40 * Eip8131Constants.FloorGasPerByte));
    }

    [Test]
    public void Create_collision_meters_only_the_creator_nonce()
    {
        Address created = ContractAddress.From(Executing, UInt256.Zero);
        TestState.CreateAccount(created, 0, nonce: 1);
        byte[] code = Prepare.EvmCode.Create([], 0).STOP().Done;

        (Block block, Transaction tx) = PrepareFloorBindingTx(code, GasLimit);
        (EthereumVirtualMachine vm, TransactionProcessor<EthereumGasPolicy> processor, _) = CreateProcessor();
        CallOutputTracer tracer = new();

        TransactionResult result = processor.Execute(tx, new BlockExecutionContext(block.Header, Spec8279), tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ToString());
            Assert.That(vm.TxExecutionContext.BalDataMeter!.BalDataBytes, Is.EqualTo(Eip8279Constants.AddressBytes + Eip8279Constants.NonceBytes));
            Assert.That(TestState.GetNonce(created), Is.EqualTo(1UL));
        }
    }

    [Test]
    public void Code_deposit_meter_out_of_gas_fails_opcode_creation()
    {
        byte[] deployed = [1, 2, 3, 4, 5];
        byte[] code = Prepare.EvmCode.Create(Prepare.EvmCode.ForInitOf(deployed).Done, 0)
            .PushData(0).Op(Instruction.MSTORE).Return(32, 0).Done;
        (Block block, Transaction tx) = PrepareFloorBindingTx(code, GasLimit);
        ulong staticFloor = IntrinsicGasCalculator.Calculate(tx, Spec8279).FloorGas;
        tx.GasLimit = staticFloor + (Eip8279Constants.AddressBytes + 2 * Eip8279Constants.NonceBytes) * Eip8131Constants.FloorGasPerByte;

        (_, CallOutputTracer tracer, _, _) = Execute(block, tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(tracer.ReturnValue, Is.EqualTo(new byte[32]));
            Assert.That(TestState.GetCodeSpan(ContractAddress.From(Executing, UInt256.Zero)).IsEmpty, Is.True);
        }
    }

    [Test]
    public void Contract_creation_transaction_meters_deployed_code()
    {
        byte[] deployed = [1, 2, 3, 4, 5, 6, 7];
        byte[] initCode = Bytes.Concat(Prepare.EvmCode.ForInitOf(deployed).Done, new byte[FloorBindingCalldataBytes]);
        (Block block, Transaction tx) = PrepareInitTx(Activation, GasLimit, initCode);

        (ulong gasSpent, _, _, _) = Execute(block, tx);

        Assert.That(gasSpent, Is.EqualTo(IntrinsicGasCalculator.Calculate(tx, Spec8279).FloorGas + (ulong)deployed.Length * Eip8131Constants.FloorGasPerByte));
    }

    [TestCase(true, TestName = "Creation transaction deposits the SETSELFDELEGATE indicator within the floor limit")]
    [TestCase(false, TestName = "Creation transaction indicator deposit past the floor limit fails in the trace and the receipt")]
    public void Contract_creation_transaction_meters_the_deposited_indicator(bool affordable)
    {
        byte[] indicator = Eip7851Constants.CreateEcdsaDisabledDelegation(CodeSource);
        byte[] initCode = Bytes.Concat(Prepare.EvmCode.SETSELFDELEGATE(CodeSource).Done, new byte[FloorBindingCalldataBytes]);
        (Block block, Transaction tx) = PrepareInitTx(Activation, GasLimit, initCode);
        tx.GasLimit = IntrinsicGasCalculator.Calculate(tx, Spec7851).FloorGas + (ulong)indicator.Length * Eip8131Constants.FloorGasPerByte - (affordable ? 0UL : 1UL);
        ParityLikeTxTracer parityTracer = new(block, tx, ParityTraceTypes.Trace);
        CallOutputTracer receiptTracer = new();

        (_, TransactionProcessor<EthereumGasPolicy> processor, _) = CreateProcessor();
        processor.Execute(tx, new BlockExecutionContext(block.Header, Spec7851), new CompositeTxTracer(parityTracer, receiptTracer));

        ParityTraceAction creation = parityTracer.BuildResult().Action!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(receiptTracer.StatusCode, Is.EqualTo(affordable ? StatusCode.Success : StatusCode.Failure), "receipt status");
            Assert.That(receiptTracer.Error, affordable ? Is.Null : Is.EqualTo(nameof(EvmExceptionType.OutOfGas)), "receipt error");
            Assert.That(TestState.GetCode(ContractAddress.From(tx.SenderAddress!, tx.Nonce)).ToArray(), Is.EqualTo(affordable ? indicator : []), "code");
            Assert.That(creation.Error, affordable ? Is.Null : Is.Not.Null, "trace error");
            Assert.That(creation.Result?.Code, affordable ? Is.EqualTo(indicator) : Is.Null, "traced code");
        }
    }

    [TestCase(0, true, 21_000UL, TestName = "Bare ETH transfer static floor")]
    [TestCase(1, true, 21_000UL + 64 * (108 + 51), TestName = "One authorization static floor")]
    [TestCase(2, true, 21_000UL + 2 * 64 * (108 + 51), TestName = "Two authorizations static floor")]
    [TestCase(2, false, 21_000UL + 2 * 64 * 108, TestName = "Two authorizations static floor without EIP-8279")]
    public void Static_floor_adds_authorization_block_access_list_bytes(int authorizations, bool eip8279, ulong expectedFloor)
    {
        TransactionBuilder<Transaction> builder = Build.A.Transaction
            .WithSenderAddress(TestItem.AddressA)
            .WithTo(TestItem.AddressB)
            .WithValue(1.Ether);
        for (int i = 0; i < authorizations; i++)
        {
            builder.WithType(TxType.SetCode).WithAuthorizationCode(new AuthorizationTuple(1, TestItem.AddressC, 0, new Signature(new byte[64], 0)));
        }

        Assert.That(IntrinsicGasCalculator.Calculate(builder.TestObject, eip8279 ? Spec8279 : Spec8131Only).FloorGas, Is.EqualTo(expectedFloor));
    }

    [Test]
    public void System_calls_are_not_metered()
    {
        TestState.CreateAccount(Executing, 0);
        TestState.InsertCode(Executing, SStore(1, 1).STOP().Done, Spec8279);
        TestState.Commit(Spec8279);
        Transaction tx = new SystemCall { GasLimit = Eip8037Constants.SystemCallGasLimit, To = Executing, SenderAddress = Address.SystemUser };

        (EthereumVirtualMachine vm, TransactionProcessor<EthereumGasPolicy> processor, _) = CreateProcessor();
        TransactionResult result = processor.Execute(tx, new BlockExecutionContext(Build.A.BlockHeader.TestObject, Spec8279), NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ToString());
            Assert.That(vm.TxExecutionContext.BalDataMeter, Is.Null);
        }
    }

    [TestCase(0, false, 20, TestName = "TCREATE meters only the new address")]
    [TestCase(1, false, 20 + 64, TestName = "TCREATE with endowment meters both balances")]
    [TestCase(0, true, 20, TestName = "TCREATE deploying code meters no code")]
    public void Tcreate_meters_only_what_outlives_the_transaction(int endowment, bool deploy, int expectedBytes)
    {
        IReleaseSpec spec = new OverridableReleaseSpec(Spec8279) { IsEip8360Enabled = true };
        byte[] salt = new byte[32];
        byte[] initCode = deploy ? Prepare.EvmCode.ForInitOf([1, 2, 3, 4, 5]).Done : [];
        byte[] code = Prepare.EvmCode.TCreate(initCode, salt, (UInt256)endowment).STOP().Done;
        (Block block, Transaction tx) = PrepareFloorBindingTx(code, GasLimit);

        (ulong gasSpent, _, BlockAccessListAtIndex bal, _) = Execute(block, tx, spec);

        AccountChangesAtIndex? created = bal.GetAccountChanges(ContractAddress.FromTransientCreate(Executing, salt, initCode));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(gasSpent, Is.EqualTo(IntrinsicGasCalculator.Calculate(tx, spec).FloorGas + (ulong)expectedBytes * Eip8131Constants.FloorGasPerByte));
            Assert.That(created, Is.Not.Null);
            Assert.That(created!.NonceChange, Is.Null);
            Assert.That(created.CodeChange, Is.Null);
            Assert.That(created.BalanceChange, endowment == 0 ? Is.Null : Is.Not.Null);
        }
    }

    private (ulong GasSpent, ulong StaticFloor, CallOutputTracer Tracer, BlockAccessListAtIndex Bal) Run(byte[] code, ulong gasLimit)
    {
        (Block block, Transaction tx) = PrepareFloorBindingTx(code, gasLimit);
        (ulong gasSpent, CallOutputTracer tracer, BlockAccessListAtIndex bal, _) = Execute(block, tx);
        return (gasSpent, IntrinsicGasCalculator.Calculate(tx, Spec8279).FloorGas, tracer, bal);
    }

    public enum Redelegation
    {
        /// <summary>The same delegate recorded twice: one code change.</summary>
        SameTwice,
        /// <summary>One delegate, then another: still one code change.</summary>
        OneThenAnother,
        /// <summary>An ECDSA-disabled account naming its current delegate: no code change.</summary>
        CurrentDelegate,
    }

    // The block access list holds one code change per account, so the indicator bytes are metered once at most,
    // however many times the account records one.
    [TestCase(Redelegation.SameTwice, 1)]
    [TestCase(Redelegation.OneThenAnother, 1)]
    [TestCase(Redelegation.CurrentDelegate, 0)]
    public void SetSelfDelegate_meters_at_most_one_code_change_per_account(Redelegation redelegation, int meterings)
    {
        Address[] delegates = redelegation switch
        {
            Redelegation.SameTwice => [CodeSource, CodeSource],
            Redelegation.OneThenAnother => [CodeSource, Callee],
            _ => [SelfDelegatingWallet],
        };
        bool ecdsaDisabled = redelegation == Redelegation.CurrentDelegate;
        ulong baseline = RunSelfDelegatingWallet(ReentrantSelfDelegatingWallet(delegates, redelegate: false), GasLimit, ecdsaDisabled).GasSpent;

        (ulong gasSpent, CallOutputTracer tracer) = RunSelfDelegatingWallet(ReentrantSelfDelegatingWallet(delegates, redelegate: true), GasLimit, ecdsaDisabled);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(gasSpent, Is.EqualTo(baseline + (ulong)meterings * Eip8279Constants.DelegationCodeBytes * Eip8131Constants.FloorGasPerByte));
            Assert.That(TestState.GetCode(Executing).ToArray(), Is.EqualTo(Eip7851Constants.CreateEcdsaDisabledDelegation(delegates[^1])));
        }
    }

    [Test]
    public void SetSelfDelegate_meters_a_created_indicator_only_at_its_deposit([Values] bool redelegates)
    {
        Address target = redelegates ? Callee : SelfDelegatingWallet;
        ulong baseline = RunCreatedSelfDelegatingWallet(Prepare.EvmCode.STOP().Done, salt: 1).GasSpent;

        (ulong gasSpent, CallOutputTracer tracer, Address created) = RunCreatedSelfDelegatingWallet(Prepare.EvmCode.SETSELFDELEGATE(target).Done, salt: 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(gasSpent, Is.EqualTo(baseline));
            Assert.That(TestState.GetCode(created).ToArray(), Is.EqualTo(Eip7851Constants.CreateEcdsaDisabledDelegation(target)));
        }
    }

    private (ulong GasSpent, CallOutputTracer Tracer, Address Created) RunCreatedSelfDelegatingWallet(byte[] walletCode, byte salt)
    {
        TestState.CreateAccount(SelfDelegatingWallet, 0);
        TestState.InsertCode(SelfDelegatingWallet, walletCode, Spec7851);
        byte[] initCode = Prepare.EvmCode.SETSELFDELEGATE(SelfDelegatingWallet).Done;
        byte[] saltBytes = new byte[32];
        saltBytes[^1] = salt;
        Address created = ContractAddress.From(Executing, saltBytes, initCode);
        byte[] code = Prepare.EvmCode.Create2(initCode, saltBytes, UInt256.Zero).POP().Call(created, 100_000).POP().STOP().Done;
        (Block block, Transaction tx) = PrepareFloorBindingTx(code, GasLimit);
        (ulong gasSpent, CallOutputTracer tracer, _, _) = Execute(block, tx, Spec7851);
        return (gasSpent, tracer, created);
    }

    /// <summary>
    /// Wallet code that calls its account once per delegate, passing it as calldata; a call carrying a delegate runs
    /// <c>SETSELFDELEGATE</c> with it, or only stops when <paramref name="redelegate"/> is off. The transaction's own
    /// calldata is zero, so it takes the calling path.
    /// </summary>
    private static byte[] ReentrantSelfDelegatingWallet(Address[] delegates, bool redelegate)
    {
        Prepare body = Prepare.EvmCode.Op(Instruction.POP);
        foreach (Address delegateAddress in delegates)
            body = body.CallWithInput(Executing, 100_000, [.. new byte[32 - Address.Size], .. delegateAddress.Bytes]).Op(Instruction.POP);
        byte[] calls = body.STOP().Done;
        const int headLength = 7;
        byte[] head = Prepare.EvmCode.PushData(0).Op(Instruction.CALLDATALOAD).Op(Instruction.DUP1).PushData((byte)(headLength + calls.Length)).Op(Instruction.JUMPI).Done;
        Assert.That(head.Length, Is.EqualTo(headLength));
        return [.. head, .. calls, (byte)Instruction.JUMPDEST, redelegate ? (byte)Instruction.SETSELFDELEGATE : (byte)Instruction.POP];
    }

    private (ulong GasSpent, CallOutputTracer Tracer) RunSelfDelegatingWallet(byte[] walletCode, ulong gasLimit, bool ecdsaDisabled = false)
    {
        TestState.CreateAccount(SelfDelegatingWallet, 0);
        TestState.InsertCode(SelfDelegatingWallet, walletCode, Spec7851);
        byte[] delegation = ecdsaDisabled
            ? Eip7851Constants.CreateEcdsaDisabledDelegation(SelfDelegatingWallet)
            : [.. Eip7702Constants.DelegationHeader, .. SelfDelegatingWallet.Bytes];
        (Block block, Transaction tx) = PrepareFloorBindingTx(delegation, gasLimit);
        (ulong gasSpent, CallOutputTracer tracer, _, _) = Execute(block, tx, Spec7851);
        return (gasSpent, tracer);
    }

    /// <remarks>
    /// The gas limit affords the new address, and for a creation also the creator's nonce, but not the block access list
    /// bytes metered after them, once the new-account state gas is charged.
    /// </remarks>
    [Test]
    public void Parity_vm_trace_of_a_step_halting_on_the_meter_reports_no_state_gas(
        [Values(Instruction.SELFDESTRUCT, Instruction.CREATE, Instruction.PAY)] Instruction opcode,
        [Values(Eip8279Constants.AddressBytes, Eip8279Constants.AddressBytes + Eip8279Constants.NonceBytes)] ulong affordableBytes,
        [Values] bool streamed)
    {
        Address missing = new("0x000000000000000000000000000000000c0de10a");
        byte[] code = opcode switch
        {
            Instruction.SELFDESTRUCT => Prepare.EvmCode.SELFDESTRUCT(missing).Done,
            Instruction.PAY => Eip5920Tests.Pay(Prepare.EvmCode, missing, 1).Done,
            _ => Prepare.EvmCode.Create([], 0).Done
        };
        (Block block, Transaction tx) = PrepareFloorBindingTx(code, GasLimit);
        tx.GasLimit = IntrinsicGasCalculator.Calculate(tx, Spec8279).FloorGas + affordableBytes * Eip8131Constants.FloorGasPerByte;
        GethLikeTxMemoryTracer structLogger = new(tx, GethTraceOptions.Default, isEip8037Enabled: true);

        using JsonDocument trace = JsonDocument.Parse(Eip8360Tests.TraceParityVm(block, tx, SpecProvider, streamed, tracer =>
            CreateProcessor().Processor.Execute(tx, new BlockExecutionContext(block.Header, Spec8279), new CompositeTxTracer(tracer, structLogger))));

        JsonElement step = trace.RootElement[0].GetProperty("vmTrace").GetProperty("ops").EnumerateArray().Last();
        using GethLikeTxTrace structLogs = structLogger.BuildResult();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(step.GetProperty("op").GetString(), Is.EqualTo(opcode.ToString()));
            Assert.That(step.GetProperty("ex").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(step.TryGetProperty("stateGasCost", out _), Is.False);
            Assert.That(step.GetProperty("cost").GetUInt64(), Is.EqualTo(structLogs.Entries[^1].Gas), "all the gas the step had");
        }
    }

    private (Block Block, Transaction Tx) PrepareFloorBindingTx(byte[] code, ulong gasLimit)
    {
        TestState.CreateAccount(ColdAccount, 1.Ether);
        TestState.CreateAccount(Callee, 0);
        // Callee reads a cold slot, then reverts.
        TestState.InsertCode(Callee, Prepare.EvmCode.PushData(1).Op(Instruction.SLOAD).Revert(0, 0).Done, Spec8279);
        TestState.CreateAccount(RevertingRestorer, 0);
        TestState.InsertCode(RevertingRestorer, SStore(1, 5).Revert(0, 0).Done, Spec8279);
        TestState.CreateAccount(RevertingWriter, 0);
        TestState.InsertCode(RevertingWriter, SStore(1, 7).Revert(0, 0).Done, Spec8279);
        TestState.CreateAccount(StarvedWriter, 0);
        TestState.InsertCode(StarvedWriter, SStore(2, 1).Done, Spec8279);
        TestState.CreateAccount(StarvedCopier, 0);
        TestState.InsertCode(StarvedCopier, Prepare.EvmCode.PushData(1_000_000).PushData(0).PushData(0).PushData(ColdAccount).Op(Instruction.EXTCODECOPY).Done, Spec8279);
        TestState.CreateAccount(CodeSource, 0);
        TestState.InsertCode(CodeSource, AdoptedCode, Spec8279);
        TestState.CreateAccount(Executing, 1.Ether);
        TestState.Set(new StorageCell(Executing, 1), (UInt256)5);
        return PrepareTx(Activation, gasLimit, code, new byte[FloorBindingCalldataBytes], 1);
    }

    private (ulong GasSpent, CallOutputTracer Tracer, BlockAccessListAtIndex Bal, EthereumVirtualMachine Vm) Execute(Block block, Transaction tx, IReleaseSpec? spec = null)
    {
        (EthereumVirtualMachine vm, TransactionProcessor<EthereumGasPolicy> processor, TracedAccessWorldState tracedState) = CreateProcessor();
        CallOutputTracer tracer = new();
        TransactionResult result = processor.Execute(tx, new BlockExecutionContext(block.Header, spec ?? Spec8279), tracer);
        Assert.That(result.TransactionExecuted, Is.True, result.ToString());
        return (tracer.GasSpent, tracer, tracedState.GetGeneratingBlockAccessList()!, vm);
    }

    private (EthereumVirtualMachine Vm, TransactionProcessor<EthereumGasPolicy> Processor, TracedAccessWorldState TracedState) CreateProcessor()
    {
        TracedAccessWorldState tracedState = new(TestState, parallel: false);
        tracedState.SetGeneratingBlockAccessList(new BlockAccessListAtIndex());
        EthereumVirtualMachine vm = new(new TestBlockhashProvider(SpecProvider), SpecProvider, LimboLogs.Instance);
        TransactionProcessor<EthereumGasPolicy> processor = new(
            BlobBaseFeeCalculator.Instance, SpecProvider, tracedState, vm, new EthereumCodeInfoRepository(tracedState), LimboLogs.Instance);
        return (vm, processor, tracedState);
    }
}
